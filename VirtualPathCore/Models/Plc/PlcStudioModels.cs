using System;
using System.Collections.Generic;
using System.Globalization;

namespace VirtualPathCore.Models.Plc;

/// <summary>One configurable PLC parameter exposed by a vendor profile (catalog + validation + UI).</summary>
public sealed record PlcParameterSpec(
    string Key,
    string Label,
    string Category,
    string? Unit = null,
    double? Min = null,
    double? Max = null,
    double? Default = null,
    string? Description = null);

/// <summary>
/// Vendor-specific address templates. Placeholders: <c>{index}</c> (channel index), <c>{byte}</c>
/// (index / 8) and <c>{bit}</c> (index % 8). The simulator uses canonical logical channels
/// (<c>I0</c>, <c>Q0</c>, <c>M0</c>, <c>D0</c>) and renders vendor addresses through these templates.
/// </summary>
public sealed record PlcAddressScheme(
    string InputBit,
    string OutputBit,
    string MemoryBit,
    string Register,
    string Timer,
    string Counter,
    string AnalogInput,
    string AnalogOutput)
{
    public string FormatInput(int index) => Format(InputBit, index);
    public string FormatOutput(int index) => Format(OutputBit, index);
    public string FormatMemory(int index) => Format(MemoryBit, index);
    public string FormatRegister(int index) => Format(Register, index);
    public string FormatTimer(int index) => Format(Timer, index);
    public string FormatCounter(int index) => Format(Counter, index);
    public string FormatAnalogInput(int index) => Format(AnalogInput, index);
    public string FormatAnalogOutput(int index) => Format(AnalogOutput, index);

    public static string Format(string? template, int index)
    {
        if (string.IsNullOrWhiteSpace(template))
            return index.ToString(CultureInfo.InvariantCulture);
        return template
            .Replace("{index}", index.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{byte}", (index / 8).ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{bit}", (index % 8).ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }
}

/// <summary>PLC vendor / family profile: parameter definitions, protocol list and address scheme.</summary>
public sealed record PlcVendorProfile(
    string Id,
    string Vendor,
    string Family,
    string Description,
    List<string> Protocols,
    PlcAddressScheme Addressing,
    List<PlcParameterSpec> Parameters,
    string Source = "builtin");

/// <summary>Canonical logical PLC address used by local scenarios: I (input), Q (output), M (memory bit), D (register).</summary>
public enum PlcLogicalArea
{
    Input,
    Output,
    Memory,
    Register
}

public readonly record struct PlcLogicalAddress(PlcLogicalArea Area, int Index)
{
    public bool IsBit => Area != PlcLogicalArea.Register;

    public string Canonical => Area switch
    {
        PlcLogicalArea.Input => "I" + Index.ToString(CultureInfo.InvariantCulture),
        PlcLogicalArea.Output => "Q" + Index.ToString(CultureInfo.InvariantCulture),
        PlcLogicalArea.Memory => "M" + Index.ToString(CultureInfo.InvariantCulture),
        _ => "D" + Index.ToString(CultureInfo.InvariantCulture)
    };

    public string Format(PlcVendorProfile? profile)
    {
        if (profile == null)
            return Canonical;
        PlcAddressScheme scheme = profile.Addressing;
        return Area switch
        {
            PlcLogicalArea.Input => scheme.FormatInput(Index),
            PlcLogicalArea.Output => scheme.FormatOutput(Index),
            PlcLogicalArea.Memory => scheme.FormatMemory(Index),
            _ => scheme.FormatRegister(Index)
        };
    }
}

/// <summary>Timed stimulus for the local PLC simulator (canonical addresses).</summary>
public sealed record PlcLocalEvent(
    long? AtMs = null,
    string? Kind = null,
    string? Address = null,
    double? Value = null,
    long? DurationMs = null);

/// <summary>A ladder contact (bit NO/NC or register comparison).</summary>
public sealed record PlcLocalCondition(
    string? Address = null,
    bool? NormallyClosed = null,
    string? Op = null,
    double? Value = null);

/// <summary>Rung output action: COIL, SET, RESET, TON, TOF or CTU.</summary>
public sealed record PlcLocalOutput(
    string? Kind = null,
    string? Address = null,
    string? Name = null,
    long? PresetMs = null,
    int? Preset = null,
    string? ResetAddress = null);

public sealed record PlcLocalRung(
    string? Id = null,
    string? Comment = null,
    List<PlcLocalCondition>? Conditions = null,
    List<List<PlcLocalCondition>>? Parallel = null,
    PlcLocalOutput? Output = null);

public sealed record PlcAnalogChannel(
    string? Channel = null,
    double? Raw = null,
    double? Value = null,
    double? Min = null,
    double? Max = null,
    string? Unit = null);

public sealed record PlcPidLoop(
    string? Name = null,
    double? Kp = null,
    double? Ki = null,
    double? Kd = null,
    double? Setpoint = null,
    double? InitialPv = null,
    double? ProcessGain = null,
    double? TimeConstantMs = null,
    double? DeadTimeMs = null,
    double? OutputMin = null,
    double? OutputMax = null,
    long? SampleMs = null);

public sealed record PlcPwmChannel(
    string? Name = null,
    string? Output = null,
    double? FrequencyHz = null,
    double? DutyPercent = null);

public sealed record PlcHscChannel(
    string? Name = null,
    string? Input = null,
    int? Preset = null);

/// <summary>An AI- or user-authored PLC simulation scenario for the built-in Core simulator.</summary>
public sealed record PlcLocalScenario(
    string? Name = null,
    string? Description = null,
    string? VendorProfileId = null,
    long? ScanCycleMs = null,
    long? DurationMs = null,
    Dictionary<string, double>? Parameters = null,
    List<PlcLocalEvent>? Events = null,
    List<PlcLocalRung>? Rungs = null,
    List<PlcAnalogChannel>? AnalogInputs = null,
    List<PlcAnalogChannel>? AnalogOutputs = null,
    List<PlcPidLoop>? PidLoops = null,
    List<PlcPwmChannel>? PwmChannels = null,
    List<PlcHscChannel>? HighSpeedCounters = null);

public sealed record PlcLocalTimerState(string Name, string Kind, string Output, double PresetMs, double ElapsedMs, bool Done);

public sealed record PlcLocalCounterState(string Name, string Output, int Preset, string? ResetAddress, int Count, bool Done);

public sealed record PlcLocalTraceEvent(long TMs, string Kind, string Address, string VendorAddress, object? Value);

public sealed record PlcAnalogResult(
    string Channel,
    double? Raw,
    double Value,
    double Min,
    double Max,
    string Unit,
    double Percent);

public sealed record PlcPidResult(
    string Name,
    double FinalPv,
    double FinalOutput,
    double MaxPv,
    double MinPv,
    double OvershootPercent,
    double SteadyError,
    int SampleCount);

public sealed record PlcPwmResult(
    string Name,
    string Output,
    string VendorOutput,
    double FrequencyHz,
    double DutyPercent,
    double PeriodUs,
    double OnTimeUs,
    double OffTimeUs);

public sealed record PlcHscResult(string Name, string Input, string VendorInput, int Preset, int Count, bool Reached);

/// <summary>Deterministic result of a local PLC parameter / logic simulation.</summary>
public sealed record PlcLocalResult(
    string SchemaVersion,
    string Name,
    string VendorProfileId,
    string Vendor,
    string Family,
    long ScanCycleMs,
    long DurationMs,
    int ScanCount,
    Dictionary<string, double> EffectiveParameters,
    Dictionary<string, bool> Inputs,
    Dictionary<string, bool> Outputs,
    Dictionary<string, bool> MemoryBits,
    Dictionary<string, int> Registers,
    Dictionary<string, string> AddressMap,
    List<PlcLocalTimerState> Timers,
    List<PlcLocalCounterState> Counters,
    List<PlcAnalogResult> AnalogInputs,
    List<PlcAnalogResult> AnalogOutputs,
    List<PlcPidResult> PidLoops,
    List<PlcPwmResult> PwmChannels,
    List<PlcHscResult> HighSpeedCounters,
    List<PlcLocalTraceEvent> Trace);

/// <summary>AI-generated procedural 3D node spec rendered by <c>PlcModelSceneBuilder</c>.</summary>
public sealed record PlcModelNode(
    string? Id = null,
    string? Name = null,
    string? Shape = null,
    double[]? Position = null,
    double[]? Size = null,
    double[]? Rotation = null,
    string? Color = null,
    double? Metallic = null,
    double? Roughness = null,
    double? Emissive = null,
    string? Detail = null,
    bool? Visible = null,
    string? BindBit = null,
    string? BindRegister = null,
    double? SpinDegreesPerUnit = null,
    double? EmissiveWhenOn = null,
    int? Sides = null,
    string? BindMode = null);

public sealed record PlcModelCamera(
    double[]? Target = null,
    double? Distance = null,
    double? PitchDegrees = null,
    double? YawDegrees = null);

public sealed record PlcModelSpec(
    string? Name = null,
    string? Description = null,
    List<PlcModelNode>? Nodes = null,
    PlcModelCamera? Camera = null);

/// <summary>
/// Settings for the AI agent and the local third-party HTTP API. The model API key is intentionally excluded from
/// this model (and from persisted JSON); <c>PlcStudioRuntime</c> keeps it in memory for the current session and can
/// seed it from the <see cref="ApiKeyEnvironmentVariable"/> environment variable.
/// </summary>
public sealed class PlcAiSettings
{
    public const string ProviderOpenAi = "openai";
    public const string ProviderAnthropic = "anthropic";
    public const string ProviderOffline = "offline";
    public const string ApiKeyEnvironmentVariable = "VIRTUALPATH_PLC_AI_KEY";

    /// <summary>One of <c>openai</c> (OpenAI-compatible chat completions), <c>anthropic</c> or <c>offline</c>.</summary>
    public string ProviderKind { get; set; } = ProviderOpenAi;
    public string BaseUrl { get; set; } = "https://api.openai.com/v1";
    public string Model { get; set; } = "gpt-4o-mini";
    public double Temperature { get; set; } = 0.2;
    public bool ThirdPartyApiEnabled { get; set; } = true;
    public int ThirdPartyApiPort { get; set; } = 5188;
    public string ThirdPartyApiToken { get; set; } = "";

    public static PlcAiSettings Normalize(PlcAiSettings? source)
    {
        var s = source ?? new PlcAiSettings();
        string kind = (s.ProviderKind ?? "").Trim().ToLowerInvariant();
        if (kind is not (ProviderOpenAi or ProviderAnthropic or ProviderOffline))
            kind = ProviderOpenAi;
        string baseUrl = (s.BaseUrl ?? "").Trim();
        string model = (s.Model ?? "").Trim();
        if (kind == ProviderOffline)
        {
            // The offline planner never talks to a network endpoint, so keep both identity fields canonical.
            baseUrl = "offline://planner";
            model = "offline-planner-v1";
        }
        else if (kind == ProviderAnthropic)
        {
            if (baseUrl.Length == 0) baseUrl = "https://api.anthropic.com";
            if (model.Length == 0) model = "claude-3-5-haiku-latest";
        }
        else
        {
            if (baseUrl.Length == 0) baseUrl = "https://api.openai.com/v1";
            if (model.Length == 0) model = "gpt-4o-mini";
        }
        double temperature = double.IsNaN(s.Temperature) || double.IsInfinity(s.Temperature)
            ? 0.2
            : Math.Clamp(s.Temperature, 0.0, 2.0);
        int port = s.ThirdPartyApiPort is >= 1024 and <= 65535 ? s.ThirdPartyApiPort : 5188;
        return new PlcAiSettings
        {
            ProviderKind = kind,
            BaseUrl = baseUrl,
            Model = model,
            Temperature = temperature,
            ThirdPartyApiEnabled = s.ThirdPartyApiEnabled,
            ThirdPartyApiPort = port,
            ThirdPartyApiToken = (s.ThirdPartyApiToken ?? "").Trim()
        };
    }

    public PlcAiSettings Clone() => (PlcAiSettings)MemberwiseClone();
}
