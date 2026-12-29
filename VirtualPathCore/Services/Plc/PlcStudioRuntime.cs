using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using VirtualPathCore.Models.Plc;

namespace VirtualPathCore.Services.Plc;

/// <summary>Snapshot of the local third-party HTTP API listener state.</summary>
public sealed record PlcThirdPartyApiStatus(bool Running, int Port, string? Error);

/// <summary>
/// Shared PLC AI studio session: vendor profile registry, deterministic simulator, AI agent, generated asset
/// library, persisted AI/API settings and the optional loopback HTTP server that lets third-party tools call the
/// same parameters, scenarios and AI generator. One instance is owned by the desktop app; tests build isolated
/// instances with temp stores and ephemeral ports.
/// </summary>
public sealed class PlcStudioRuntime : IDisposable
{
    private readonly object _apiGate = new();
    private PlcThirdPartyApiServer? _apiServer;
    private PlcThirdPartyApiStatus _apiStatus = new(false, 0, null);
    private bool _disposed;

    public PlcProfileRegistry Profiles { get; }
    public PlcLocalSimulator Simulator { get; }
    public PlcStudioStore Store { get; }
    public PlcAgentService Agent { get; }
    public PlcAssetLibrary Assets { get; }
    public PlcAiSettings Settings { get; private set; }
    public string ApiKey { get; set; }
    public PlcThirdPartyApiStatus ApiStatus => _apiStatus;

    public event Action? SettingsChanged;
    public event Action? ApiStatusChanged;

    public PlcStudioRuntime() : this(new PlcStudioStore())
    {
    }

    public PlcStudioRuntime(PlcStudioStore store, PlcProfileRegistry? profiles = null, PlcLocalSimulator? simulator = null,
        IPlcAiProvider? provider = null, string? apiKey = null)
    {
        Store = store ?? throw new ArgumentNullException(nameof(store));
        Profiles = profiles ?? new PlcProfileRegistry();
        Simulator = simulator ?? new PlcLocalSimulator(Profiles);
        Agent = new PlcAgentService(Profiles, Simulator, provider);
        Assets = new PlcAssetLibrary();
        Settings = PlcAiSettings.Normalize(store.Load());
        ApiKey = apiKey ?? Environment.GetEnvironmentVariable(PlcAiSettings.ApiKeyEnvironmentVariable) ?? "";
    }

    /// <summary>Applies new AI/API settings (persisted to plc-studio.json) and restarts the API if its bind options changed.</summary>
    public void ApplySettings(PlcAiSettings settings, string? apiKey = null, bool persist = true)
    {
        PlcAiSettings normalized = PlcAiSettings.Normalize(settings);
        bool previousEnabled = Settings.ThirdPartyApiEnabled;
        int previousPort = Settings.ThirdPartyApiPort;
        Settings = normalized;
        if (apiKey != null) ApiKey = apiKey.Trim();
        if (persist) Store.Save(normalized);
        SettingsChanged?.Invoke();

        bool bindChanged = normalized.ThirdPartyApiEnabled != previousEnabled || normalized.ThirdPartyApiPort != previousPort;
        if (bindChanged)
        {
            lock (_apiGate)
            {
                StopCore();
                if (normalized.ThirdPartyApiEnabled)
                    StartCore(null);
            }
        }
        else if (!normalized.ThirdPartyApiEnabled && _apiServer != null)
        {
            lock (_apiGate) StopCore();
        }
    }

    /// <summary>Starts the HTTP server on launch when the saved settings enable it; failures are captured in ApiStatus.</summary>
    public void EnsureAutoStarted()
    {
        if (!Settings.ThirdPartyApiEnabled) return;
        lock (_apiGate)
        {
            if (_apiServer != null) return;
            StartCore(null);
        }
    }

    /// <summary>Starts (or restarts) the loopback third-party API. Pass <paramref name="portOverride"/> = 0 for an ephemeral test port.</summary>
    public void StartThirdPartyApi(int? portOverride = null)
    {
        lock (_apiGate)
        {
            StopCore();
            StartCore(portOverride);
        }
    }

    public void RestartThirdPartyApi()
    {
        lock (_apiGate)
        {
            StopCore();
            StartCore(null);
        }
    }

    public void StopThirdPartyApi()
    {
        lock (_apiGate) StopCore();
    }

    private void StartCore(int? portOverride)
    {
        if (_disposed) return;
        int requestedPort = portOverride ?? Settings.ThirdPartyApiPort;
        PlcThirdPartyApiServer? server = null;
        try
        {
            server = new PlcThirdPartyApiServer(this, requestedPort);
            server.Start();
            _apiServer = server;
            SetApiStatus(new PlcThirdPartyApiStatus(true, server.Port, null));
        }
        catch (Exception ex)
        {
            server?.Dispose();
            _apiServer = null;
            SetApiStatus(new PlcThirdPartyApiStatus(false, requestedPort, ex.Message));
        }
    }

    private void StopCore()
    {
        PlcThirdPartyApiServer? old = _apiServer;
        _apiServer = null;
        try { old?.Dispose(); } catch { /* listener already stopped */ }
        if (old != null || _apiStatus.Running || _apiStatus.Error != null)
            SetApiStatus(new PlcThirdPartyApiStatus(false, Settings.ThirdPartyApiPort, null));
    }

    private void SetApiStatus(PlcThirdPartyApiStatus status)
    {
        _apiStatus = status;
        try { ApiStatusChanged?.Invoke(); } catch { /* listeners must not break lifecycle */ }
    }

    /// <summary>Runs one AI agent turn with the active settings and stores the result in the asset library.</summary>
    public async Task<PlcGeneratedAsset> GenerateAsync(string prompt, IReadOnlyList<PlcChatMessage>? history = null,
        CancellationToken cancellationToken = default)
    {
        PlcAgentTurn turn = await Agent.GenerateAsync(prompt, Settings, ApiKey, history, cancellationToken).ConfigureAwait(false);
        return Assets.Add(turn, prompt);
    }

    public Task<PlcAiConnectionTestResult> TestConnectionAsync(PlcAiSettings settings, string? apiKey,
        CancellationToken cancellationToken = default)
        => Agent.TestConnectionAsync(settings, apiKey, cancellationToken);

    public void Dispose()
    {
        lock (_apiGate)
        {
            if (_disposed) return;
            _disposed = true;
            StopCore();
        }
    }
}
