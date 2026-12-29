using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using VirtualPathCore.Helpers;
using VirtualPathCore.Models.Plc;
using VirtualPathCore.Services;
using VirtualPathCore.Services.Plc;

namespace VirtualPathCore.Views;

/// <summary>
/// AI PLC Simulation Studio page (hosted as a workspace tab): chat with the PLC AI agent, a model/API settings overlay and a parameter/run panel
/// on the right, plus its own OpenGL viewport that renders and animates the AI-generated procedural 3D model from
/// the deterministic local simulation trace. Everything shown is generated at runtime from the agent response.
/// </summary>
public partial class PlcAiStudioView : UserControl, IWorkspacePage
{
    private static readonly double[] SpeedValues = { 0.5, 1.0, 2.0, 4.0 };
    private static readonly string[] SpeedLabels = { "0.5x", "1x", "2x", "4x" };
    private static readonly string[] ProviderKinds = { PlcAiSettings.ProviderOpenAi, PlcAiSettings.ProviderAnthropic, PlcAiSettings.ProviderOffline };
    private static readonly string[] ProviderLabelKeys = { "PlcStudioProviderOpenAi", "PlcStudioProviderAnthropic", "PlcStudioProviderOffline" };

    private readonly PlcStudioRuntime _runtime = App.PlcStudio;
    private readonly SceneService _sceneService = new();
    private readonly PlcModelSceneBuilder _modelScene;
    private readonly AvaloniaPlaybackClock _clock = new();
    private readonly List<PlcChatMessage> _chatHistory = new();
    private readonly Dictionary<string, TextBox> _paramEditors = new(StringComparer.Ordinal);

    private SimpleDrawingService? _drawingService;
    private PlcLocalTimeline? _timeline;
    private PlcGeneratedAsset? _currentAsset;
    private IReadOnlyList<PlcVendorProfile> _vendors = Array.Empty<PlcVendorProfile>();
    private bool _rendererReady;
    private bool _closed;
    private bool _initialized;
    private bool _subscribed;
    private bool _loadingSettings;
    private bool _updatingVendors;
    private bool _updatingSlider;
    private bool _updatingSpeed;
    private bool _sending;
    private bool _isPlaying;
    private double _speed = 1.0;
    private double _playbackTimeMs;
    private int _generationVersion;

    public PlcAiStudioView()
    {
        InitializeComponent();
        _modelScene = new PlcModelSceneBuilder(_sceneService);

        StudioRenderer.OnLoad += OnStudioRendererLoaded;
        StudioRenderer.OnUnload += OnStudioRendererUnloaded;
        StudioRenderer.OnUpdate += OnStudioRendererUpdate;
        StudioRenderer.OnRender += OnStudioRendererRender;
        StudioRenderer.OnMouseDown += (x, y) => _drawingService?.OnMouseDown(x, y);
        StudioRenderer.OnMouseUp += () => _drawingService?.OnMouseUp();
        StudioRenderer.OnMouseMove += (x, y) => _drawingService?.OnMouseMove(x, y);
        StudioRenderer.OnScroll += delta => _drawingService?.OnScroll(delta);
        StudioRenderer.OnRightMouseDown += (x, y) => _drawingService?.OnRightMouseDown(x, y);
        StudioRenderer.OnRightMouseUp += () => _drawingService?.OnRightMouseUp();

        _updatingSpeed = true;
        try
        {
            StudioSpeedCombo.ItemsSource = SpeedLabels;
            StudioSpeedCombo.SelectedIndex = 1;
        }
        finally
        {
            _updatingSpeed = false;
        }
        UpdatePlayButton();
    }

    // ---- Renderer host -------------------------------------------------------------------------------------------

    private void OnStudioRendererLoaded()
    {
        if (!_rendererReady)
        {
            _drawingService = new SimpleDrawingService();
            _drawingService.Load(new object[] { StudioRenderer, _sceneService });
            _drawingService.SetCameraFov(45f);
            _rendererReady = true;
        }
        ApplyCameraPose();
        StudioRenderer.RequestRender();
    }

    private void OnStudioRendererUnloaded()
    {
        _drawingService?.Unload();
        _drawingService = null;
        _rendererReady = false;
    }

    private void OnStudioRendererUpdate(double deltaSeconds) => _drawingService?.Update(deltaSeconds);

    private void OnStudioRendererRender(double deltaSeconds) => _drawingService?.Render(deltaSeconds);

    private void ApplyCameraPose()
    {
        if (_drawingService == null || !_modelScene.IsBuilt)
            return;
        PlcCameraPose pose = _modelScene.CameraPose;
        _drawingService.SetCameraPose(pose.Target, pose.Distance, pose.PitchDegrees, pose.YawDegrees);
    }

    // ---- Page lifecycle ------------------------------------------------------------------------------------------

    public void OnPageOpened()
    {
        if (_initialized)
            return;
        _initialized = true;
        if (!_subscribed)
        {
            _subscribed = true;
            LocalizationService.Instance.LanguageChanged += OnStudioLanguageChanged;
            _runtime.ApiStatusChanged += OnStudioApiStatusChanged;
        }
        _loadingSettings = true;
        try
        {
            PopulateProviderCombo();
            LoadSettingsForm();
        }
        finally
        {
            _loadingSettings = false;
        }
        RefreshVendorList(null);
        AddChatBubble("assistant", LocalizationService.Instance["PlcStudioWelcome"]);
        ShowTab(chat: true);
        UpdateApiStatus();
        UpdateProviderBadge();
    }

    public void OnPageShown()
    {
        if (_rendererReady && !_closed)
            StudioRenderer.RequestRender();
    }

    public void OnPageHidden()
    {
        if (!_closed && _isPlaying)
            StopPlayback();
    }

    public void OnPageClosed()
    {
        if (_closed)
            return;
        _closed = true;
        _generationVersion++;
        if (_subscribed)
        {
            _subscribed = false;
            LocalizationService.Instance.LanguageChanged -= OnStudioLanguageChanged;
            _runtime.ApiStatusChanged -= OnStudioApiStatusChanged;
        }
        _clock.Stop();
        _isPlaying = false;
        _modelScene.Clear();
        _drawingService?.Unload();
        _drawingService = null;
    }

    private void OnStudioLanguageChanged()
    {
        if (_closed)
            return;
        UpdatePlayButton();
        UpdateProviderBadge();
        UpdateApiStatus();
    }

    private void OnStudioApiStatusChanged()
    {
        if (_closed)
            return;
        Dispatcher.UIThread.Post(UpdateApiStatus);
    }

    // ---- Helpers -------------------------------------------------------------------------------------------------

    private static IBrush Brush(string key)
    {
        if (Application.Current?.TryFindResource(key, out object? resource) == true && resource is IBrush brush)
            return brush;
        return new SolidColorBrush(Color.Parse("#808080"));
    }

    private void SetSettingsStatus(string text, string brushKey)
    {
        StudioSettingsStatus.Text = text;
        StudioSettingsStatus.Foreground = Brush(brushKey);
    }

    private void SetParamStatus(string text, string brushKey)
    {
        StudioParamStatus.Text = text;
        StudioParamStatus.Foreground = Brush(brushKey);
        StudioChatStatus.Text = text;
        StudioChatStatus.Foreground = Brush(brushKey);
    }

    private void ScrollChatToEnd()
    {
        Dispatcher.UIThread.Post(() =>
        {
            try { StudioChatScroll.ScrollToEnd(); } catch { /* layout not ready yet */ }
        });
    }

    // ---- Model settings overlay ----------------------------------------------------------------------------------

    private void PopulateProviderCombo()
    {
        var loc = LocalizationService.Instance;
        StudioProviderCombo.ItemsSource = ProviderLabelKeys.Select(k => loc[k]).ToList();
    }

    private void LoadSettingsForm()
    {
        PlcAiSettings settings = _runtime.Settings;
        int index = Array.IndexOf(ProviderKinds, settings.ProviderKind);
        StudioProviderCombo.SelectedIndex = index >= 0 ? index : 0;
        StudioBaseUrlBox.Text = settings.BaseUrl;
        StudioModelBox.Text = settings.Model;
        StudioTemperatureBox.Text = settings.Temperature.ToString("0.##", CultureInfo.InvariantCulture);
        StudioApiKeyBox.Text = _runtime.ApiKey;
        StudioApiEnabledCheck.IsChecked = settings.ThirdPartyApiEnabled;
        StudioApiPortBox.Text = settings.ThirdPartyApiPort.ToString(CultureInfo.InvariantCulture);
        StudioApiTokenBox.Text = settings.ThirdPartyApiToken;
        SetProviderFieldsEnabled(settings.ProviderKind != PlcAiSettings.ProviderOffline);
        UpdateProviderBadge();
    }

    private void SetProviderFieldsEnabled(bool enabled)
    {
        StudioBaseUrlBox.IsEnabled = enabled;
        StudioModelBox.IsEnabled = enabled;
        StudioApiKeyBox.IsEnabled = enabled;
    }

    private static string DefaultBaseUrl(string kind) => kind switch
    {
        PlcAiSettings.ProviderAnthropic => "https://api.anthropic.com",
        PlcAiSettings.ProviderOffline => "offline://planner",
        _ => "https://api.openai.com/v1"
    };

    private static string DefaultModel(string kind) => kind switch
    {
        PlcAiSettings.ProviderAnthropic => "claude-3-5-haiku-latest",
        PlcAiSettings.ProviderOffline => "offline-planner-v1",
        _ => "gpt-4o-mini"
    };

    private void OnStudioProviderChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings)
            return;
        int index = StudioProviderCombo.SelectedIndex;
        if (index < 0 || index >= ProviderKinds.Length)
            return;
        string kind = ProviderKinds[index];
        SetProviderFieldsEnabled(kind != PlcAiSettings.ProviderOffline);
        string? currentUrl = StudioBaseUrlBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(currentUrl) || ProviderKinds.Any(k => string.Equals(DefaultBaseUrl(k), currentUrl, StringComparison.OrdinalIgnoreCase)))
            StudioBaseUrlBox.Text = DefaultBaseUrl(kind);
        string? currentModel = StudioModelBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(currentModel) || ProviderKinds.Any(k => string.Equals(DefaultModel(k), currentModel, StringComparison.OrdinalIgnoreCase)))
            StudioModelBox.Text = DefaultModel(kind);
    }

    private void OnStudioOpenSettings(object? sender, RoutedEventArgs e)
    {
        StudioSettingsPanel.IsVisible = true;
        UpdateApiStatus();
    }

    private void OnStudioCloseSettings(object? sender, RoutedEventArgs e)
    {
        StudioSettingsPanel.IsVisible = false;
    }

    private bool TryReadSettingsForm(out PlcAiSettings settings, out string? errorKey)
    {
        var loc = LocalizationService.Instance;
        settings = new PlcAiSettings();
        errorKey = null;
        int index = StudioProviderCombo.SelectedIndex;
        string kind = index >= 0 && index < ProviderKinds.Length ? ProviderKinds[index] : PlcAiSettings.ProviderOpenAi;
        string baseUrl = (StudioBaseUrlBox.Text ?? "").Trim();
        string model = (StudioModelBox.Text ?? "").Trim();
        if (kind == PlcAiSettings.ProviderOffline)
        {
            baseUrl = DefaultBaseUrl(kind);
            model = DefaultModel(kind);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(baseUrl) || !Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                errorKey = "PlcStudioSettingsInvalidUrl";
                return false;
            }
            if (string.IsNullOrWhiteSpace(model))
            {
                errorKey = "PlcStudioSettingsInvalidModel";
                return false;
            }
        }
        if (!double.TryParse((StudioTemperatureBox.Text ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double temperature)
            || double.IsNaN(temperature) || double.IsInfinity(temperature) || temperature < 0 || temperature > 2)
        {
            errorKey = "PlcStudioSettingsInvalidTemperature";
            return false;
        }
        if (!int.TryParse((StudioApiPortBox.Text ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int port) || port < 1024 || port > 65535)
        {
            errorKey = "PlcStudioSettingsInvalidPort";
            return false;
        }
        settings = new PlcAiSettings
        {
            ProviderKind = kind,
            BaseUrl = baseUrl,
            Model = model,
            Temperature = temperature,
            ThirdPartyApiEnabled = StudioApiEnabledCheck.IsChecked == true,
            ThirdPartyApiPort = port,
            ThirdPartyApiToken = (StudioApiTokenBox.Text ?? "").Trim()
        };
        return true;
    }

    private void OnStudioSaveSettings(object? sender, RoutedEventArgs e)
    {
        if (_closed) return;
        if (!TryReadSettingsForm(out PlcAiSettings settings, out string? errorKey))
        {
            SetSettingsStatus(LocalizationService.Instance[errorKey!], "AccentRedBrush");
            return;
        }
        _runtime.ApplySettings(settings, StudioApiKeyBox.Text ?? "", persist: true);
        LoadSettingsForm();
        UpdateApiStatus();
        SetSettingsStatus(LocalizationService.Instance["PlcStudioSettingsSaved"], "AccentGreenBrush");
    }

    private void OnStudioTestConnection(object? sender, RoutedEventArgs e)
    {
        if (_closed) return;
        if (!TryReadSettingsForm(out PlcAiSettings settings, out string? errorKey))
        {
            SetSettingsStatus(LocalizationService.Instance[errorKey!], "AccentRedBrush");
            return;
        }
        string apiKey = StudioApiKeyBox.Text ?? "";
        SafeUiAction.Run(() => TestConnectionAsync(settings, apiKey), OnStudioActionError);
    }

    private async Task TestConnectionAsync(PlcAiSettings settings, string apiKey)
    {
        var loc = LocalizationService.Instance;
        SetSettingsStatus(loc["PlcStudioTestingConnection"], "TextSecondaryBrush");
        PlcAiConnectionTestResult result = await _runtime.TestConnectionAsync(settings, apiKey, CancellationToken.None);
        if (_closed) return;
        if (result.Ok)
            SetSettingsStatus(string.Format(CultureInfo.InvariantCulture, loc["PlcStudioConnectionOkFormat"], result.ElapsedMs, result.Message), "AccentGreenBrush");
        else
            SetSettingsStatus(string.Format(CultureInfo.InvariantCulture, loc["PlcStudioConnectionFailedFormat"], result.Message), "AccentRedBrush");
    }

    private void UpdateProviderBadge()
    {
        PlcAiSettings settings = _runtime.Settings;
        int index = Array.IndexOf(ProviderKinds, settings.ProviderKind);
        string label = LocalizationService.Instance[ProviderLabelKeys[index >= 0 ? index : 0]];
        StudioProviderBadge.Text = string.Format(CultureInfo.InvariantCulture, LocalizationService.Instance["PlcStudioProviderBadgeFormat"], label, settings.Model);
    }

    private void UpdateApiStatus()
    {
        if (_closed) return;
        var loc = LocalizationService.Instance;
        PlcThirdPartyApiStatus status = _runtime.ApiStatus;
        if (status.Running)
        {
            StudioApiStatusText.Text = string.Format(CultureInfo.InvariantCulture, loc["PlcStudioApiRunningFormat"], status.Port);
            StudioApiStatusText.Foreground = Brush("AccentGreenBrush");
        }
        else if (!string.IsNullOrWhiteSpace(status.Error))
        {
            StudioApiStatusText.Text = string.Format(CultureInfo.InvariantCulture, loc["PlcStudioApiErrorFormat"], status.Error);
            StudioApiStatusText.Foreground = Brush("AccentRedBrush");
        }
        else
        {
            StudioApiStatusText.Text = loc["PlcStudioApiStopped"];
            StudioApiStatusText.Foreground = Brush("TextSecondaryBrush");
        }
    }

    // ---- Chat ----------------------------------------------------------------------------------------------------

    private Border AddChatBubble(string role, string content, bool isError = false, bool pending = false)
    {
        var loc = LocalizationService.Instance;
        bool isUser = string.Equals(role, "user", StringComparison.OrdinalIgnoreCase);
        var header = new TextBlock
        {
            Text = loc[isUser ? "PlcStudioRoleUser" : "PlcStudioRoleAssistant"],
            FontSize = 10.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = isUser ? Brush("TextSecondaryBrush") : Brush("AccentBlueBrush")
        };
        var body = new TextBlock
        {
            Text = content,
            FontSize = 12,
            LineHeight = 18,
            TextWrapping = TextWrapping.Wrap,
            Foreground = pending ? Brush("TextTertiaryBrush") : Brush("TextPrimaryBrush")
        };
        var bubble = new Border
        {
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(10, 8, 10, 9),
            BorderThickness = new Thickness(1),
            Background = isError ? Brush("DangerSoftBrush") : isUser ? Brush("SelectedBgBrush") : Brush("CardBgBrush"),
            BorderBrush = isError ? Brush("AccentRedBrush") : Brush("HairlineBrush"),
            Child = new StackPanel { Spacing = 4, Children = { header, body } }
        };
        StudioChatMessages.Children.Add(bubble);
        ScrollChatToEnd();
        return bubble;
    }

    private void RemoveChatBubble(Border? bubble)
    {
        if (bubble != null && StudioChatMessages.Children.Contains(bubble))
            StudioChatMessages.Children.Remove(bubble);
    }

    private void OnStudioSend(object? sender, RoutedEventArgs e)
    {
        if (_closed || _sending) return;
        SafeUiAction.Run(() => SendCurrentPromptAsync(null), OnStudioActionError);
    }

    private void OnStudioChatInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            return;
        e.Handled = true;
        if (!_sending)
            SafeUiAction.Run(() => SendCurrentPromptAsync(null), OnStudioActionError);
    }

    private void OnStudioQuickPrompt(object? sender, RoutedEventArgs e)
    {
        if (_closed || _sending) return;
        if (sender is not Button { Tag: string tag }) return;
        string key = tag switch
        {
            "process" => "PlcStudioQuickPromptProcessText",
            "traffic" => "PlcStudioQuickPromptTrafficText",
            _ => "PlcStudioQuickPromptConveyorText"
        };
        string prompt = LocalizationService.Instance[key];
        SafeUiAction.Run(() => SendCurrentPromptAsync(prompt), OnStudioActionError);
    }

    private async Task SendCurrentPromptAsync(string? overridePrompt)
    {
        if (_closed || _sending) return;
        string prompt = (overridePrompt ?? StudioChatInput.Text ?? "").Trim();
        if (prompt.Length == 0)
            return;
        if (overridePrompt == null)
            StudioChatInput.Text = "";
        _sending = true;
        int version = ++_generationVersion;
        StudioSendButton.IsEnabled = false;
        var loc = LocalizationService.Instance;
        StudioChatStatus.Text = loc["PlcStudioThinking"];
        StudioChatStatus.Foreground = Brush("TextSecondaryBrush");
        AddChatBubble("user", prompt);
        Border pendingBubble = AddChatBubble("assistant", loc["PlcStudioThinking"], pending: true);
        try
        {
            var historySnapshot = _chatHistory.ToList();
            PlcGeneratedAsset asset = await _runtime.GenerateAsync(prompt, historySnapshot, CancellationToken.None);
            if (_closed || version != _generationVersion)
                return;
            RemoveChatBubble(pendingBubble);
            _chatHistory.Add(new PlcChatMessage("user", prompt));
            _chatHistory.Add(new PlcChatMessage("assistant", asset.Reply));
            AddChatBubble("assistant", asset.Reply + "\n\n" + BuildSummaryText(asset));
            StudioChatStatus.Text = "";
            ApplyAsset(asset, autoPlay: true, updateParamsPanel: true);
        }
        catch (OperationCanceledException)
        {
            RemoveChatBubble(pendingBubble);
        }
        catch (Exception ex)
        {
            if (_closed || version != _generationVersion)
                return;
            RemoveChatBubble(pendingBubble);
            string errorText = FormatGenerationError(ex);
            AddChatBubble("assistant", errorText, isError: true);
            StudioChatStatus.Text = string.Format(CultureInfo.InvariantCulture, loc["PlcStudioGenerationFailedFormat"], ex.Message);
            StudioChatStatus.Foreground = Brush("AccentRedBrush");
        }
        finally
        {
            _sending = false;
            if (!_closed)
                StudioSendButton.IsEnabled = true;
        }
    }

    private static string FormatGenerationError(Exception ex)
    {
        var loc = LocalizationService.Instance;
        string text = string.Format(CultureInfo.InvariantCulture, loc["PlcStudioGenerationFailedFormat"], ex.Message);
        if (ex is PlcAgentException agent && agent.Details.Count > 0)
            text += "\n" + string.Format(CultureInfo.InvariantCulture, loc["PlcStudioDetailsFormat"], string.Join("; ", agent.Details.Take(6)));
        return text;
    }

    private static string BuildSummaryText(PlcGeneratedAsset asset)
    {
        var loc = LocalizationService.Instance;
        var lines = new List<string>();
        PlcVendorProfile? profile = asset.Profile;
        if (profile != null)
            lines.Add(string.Format(CultureInfo.InvariantCulture, loc["PlcStudioSummaryVendor"], profile.Vendor, profile.Family, asset.Scenario.VendorProfileId));
        if (asset.ProfileRegistered)
            lines.Add(string.Format(CultureInfo.InvariantCulture, loc["PlcStudioSummaryProfileAi"], asset.Scenario.VendorProfileId));
        lines.Add(string.Format(CultureInfo.InvariantCulture, loc["PlcStudioSummaryScenario"], asset.Scenario.Name ?? "",
            asset.Result.ScanCount, asset.Result.DurationMs, asset.Scenario.Rungs?.Count ?? 0, asset.Result.Trace.Count));
        int nodes = asset.ModelSpec?.Nodes?.Count ?? 0;
        int bound = asset.ModelSpec?.Nodes?.Count(n => n != null && (!string.IsNullOrWhiteSpace(n.BindBit) || !string.IsNullOrWhiteSpace(n.BindRegister))) ?? 0;
        lines.Add(string.Format(CultureInfo.InvariantCulture, loc["PlcStudioSummaryModel"], asset.ModelSpec?.Name ?? "", nodes, bound));
        var on = asset.Result.Outputs.Where(kv => kv.Value).Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal).ToList();
        lines.Add(string.Format(CultureInfo.InvariantCulture, loc["PlcStudioSummaryOutputs"], on.Count > 0 ? string.Join(", ", on) : loc["PlcStudioSummaryNone"]));
        if (asset.Warnings.Count > 0)
        {
            string warnings = string.Join(" | ", asset.Warnings.Take(4));
            if (asset.Warnings.Count > 4) warnings += " ...";
            lines.Add(string.Format(CultureInfo.InvariantCulture, loc["PlcStudioSummaryWarnings"], warnings));
        }
        return string.Join("\n", lines);
    }

    private void OnStudioActionError(Exception ex)
    {
        if (_closed) return;
        string text = FormatGenerationError(ex);
        AddChatBubble("assistant", text, isError: true);
        StudioChatStatus.Text = string.Format(CultureInfo.InvariantCulture, LocalizationService.Instance["PlcStudioGenerationFailedFormat"], ex.Message);
        StudioChatStatus.Foreground = Brush("AccentRedBrush");
    }

    // ---- Tabs ----------------------------------------------------------------------------------------------------

    private void OnStudioChatTabClick(object? sender, RoutedEventArgs e) => ShowTab(chat: true);

    private void OnStudioParamsTabClick(object? sender, RoutedEventArgs e) => ShowTab(chat: false);

    private void ShowTab(bool chat)
    {
        StudioChatScroll.IsVisible = chat;
        StudioChatComposer.IsVisible = chat;
        StudioParamsPanel.IsVisible = !chat;
        StudioParamsFooter.IsVisible = !chat;
        StudioChatTabButton.IsChecked = chat;
        StudioParamsTabButton.IsChecked = !chat;
    }

    // ---- Generated asset -> 3D + playback ------------------------------------------------------------------------

    private void ApplyAsset(PlcGeneratedAsset asset, bool autoPlay, bool updateParamsPanel)
    {
        _currentAsset = asset;
        _timeline = new PlcLocalTimeline(asset.Result);
        var fallbackSpec = new PlcModelSpec(string.IsNullOrWhiteSpace(asset.Scenario.Name) ? "AI Generated Cell" : asset.Scenario.Name + " Model",
            null, new List<PlcModelNode>(), null);
        _modelScene.Build(asset.ModelSpec ?? fallbackSpec);
        ApplyCameraPose();
        StudioModelTitle.Text = string.IsNullOrWhiteSpace(asset.ModelSpec?.Name) ? asset.Scenario.Name ?? "" : asset.ModelSpec!.Name!;
        StudioEmptyPanel.IsVisible = false;

        _updatingSlider = true;
        try
        {
            StudioTimelineSlider.Minimum = 0;
            StudioTimelineSlider.Maximum = Math.Max(1.0, _timeline.DurationMs);
            StudioTimelineSlider.Value = 0;
            StudioTimelineSlider.IsEnabled = true;
        }
        finally
        {
            _updatingSlider = false;
        }
        _playbackTimeMs = 0;
        ApplyStateAt(0);
        if (autoPlay)
            StartPlayback();
        else
            StopPlayback();
        UpdatePlayButton();
        if (updateParamsPanel)
            LoadParamsFromScenario(asset);
        StudioRenderer.RequestRender();
    }

    private void ApplyStateAt(double timeMs)
    {
        if (_timeline == null)
            return;
        double max = Math.Max(1.0, _timeline.DurationMs);
        _playbackTimeMs = Math.Clamp(timeMs, 0, max);
        PlcLocalState state = _timeline.StateAt(_playbackTimeMs);
        _modelScene.ApplyState(state);

        if (!_updatingSlider)
        {
            _updatingSlider = true;
            try
            {
                StudioTimelineSlider.Value = _playbackTimeMs;
            }
            finally
            {
                _updatingSlider = false;
            }
        }
        var loc = LocalizationService.Instance;
        StudioTimeText.Text = string.Format(CultureInfo.InvariantCulture, loc["PlcTimeFormat"], _playbackTimeMs, _timeline.DurationMs);
        IEnumerable<string> outputKeys = _currentAsset != null ? _currentAsset.Result.Outputs.Keys : Enumerable.Empty<string>();
        List<string> outputsOn = outputKeys
            .Where(a => state.Bit(a))
            .OrderBy(a => a, StringComparer.Ordinal)
            .ToList();
        StudioHudText.Text = string.Format(CultureInfo.InvariantCulture, loc["PlcStudioHudFormat"], _playbackTimeMs, _timeline.DurationMs,
            outputsOn.Count > 0 ? string.Join(", ", outputsOn) : loc["PlcStudioSummaryNone"]);
    }

    private void OnStudioPlaybackTick(TimeSpan delta)
    {
        if (_closed || !_isPlaying || _timeline == null)
            return;
        double next = _playbackTimeMs + delta.TotalMilliseconds * _speed;
        if (next >= _timeline.DurationMs)
        {
            ApplyStateAt(_timeline.DurationMs);
            StopPlayback();
        }
        else
        {
            ApplyStateAt(next);
        }
    }

    private void StartPlayback()
    {
        if (_timeline == null || _closed)
            return;
        if (_playbackTimeMs >= _timeline.DurationMs)
            _playbackTimeMs = 0;
        _isPlaying = true;
        _clock.Start(OnStudioPlaybackTick);
        UpdatePlayButton();
    }

    private void StopPlayback()
    {
        _isPlaying = false;
        _clock.Stop();
        UpdatePlayButton();
    }

    private void OnStudioPlayPause(object? sender, RoutedEventArgs e)
    {
        if (_timeline == null)
            return;
        if (_isPlaying)
            StopPlayback();
        else
            StartPlayback();
    }

    private void OnStudioRestart(object? sender, RoutedEventArgs e)
    {
        if (_timeline == null)
            return;
        ApplyStateAt(0);
    }

    private void OnStudioTimelineChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_updatingSlider || _timeline == null)
            return;
        ApplyStateAt(e.NewValue);
    }

    private void OnStudioSpeedChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingSpeed)
            return;
        int index = StudioSpeedCombo.SelectedIndex;
        if (index >= 0 && index < SpeedValues.Length)
            _speed = SpeedValues[index];
    }

    private void UpdatePlayButton()
    {
        if (StudioPlayPauseText == null || StudioPlayPauseIcon == null)
            return;
        var loc = LocalizationService.Instance;
        StudioPlayPauseText.Text = loc[_isPlaying ? "PlcPause" : "PlcPlay"];
        if (Application.Current?.TryFindResource(_isPlaying ? "IconPause" : "IconPlay", out object? icon) == true && icon is Geometry geometry)
            StudioPlayPauseIcon.Data = geometry;
    }

    // ---- Parameters panel ----------------------------------------------------------------------------------------

    private void RefreshVendorList(string? selectId)
    {
        _updatingVendors = true;
        try
        {
            _vendors = _runtime.Profiles.All;
            StudioVendorCombo.ItemsSource = _vendors.Select(p => $"{p.Vendor} - {p.Family}").ToList();
            int index = FindVendorIndex(selectId);
            StudioVendorCombo.SelectedIndex = index >= 0 ? index : (_vendors.Count > 0 ? 0 : -1);
        }
        finally
        {
            _updatingVendors = false;
        }
        ShowSelectedVendorInfo();
        RebuildParamEditors(_currentAsset?.Scenario);
    }

    private int FindVendorIndex(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return -1;
        for (int i = 0; i < _vendors.Count; i++)
        {
            if (string.Equals(_vendors[i].Id, id.Trim(), StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    private PlcVendorProfile? SelectedVendor()
    {
        int index = StudioVendorCombo.SelectedIndex;
        return index >= 0 && index < _vendors.Count ? _vendors[index] : null;
    }

    private void ShowSelectedVendorInfo()
    {
        PlcVendorProfile? profile = SelectedVendor();
        if (profile == null)
        {
            StudioVendorDescription.Text = "";
            StudioVendorMetaText.Text = "";
            return;
        }
        var loc = LocalizationService.Instance;
        string sourceKey = (profile.Source ?? "").ToLowerInvariant() switch
        {
            "builtin" => "PlcStudioSourceBuiltin",
            "ai" => "PlcStudioSourceAi",
            _ => "PlcStudioSourceCustom"
        };
        StudioVendorDescription.Text = profile.Description;
        StudioVendorMetaText.Text = string.Format(CultureInfo.InvariantCulture, loc["PlcStudioVendorMetaFormat"],
            profile.Source ?? "custom", profile.Protocols.Count, profile.Parameters.Count, loc[sourceKey]);
    }

    private void OnStudioVendorChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingVendors)
            return;
        ShowSelectedVendorInfo();
        RebuildParamEditors(_currentAsset?.Scenario);
    }

    private void RebuildParamEditors(PlcLocalScenario? scenario)
    {
        _paramEditors.Clear();
        StudioParamList.Children.Clear();
        PlcVendorProfile? profile = SelectedVendor();
        if (profile == null)
            return;
        foreach (PlcParameterSpec spec in profile.Parameters)
        {
            double? value = spec.Default;
            if (scenario?.Parameters != null && scenario.Parameters.TryGetValue(spec.Key, out double overrideValue))
                value = overrideValue;
            string unit = string.IsNullOrWhiteSpace(spec.Unit) ? "" : $" ({spec.Unit})";
            var label = new TextBlock
            {
                Text = spec.Label + unit,
                FontSize = 12,
                Foreground = Brush("TextPrimaryBrush"),
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            };
            string range = $"{spec.Min?.ToString("0.###", CultureInfo.InvariantCulture) ?? "-"}..{spec.Max?.ToString("0.###", CultureInfo.InvariantCulture) ?? "-"} {spec.Unit ?? ""}".Trim();
            ToolTip.SetTip(label, $"{spec.Description ?? spec.Label} [{range}]");
            var box = new TextBox
            {
                Text = value.HasValue ? value.Value.ToString("0.####", CultureInfo.InvariantCulture) : "",
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                MinHeight = 30,
                Height = 30,
                Width = 84,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                Tag = spec.Key
            };
            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,92"),
                ColumnSpacing = 8
            };
            row.Children.Add(label);
            Grid.SetColumn(box, 1);
            row.Children.Add(box);
            StudioParamList.Children.Add(row);
            _paramEditors[spec.Key] = box;
        }
    }

    private void LoadParamsFromScenario(PlcGeneratedAsset asset)
    {
        string? vendorId = asset.Scenario.VendorProfileId;
        _updatingVendors = true;
        try
        {
            _vendors = _runtime.Profiles.All;
            StudioVendorCombo.ItemsSource = _vendors.Select(p => $"{p.Vendor} - {p.Family}").ToList();
            int index = FindVendorIndex(vendorId);
            StudioVendorCombo.SelectedIndex = index >= 0 ? index : (_vendors.Count > 0 ? 0 : -1);
        }
        finally
        {
            _updatingVendors = false;
        }
        ShowSelectedVendorInfo();
        RebuildParamEditors(asset.Scenario);
        StudioDurationBox.Text = (asset.Result.DurationMs > 0 ? asset.Result.DurationMs : asset.Scenario.DurationMs ?? 4000).ToString(CultureInfo.InvariantCulture);
        StudioParamsHint.IsVisible = false;
        StudioParamStatus.Text = "";
    }

    private void OnStudioRun(object? sender, RoutedEventArgs e) => RunFromParameters();

    private void OnStudioRunAgain(object? sender, RoutedEventArgs e) => RunFromParameters();

    private void RunFromParameters()
    {
        if (_closed)
            return;
        var loc = LocalizationService.Instance;
        try
        {
            if (_currentAsset == null)
            {
                SetParamStatus(loc["PlcStudioParamsNoScenario"], "AccentRedBrush");
                return;
            }
            PlcVendorProfile? profile = SelectedVendor();
            if (profile == null)
            {
                SetParamStatus(loc["PlcStudioParamsNoScenario"], "AccentRedBrush");
                return;
            }
            if (!long.TryParse((StudioDurationBox.Text ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long duration)
                || duration < 1 || duration > PlcLocalSimulator.MaxDurationMs)
            {
                SetParamStatus(loc["PlcStudioParamsInvalidDuration"], "AccentRedBrush");
                return;
            }
            var overrides = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (PlcParameterSpec spec in profile.Parameters)
            {
                if (!_paramEditors.TryGetValue(spec.Key, out TextBox? box))
                    continue;
                string raw = (box.Text ?? "").Trim();
                double min = spec.Min ?? double.MinValue;
                double max = spec.Max ?? double.MaxValue;
                if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
                    || double.IsNaN(value) || double.IsInfinity(value) || value < min || value > max)
                {
                    string minText = spec.Min?.ToString("0.###", CultureInfo.InvariantCulture) ?? "-inf";
                    string maxText = spec.Max?.ToString("0.###", CultureInfo.InvariantCulture) ?? "+inf";
                    SetParamStatus(string.Format(CultureInfo.InvariantCulture, loc["PlcStudioParamsInvalidNumber"], spec.Label, minText, maxText), "AccentRedBrush");
                    return;
                }
                overrides[spec.Key] = value;
            }
            PlcLocalScenario scenario = _currentAsset.Scenario with
            {
                VendorProfileId = profile.Id,
                Parameters = overrides,
                DurationMs = duration,
                ScanCycleMs = null
            };
            IReadOnlyList<string> errors = _runtime.Simulator.Validate(scenario);
            if (errors.Count > 0)
            {
                SetParamStatus(string.Format(CultureInfo.InvariantCulture, loc["PlcStudioParamsValidationFailed"], string.Join("; ", errors.Take(5))), "AccentRedBrush");
                return;
            }
            PlcLocalResult result = _runtime.Simulator.Run(scenario);
            PlcGeneratedAsset updated = _currentAsset with
            {
                Scenario = scenario,
                Result = result,
                Profile = profile,
                ProfileRegistered = string.Equals(profile.Source, "ai", StringComparison.OrdinalIgnoreCase)
            };
            _runtime.Assets.Update(updated);
            ApplyAsset(updated, autoPlay: true, updateParamsPanel: false);
            SetParamStatus(loc["PlcStudioParamsApplied"], "AccentGreenBrush");
        }
        catch (Exception ex)
        {
            SetParamStatus(string.Format(CultureInfo.InvariantCulture, loc["PlcStudioGenerationFailedFormat"], ex.Message), "AccentRedBrush");
        }
    }
}
