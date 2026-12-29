using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace VirtualPathCore.Tests;

/// <summary>Static wiring checks for the AI PLC simulation studio: menu entry, chat UI, settings UI, parameters, renderer host and localization parity.</summary>
public class PlcAiStudioWiringTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "VirtualPathCore", "Views")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Repository root not found.");
    }

    private static string Read(params string[] parts)
        => File.ReadAllText(Path.Combine(new[] { RepoRoot() }.Concat(parts).ToArray()));

    [Fact]
    public void ToolsMenu_EntryAndMainWindowHandler_OpenTheAiStudio()
    {
        string menu = Read("VirtualPathCore", "Views", "Components", "AppMenu.axaml");
        Assert.Contains("Header=\"{DynamicResource ToolPlcAiStudio}\" Click=\"OpenPlcAiStudio\"", menu);

        string menuCode = Read("VirtualPathCore", "Views", "Components", "AppMenu.axaml.cs");
        Assert.Contains("public event EventHandler<RoutedEventArgs>? PlcAiStudioClicked;", menuCode);
        Assert.Contains("PlcAiStudioClicked?.Invoke(this, e);", menuCode);

        string mainWindow = Read("VirtualPathCore", "Views", "MainWindow.axaml");
        Assert.Contains("PlcAiStudioClicked=\"OpenPlcAiStudio\"", mainWindow);

        string mainCode = Read("VirtualPathCore", "Views", "MainWindow.axaml.cs");
        Assert.Contains("private void OpenPlcAiStudio(object? sender, RoutedEventArgs e)", mainCode);
        Assert.Contains("OpenToolTab(\"plc-ai-studio\", \"ToolPlcAiStudio\", \"IconSliders\", () => new PlcAiStudioView())", mainCode);
        Assert.DoesNotContain("new PlcAiStudioWindow()", mainCode);
    }

    [Fact]
    public void StudioView_WiresChatSettingsParametersRendererAndPlayback()
    {
        string xaml = Read("VirtualPathCore", "Views", "PlcAiStudioView.axaml");
        Assert.Contains("<UserControl", xaml);
        Assert.DoesNotContain("<Window", xaml);
        foreach (string expected in new[]
                 {
                     "<opengl:Renderer x:Name=\"StudioRenderer\"/>",
                     "Click=\"OnStudioOpenSettings\"", "Click=\"OnStudioCloseSettings\"",
                     "Click=\"OnStudioSaveSettings\"", "Click=\"OnStudioTestConnection\"",
                     "SelectionChanged=\"OnStudioProviderChanged\"",
                     "x:Name=\"StudioProviderCombo\"", "x:Name=\"StudioBaseUrlBox\"", "x:Name=\"StudioModelBox\"",
                     "x:Name=\"StudioApiKeyBox\"", "PasswordChar=\"●\"", "x:Name=\"StudioApiEnabledCheck\"",
                     "x:Name=\"StudioApiPortBox\"", "x:Name=\"StudioApiTokenBox\"", "x:Name=\"StudioApiStatusText\"",
                     "x:Name=\"StudioChatMessages\"", "x:Name=\"StudioChatInput\"", "x:Name=\"StudioSendButton\"",
                     "Click=\"OnStudioSend\"", "KeyDown=\"OnStudioChatInputKeyDown\"", "Click=\"OnStudioQuickPrompt\"",
                     "Click=\"OnStudioChatTabClick\"", "Click=\"OnStudioParamsTabClick\"",
                     "x:Name=\"StudioVendorCombo\"", "SelectionChanged=\"OnStudioVendorChanged\"",
                     "x:Name=\"StudioParamList\"", "x:Name=\"StudioDurationBox\"", "Click=\"OnStudioRun\"",
                     "Click=\"OnStudioRunAgain\"", "Click=\"OnStudioPlayPause\"", "Click=\"OnStudioRestart\"",
                     "ValueChanged=\"OnStudioTimelineChanged\"", "SelectionChanged=\"OnStudioSpeedChanged\"",
                     "x:Name=\"StudioTimelineSlider\"", "x:Name=\"StudioSpeedCombo\"",
                     "x:Name=\"StudioEmptyPanel\"", "x:Name=\"StudioSettingsPanel\"", "IsVisible=\"False\""
                 })
            Assert.Contains(expected, xaml);
        Assert.Contains("Tag=\"conveyor\"", xaml);
        Assert.Contains("Tag=\"process\"", xaml);
        Assert.Contains("Tag=\"traffic\"", xaml);

        string code = Read("VirtualPathCore", "Views", "PlcAiStudioView.axaml.cs");
        foreach (string expected in new[]
                 {
                     "SafeUiAction.Run(() => SendCurrentPromptAsync(null), OnStudioActionError)",
                     "SafeUiAction.Run(() => TestConnectionAsync(settings, apiKey), OnStudioActionError)",
                     "_runtime.GenerateAsync(prompt, historySnapshot, CancellationToken.None)",
                     "_runtime.Simulator.Validate(scenario)", "_runtime.Simulator.Run(scenario)",
                     "_runtime.TestConnectionAsync(settings, apiKey, CancellationToken.None)",
                     "_runtime.ApplySettings(settings, StudioApiKeyBox.Text ?? \"\", persist: true)",
                     "_modelScene.Build(asset.ModelSpec ?? fallbackSpec)",
                     "_modelScene.ApplyState(state)",
                     "new PlcLocalTimeline(asset.Result)",
                     "public partial class PlcAiStudioView : UserControl, IWorkspacePage",
                     "public void OnPageOpened()",
                     "public void OnPageClosed()",
                     "private void OnStudioRendererLoaded()",
                     "AddChatBubble(\"assistant\", LocalizationService.Instance[\"PlcStudioWelcome\"])"
                 })
            Assert.Contains(expected, code);
        Assert.DoesNotContain("async void", code);
        Assert.DoesNotContain(".Wait()", code);
        Assert.DoesNotContain(".Wait(", code);
        Assert.DoesNotContain(".GetAwaiter().GetResult()", code);
        Assert.DoesNotContain("PlcScenarioClient", code);
        Assert.DoesNotContain("PlcExampleSummary", code);
    }

    [Fact]
    public void AppStartup_OwnsRuntimeAndAutostartsThirdPartyApi()
    {
        string app = Read("VirtualPathCore", "App.axaml.cs");
        Assert.Contains("new PlcStudioRuntime()", app);
        Assert.Contains("public static PlcStudioRuntime PlcStudio => PlcStudioLazy.Value;", app);
        Assert.Contains("PlcStudio.EnsureAutoStarted();", app);
        Assert.Contains("PlcStudioLazy.Value.Dispose();", app);
    }

    [Fact]
    public void StudioLocalizationKeys_ExistNonEmptyInBothDictionaries()
    {
        static Dictionary<string, string> Load(string file)
        {
            XDocument doc = XDocument.Load(Path.Combine(RepoRoot(), "VirtualPathCore", "Resources", "Localization", file));
            return doc.Root!.Elements()
                .Where(e => e.Attribute(XName.Get("Key", "http://schemas.microsoft.com/winfx/2006/xaml")) != null)
                .ToDictionary(
                    e => e.Attribute(XName.Get("Key", "http://schemas.microsoft.com/winfx/2006/xaml"))!.Value,
                    e => e.Value,
                    StringComparer.Ordinal);
        }

        Dictionary<string, string> en = Load("Strings.en.axaml");
        Dictionary<string, string> zh = Load("Strings.zh-CN.axaml");
        List<string> studioKeys = en.Keys.Where(k => k.StartsWith("PlcStudio", StringComparison.Ordinal)).OrderBy(k => k, StringComparer.Ordinal).ToList();
        Assert.True(studioKeys.Count >= 80, $"Expected at least 80 PlcStudio localization keys, found {studioKeys.Count}");
        foreach (string key in studioKeys.Append("ToolPlcAiStudio"))
        {
            Assert.True(en.TryGetValue(key, out string? enValue) && !string.IsNullOrWhiteSpace(enValue), "Missing/empty EN key " + key);
            Assert.True(zh.TryGetValue(key, out string? zhValue) && !string.IsNullOrWhiteSpace(zhValue), "Missing/empty zh-CN key " + key);
        }
        foreach (string key in new[]
                 {
                     "ToolPlcAiStudio", "PlcStudioTitle", "PlcStudioOpenSettings", "PlcStudioSaveSettings", "PlcStudioTestConnection",
                     "PlcStudioSend", "PlcStudioChatPlaceholder", "PlcStudioTabChat", "PlcStudioTabParams",
                     "PlcStudioProviderOffline", "PlcStudioProviderOpenAi", "PlcStudioProviderAnthropic",
                     "PlcStudioApiKey", "PlcStudioApiSection", "PlcStudioRunSimulation", "PlcStudioWelcome",
                     "PlcStudioSummaryVendor", "PlcStudioParamsApplied", "PlcStudioApiHint", "PlcStudioHudFormat"
                 })
        {
            Assert.Contains(key, en.Keys);
            Assert.Contains(key, zh.Keys);
        }
    }
}
