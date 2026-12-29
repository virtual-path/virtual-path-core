using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using VirtualPathCore.Models.Plc;

namespace VirtualPathCore.Services.Plc;

/// <summary>Raised when a local PLC scenario violates the simulation contract.</summary>
public sealed class PlcLocalSimulationException : Exception
{
    public IReadOnlyList<string> Details { get; }

    public PlcLocalSimulationException(string message, IReadOnlyList<string> details) : base(message)
    {
        Details = details ?? Array.Empty<string>();
    }
}

/// <summary>
/// Deterministic, in-process PLC parameter and logic simulator. It combines:
/// <list type="bullet">
/// <item>vendor profiles (parameters with min/max/default, address templates, protocols);</item>
/// <item>canonical discrete logic (<c>I</c>, <c>Q</c>, <c>M</c>, <c>D</c> registers) with contacts, register
/// comparisons, parallel OR branches, coils, latches, TON/TOF timers and CTU counters;</item>
/// <item>timed stimuli (set / clear / pulse bits, write holding registers);</item>
/// <item>analog scaling (raw ↔ engineering units using the profile's <c>analogRawMax</c>), PWM calculation,
/// high-speed counter edge counting and closed-loop discrete PID process simulation.</item>
/// </list>
/// Every run is a pure function of the scenario: identical input yields identical output.
/// </summary>
public sealed class PlcLocalSimulator
{
    public const long MaxDurationMs = 600_000;
    public const int MaxScans = 200_000;
    public const int MaxTraceEvents = 100_000;
    public const int MaxRungs = 500;
    public const int MaxEvents = 5_000;
    private const double DefaultAnalogRawMax = 27648.0;

    private static readonly HashSet<string> ComparisonOps = new(StringComparer.Ordinal) { "==", "!=", "<", "<=", ">", ">=" };
    private static readonly HashSet<string> OutputKinds = new(StringComparer.Ordinal) { "COIL", "SET", "RESET", "TON", "TOF", "CTU" };
    private static readonly HashSet<string> EventKinds = new(StringComparer.Ordinal) { "SET_BIT", "CLEAR_BIT", "PULSE_BIT", "WRITE_REGISTER" };

    private readonly PlcProfileRegistry _profiles;

    public PlcLocalSimulator(PlcProfileRegistry profiles)
    {
        _profiles = profiles ?? throw new ArgumentNullException(nameof(profiles));
    }

    /// <summary>Validates a scenario against the profile registry; empty list when valid.</summary>
    public IReadOnlyList<string> Validate(PlcLocalScenario? scenario)
    {
        var errors = new List<string>();
        if (scenario == null)
        {
            errors.Add("scenario: must not be null.");
            return errors;
        }
        if (string.IsNullOrWhiteSpace(scenario.Name))
            errors.Add("name: must not be blank.");
        PlcVendorProfile profile = _profiles.GetOrDefault(scenario.VendorProfileId);
        if (!string.IsNullOrWhiteSpace(scenario.VendorProfileId) && !_profiles.TryGet(scenario.VendorProfileId, out _))
            errors.Add($"vendorProfileId: unknown profile '{scenario.VendorProfileId}'.");

        Dictionary<string, double> effective = ComputeEffectiveParameters(scenario, profile, errors, out string? scanSource);
        long duration = scenario.DurationMs ?? 0;
        if (scenario.DurationMs == null)
            errors.Add("durationMs: must not be null.");
        else if (duration < 1 || duration > MaxDurationMs)
            errors.Add($"durationMs: must be in 1..{MaxDurationMs}.");

        long scanCycle = scenario.ScanCycleMs ?? (effective.TryGetValue("scanCycleMs", out double sc) ? (long)Math.Round(sc) : 10);
        if (scenario.ScanCycleMs != null && (scanCycle < 1 || scanCycle > 60_000))
            errors.Add("scanCycleMs: must be in 1..60000.");
        else if (profile.Parameters?.Any(p => p.Key == "scanCycleMs") == true && scenario.ScanCycleMs != null)
        {
            PlcParameterSpec spec = profile.Parameters.First(p => p.Key == "scanCycleMs");
            if ((spec.Min.HasValue && scanCycle < spec.Min.Value) || (spec.Max.HasValue && scanCycle > spec.Max.Value))
                errors.Add($"scanCycleMs: must be within profile range {spec.Min}..{spec.Max}.");
        }
        if (duration >= 1 && duration <= MaxDurationMs && scanCycle >= 1)
        {
            long scans = duration / scanCycle + 1;
            if (scans > MaxScans)
                errors.Add($"durationMs / scanCycleMs: produces {scans} scans (max {MaxScans}).");
        }
        if (scanSource == null && scanCycle < 1)
            errors.Add("scanCycleMs: must be positive.");

        ValidateEvents(scenario.Events, duration, errors);
        ValidateRungs(scenario.Rungs, profile, effective, errors);
        ValidateAnalog(scenario.AnalogInputs, "analogInputs", effective, errors, isOutput: false);
        ValidateAnalog(scenario.AnalogOutputs, "analogOutputs", effective, errors, isOutput: true);
        ValidatePid(scenario.PidLoops, duration, effective, errors);
        ValidatePwm(scenario.PwmChannels, effective, errors);
        ValidateHsc(scenario.HighSpeedCounters, effective, errors);
        return errors;
    }

    public PlcLocalResult Run(PlcLocalScenario? scenario)
    {
        IReadOnlyList<string> errors = Validate(scenario);
        if (errors.Count > 0)
            throw new PlcLocalSimulationException("PLC simulation validation failed.", errors);
        return Execute(scenario!);
    }

    public bool TryRun(PlcLocalScenario? scenario, out PlcLocalResult? result, out IReadOnlyList<string> errors)
    {
        errors = Validate(scenario);
        if (errors.Count > 0)
        {
            result = null;
            return false;
        }
        result = Execute(scenario!);
        return true;
    }

    private static Dictionary<string, double> ComputeEffectiveParameters(PlcLocalScenario scenario, PlcVendorProfile profile,
        List<string> errors, out string? scanSource)
    {
        var effective = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (PlcParameterSpec p in profile.Parameters ?? new List<PlcParameterSpec>())
        {
            if (p.Default.HasValue)
                effective[p.Key] = p.Default.Value;
        }
        var specs = (profile.Parameters ?? new List<PlcParameterSpec>())
            .Where(p => !string.IsNullOrWhiteSpace(p.Key))
            .GroupBy(p => p.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        scanSource = null;
        if (scenario.Parameters != null)
        {
            foreach (KeyValuePair<string, double> pair in scenario.Parameters)
            {
                if (!specs.TryGetValue(pair.Key, out PlcParameterSpec? spec))
                {
                    errors.Add($"parameters.{pair.Key}: unknown parameter for profile '{profile.Id}'.");
                    continue;
                }
                if (double.IsNaN(pair.Value) || double.IsInfinity(pair.Value))
                {
                    errors.Add($"parameters.{pair.Key}: must be finite.");
                    continue;
                }
                if ((spec.Min.HasValue && pair.Value < spec.Min.Value) || (spec.Max.HasValue && pair.Value > spec.Max.Value))
                {
                    errors.Add($"parameters.{pair.Key}: must be within {spec.Min}..{spec.Max}.");
                    continue;
                }
                effective[pair.Key] = pair.Value;
                if (pair.Key == "scanCycleMs")
                    scanSource = "parameters";
            }
        }
        if (scenario.ScanCycleMs != null)
        {
            effective["scanCycleMs"] = scenario.ScanCycleMs.Value;
            scanSource ??= "scenario";
        }
        return effective;
    }

    private static double Parameter(Dictionary<string, double> effective, string key, double fallback)
        => effective.TryGetValue(key, out double value) ? value : fallback;

    private static bool TryParse(string? text, out PlcLogicalAddress address, out string error)
    {
        address = default;
        error = "";
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "address must not be blank.";
            return false;
        }
        string s = text.Trim().ToUpperInvariant();
        char areaChar = s[0];
        if (!int.TryParse(s.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int index))
        {
            error = $"invalid address '{text}' (expected I0, Q0, M0 or D0).";
            return false;
        }
        PlcLogicalArea area;
        int max;
        switch (areaChar)
        {
            case 'I': area = PlcLogicalArea.Input; max = 255; break;
            case 'Q': area = PlcLogicalArea.Output; max = 255; break;
            case 'M': area = PlcLogicalArea.Memory; max = 4095; break;
            case 'D': area = PlcLogicalArea.Register; max = 1023; break;
            default:
                error = $"invalid address '{text}' (expected I0, Q0, M0 or D0).";
                return false;
        }
        if (index < 0 || index > max)
        {
            error = $"address '{text}' index must be in 0..{max}.";
            return false;
        }
        address = new PlcLogicalAddress(area, index);
        return true;
    }

    private static bool ParseAddress(string? text, string path, List<string> errors, out PlcLogicalAddress address)
        => TryParse(text, out address, out string error) || AddError(errors, path + ": " + error, out address);

    private static bool AddError(List<string> errors, string message, out PlcLogicalAddress address)
    {
        errors.Add(message);
        address = default;
        return false;
    }

    private static void ValidateEvents(List<PlcLocalEvent>? events, long duration, List<string> errors)
    {
        if (events == null)
            return;
        if (events.Count > MaxEvents)
            errors.Add($"events: must contain at most {MaxEvents} events.");
        for (int i = 0; i < events.Count; i++)
        {
            string path = $"events[{i}]";
            PlcLocalEvent? ev = events[i];
            if (ev == null)
            {
                errors.Add(path + ": must not be null.");
                continue;
            }
            if (ev.AtMs == null)
                errors.Add(path + ".atMs: must not be null.");
            else if (ev.AtMs < 0 || ev.AtMs > duration)
                errors.Add(path + $".atMs: must be in 0..{duration}.");
            if (ev.Kind == null || !EventKinds.Contains(ev.Kind))
            {
                errors.Add(path + ".kind: must be one of SET_BIT, CLEAR_BIT, PULSE_BIT, WRITE_REGISTER.");
                continue;
            }
            if (!ParseAddress(ev.Address, path + ".address", errors, out PlcLogicalAddress address))
                continue;
            if (ev.Kind == "WRITE_REGISTER")
            {
                if (!address.IsBit)
                {
                    // expected: registers only
                }
                else
                {
                    errors.Add(path + ".address: WRITE_REGISTER requires a register address (D0..D1023).");
                }
                if (ev.Value == null || double.IsNaN(ev.Value.Value) || double.IsInfinity(ev.Value.Value)
                    || ev.Value.Value != Math.Floor(ev.Value.Value) || ev.Value.Value < 0 || ev.Value.Value > 65535)
                    errors.Add(path + ".value: required integer in 0..65535.");
                if (ev.DurationMs != null)
                    errors.Add(path + ".durationMs: not allowed for WRITE_REGISTER.");
            }
            else
            {
                if (!address.IsBit || address.Area == PlcLogicalArea.Output || address.Area == PlcLogicalArea.Register)
                    errors.Add(path + ".address: bit events require an input (I) or memory (M) address.");
                if (ev.Value != null)
                    errors.Add(path + ".value: not allowed for " + ev.Kind + ".");
                if (ev.Kind == "PULSE_BIT")
                {
                    if (ev.DurationMs == null)
                        errors.Add(path + ".durationMs: required for PULSE_BIT.");
                    else if (ev.DurationMs < 1 || ev.DurationMs > MaxDurationMs)
                        errors.Add(path + $".durationMs: must be in 1..{MaxDurationMs}.");
                    else if (ev.AtMs != null && ev.AtMs + ev.DurationMs > duration)
                        errors.Add(path + ": PULSE_BIT ends after durationMs.");
                }
                else if (ev.DurationMs != null)
                {
                    errors.Add(path + ".durationMs: not allowed for " + ev.Kind + ".");
                }
            }
        }
    }

    private static void ValidateRungs(List<PlcLocalRung>? rungs, PlcVendorProfile profile, Dictionary<string, double> effective, List<string> errors)
    {
        if (rungs == null)
            return;
        if (rungs.Count > MaxRungs)
            errors.Add($"rungs: must contain at most {MaxRungs} rungs.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var timers = new HashSet<string>(StringComparer.Ordinal);
        var counters = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < rungs.Count; i++)
        {
            string path = $"rungs[{i}]";
            PlcLocalRung? rung = rungs[i];
            if (rung == null)
            {
                errors.Add(path + ": must not be null.");
                continue;
            }
            if (string.IsNullOrWhiteSpace(rung.Id))
                errors.Add(path + ".id: must not be blank.");
            else if (!ids.Add(rung.Id))
                errors.Add(path + ".id: duplicate rung id '" + rung.Id + "'.");
            ValidateConditions(rung.Conditions, path + ".conditions", errors);
            if (rung.Parallel != null)
            {
                for (int b = 0; b < rung.Parallel.Count; b++)
                    ValidateConditions(rung.Parallel[b], path + $".parallel[{b}]", errors);
            }
            ValidateOutput(rung.Output, path + ".output", timers, counters, errors);
        }
        int timerLimit = (int)Math.Max(0, Parameter(effective, "timerCount", 1024));
        int counterLimit = (int)Math.Max(0, Parameter(effective, "counterCount", 512));
        if (timers.Count > timerLimit)
            errors.Add($"rungs: profile '{profile.Id}' allows {timerLimit} timers but {timers.Count} were declared.");
        if (counters.Count > counterLimit)
            errors.Add($"rungs: profile '{profile.Id}' allows {counterLimit} counters but {counters.Count} were declared.");
    }

    private static void ValidateConditions(List<PlcLocalCondition>? conditions, string path, List<string> errors)
    {
        if (conditions == null || conditions.Count == 0)
        {
            errors.Add(path + ": must contain at least one condition.");
            return;
        }
        for (int i = 0; i < conditions.Count; i++)
        {
            PlcLocalCondition? c = conditions[i];
            string cpath = $"{path}[{i}]";
            if (c == null)
            {
                errors.Add(cpath + ": must not be null.");
                continue;
            }
            if (!ParseAddress(c.Address, cpath + ".address", errors, out PlcLogicalAddress address))
                continue;
            if (address.IsBit)
            {
                if (c.Op != null)
                    errors.Add(cpath + ".op: only valid for register addresses (D0..D1023).");
                if (c.Value != null)
                    errors.Add(cpath + ".value: only valid for register addresses (D0..D1023).");
            }
            else
            {
                if (c.Op == null || !ComparisonOps.Contains(c.Op))
                    errors.Add(cpath + ".op: required for register comparisons and must be one of ==, !=, <, <=, >, >=.");
                if (c.Value == null || double.IsNaN(c.Value.Value) || double.IsInfinity(c.Value.Value))
                    errors.Add(cpath + ".value: required finite number for register comparisons.");
            }
        }
    }

    private static void ValidateOutput(PlcLocalOutput? output, string path, HashSet<string> timers, HashSet<string> counters, List<string> errors)
    {
        if (output == null)
        {
            errors.Add(path + ": must not be null.");
            return;
        }
        if (output.Kind == null || !OutputKinds.Contains(output.Kind))
        {
            errors.Add(path + ".kind: must be one of COIL, SET, RESET, TON, TOF, CTU.");
            return;
        }
        if (ParseAddress(output.Address, path + ".address", errors, out PlcLogicalAddress address))
        {
            if (!address.IsBit || address.Area == PlcLogicalArea.Input || address.Area == PlcLogicalArea.Register)
                errors.Add(path + ".address: output must be Q or M (M are writable memory bits).");
        }
        switch (output.Kind)
        {
            case "COIL":
            case "SET":
            case "RESET":
                if (output.Name != null) errors.Add(path + ".name: not allowed for " + output.Kind + ".");
                if (output.PresetMs != null) errors.Add(path + ".presetMs: not allowed for " + output.Kind + ".");
                if (output.Preset != null) errors.Add(path + ".preset: not allowed for " + output.Kind + ".");
                if (output.ResetAddress != null) errors.Add(path + ".resetAddress: not allowed for " + output.Kind + ".");
                break;
            case "TON":
            case "TOF":
                if (string.IsNullOrWhiteSpace(output.Name))
                    errors.Add(path + ".name: must not be blank.");
                else if (!timers.Add(output.Name))
                    errors.Add(path + ".name: duplicate timer name '" + output.Name + "'.");
                if (output.PresetMs == null)
                    errors.Add(path + ".presetMs: required for " + output.Kind + ".");
                else if (output.PresetMs < 0 || output.PresetMs > 3_600_000)
                    errors.Add(path + ".presetMs: must be in 0..3600000.");
                if (output.Preset != null) errors.Add(path + ".preset: not allowed for " + output.Kind + ".");
                if (output.ResetAddress != null) errors.Add(path + ".resetAddress: not allowed for " + output.Kind + ".");
                break;
            case "CTU":
                if (string.IsNullOrWhiteSpace(output.Name))
                    errors.Add(path + ".name: must not be blank.");
                else if (!counters.Add(output.Name))
                    errors.Add(path + ".name: duplicate counter name '" + output.Name + "'.");
                if (output.Preset == null)
                    errors.Add(path + ".preset: required for CTU.");
                else if (output.Preset < 1 || output.Preset > 1_000_000)
                    errors.Add(path + ".preset: must be in 1..1000000.");
                if (output.PresetMs != null) errors.Add(path + ".presetMs: not allowed for CTU.");
                if (output.ResetAddress != null && ParseAddress(output.ResetAddress, path + ".resetAddress", errors, out PlcLogicalAddress reset) && !reset.IsBit)
                    errors.Add(path + ".resetAddress: must be a bit address (I, Q or M).");
                break;
        }
    }

    private static bool ValidateAnalog(List<PlcAnalogChannel>? channels, string path, Dictionary<string, double> effective, List<string> errors, bool isOutput)
    {
        if (channels == null || channels.Count == 0)
            return true;
        int limit = (int)Math.Max(0, Parameter(effective, isOutput ? "analogOutputs" : "analogInputs", 0));
        if (channels.Count > limit)
            errors.Add($"{path}: {channels.Count} channels declared but profile allows {limit}.");
        bool ok = true;
        double rawMax = Math.Max(1, Parameter(effective, "analogRawMax", DefaultAnalogRawMax));
        for (int i = 0; i < channels.Count; i++)
        {
            PlcAnalogChannel? ch = channels[i];
            string cpath = $"{path}[{i}]";
            if (ch == null)
            {
                errors.Add(cpath + ": must not be null.");
                ok = false;
                continue;
            }
            double min = ch.Min ?? 0;
            double max = ch.Max ?? 100;
            if (double.IsNaN(min) || double.IsNaN(max) || double.IsInfinity(min) || double.IsInfinity(max) || min >= max)
            {
                errors.Add(cpath + ": min must be less than max.");
                ok = false;
            }
            if (ch.Raw != null && (double.IsNaN(ch.Raw.Value) || ch.Raw < 0 || ch.Raw > rawMax))
            {
                errors.Add(cpath + $".raw: must be in 0..{rawMax:0.###} (profile analogRawMax).");
                ok = false;
            }
            if (!isOutput && ch.Raw == null)
            {
                errors.Add(cpath + ".raw: required for analog inputs.");
                ok = false;
            }
            if (isOutput && ch.Value == null)
            {
                errors.Add(cpath + ".value: required for analog outputs.");
                ok = false;
            }
            if (isOutput && ch.Value != null && (ch.Value < min || ch.Value > max))
            {
                errors.Add(cpath + ".value: must be within min..max.");
                ok = false;
            }
        }
        return ok;
    }

    private static void ValidatePid(List<PlcPidLoop>? loops, long duration, Dictionary<string, double> effective, List<string> errors)
    {
        if (loops == null || loops.Count == 0)
            return;
        int limit = (int)Math.Max(0, Parameter(effective, "pidLoops", 0));
        if (loops.Count > limit)
            errors.Add($"pidLoops: {loops.Count} loops declared but profile allows {limit}.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < loops.Count; i++)
        {
            PlcPidLoop? loop = loops[i];
            string path = $"pidLoops[{i}]";
            if (loop == null)
            {
                errors.Add(path + ": must not be null.");
                continue;
            }
            if (string.IsNullOrWhiteSpace(loop.Name))
                errors.Add(path + ".name: must not be blank.");
            else if (!names.Add(loop.Name))
                errors.Add(path + ".name: duplicate PID name '" + loop.Name + "'.");
            foreach ((string key, double? value, bool required) in new[]
                     {
                         ("kp", loop.Kp, true), ("ki", loop.Ki, true), ("kd", loop.Kd, true),
                         ("setpoint", loop.Setpoint, true), ("processGain", loop.ProcessGain, false),
                         ("timeConstantMs", loop.TimeConstantMs, false), ("deadTimeMs", loop.DeadTimeMs, false),
                         ("outputMin", loop.OutputMin, false), ("outputMax", loop.OutputMax, false)
                     })
            {
                if (required && value == null)
                    errors.Add($"{path}.{key}: must not be null.");
                else if (value != null && (double.IsNaN(value.Value) || double.IsInfinity(value.Value)))
                    errors.Add($"{path}.{key}: must be finite.");
            }
            if (loop.TimeConstantMs is <= 0)
                errors.Add(path + ".timeConstantMs: must be > 0.");
            if (loop.DeadTimeMs is < 0)
                errors.Add(path + ".deadTimeMs: must be >= 0.");
            double outMin = loop.OutputMin ?? 0;
            double outMax = loop.OutputMax ?? 100;
            if (!(outMin < outMax))
                errors.Add(path + ": outputMin must be less than outputMax.");
            long sampleMs = loop.SampleMs ?? 100;
            if (sampleMs < 1 || sampleMs > 60_000)
                errors.Add(path + ".sampleMs: must be in 1..60000.");
            else if (duration >= 1 && duration / sampleMs > 10_000)
                errors.Add(path + ".sampleMs: produces more than 10000 samples for durationMs.");
        }
    }

    private static void ValidatePwm(List<PlcPwmChannel>? channels, Dictionary<string, double> effective, List<string> errors)
    {
        if (channels == null || channels.Count == 0)
            return;
        int limit = (int)Math.Max(0, Parameter(effective, "pwmChannels", 0));
        if (channels.Count > limit)
            errors.Add($"pwmChannels: {channels.Count} channels declared but profile allows {limit}.");
        double maxHz = Math.Max(1, Parameter(effective, "pwmMaxFrequencyHz", 100_000));
        for (int i = 0; i < channels.Count; i++)
        {
            PlcPwmChannel? ch = channels[i];
            string path = $"pwmChannels[{i}]";
            if (ch == null)
            {
                errors.Add(path + ": must not be null.");
                continue;
            }
            if (string.IsNullOrWhiteSpace(ch.Name))
                errors.Add(path + ".name: must not be blank.");
            if (ParseAddress(ch.Output, path + ".output", errors, out PlcLogicalAddress address)
                && (!address.IsBit || address.Area == PlcLogicalArea.Input || address.Area == PlcLogicalArea.Register))
                errors.Add(path + ".output: must be Q or M.");
            if (ch.FrequencyHz == null || double.IsNaN(ch.FrequencyHz.Value) || ch.FrequencyHz <= 0)
                errors.Add(path + ".frequencyHz: must be > 0.");
            else if (ch.FrequencyHz > maxHz)
                errors.Add(path + $".frequencyHz: must be <= pwmMaxFrequencyHz ({maxHz:0.###}).");
            if (ch.DutyPercent == null || double.IsNaN(ch.DutyPercent.Value) || ch.DutyPercent < 0 || ch.DutyPercent > 100)
                errors.Add(path + ".dutyPercent: must be in 0..100.");
        }
    }

    private static void ValidateHsc(List<PlcHscChannel>? channels, Dictionary<string, double> effective, List<string> errors)
    {
        if (channels == null || channels.Count == 0)
            return;
        int limit = (int)Math.Max(0, Parameter(effective, "highSpeedCounters", 0));
        if (channels.Count > limit)
            errors.Add($"highSpeedCounters: {channels.Count} channels declared but profile allows {limit}.");
        for (int i = 0; i < channels.Count; i++)
        {
            PlcHscChannel? ch = channels[i];
            string path = $"highSpeedCounters[{i}]";
            if (ch == null)
            {
                errors.Add(path + ": must not be null.");
                continue;
            }
            if (string.IsNullOrWhiteSpace(ch.Name))
                errors.Add(path + ".name: must not be blank.");
            if (ParseAddress(ch.Input, path + ".input", errors, out PlcLogicalAddress address)
                && (!address.IsBit || address.Area == PlcLogicalArea.Output || address.Area == PlcLogicalArea.Register))
                errors.Add(path + ".input: must be I or M.");
            if (ch.Preset != null && (ch.Preset < 1 || ch.Preset > 1_000_000))
                errors.Add(path + ".preset: must be in 1..1000000.");
        }
    }

    // ---- Execution -------------------------------------------------------------------------------------------------

    private sealed class ScheduledEvent
    {
        public long TimeMs;
        public long Order;
        public string Action = "";
        public PlcLogicalAddress Address;
        public bool BitValue;
        public int RegisterValue;
    }

    private sealed class TimerRuntime
    {
        public string Name = "";
        public string Kind = "";
        public PlcLogicalAddress Output;
        public long PresetMs;
        public long ElapsedMs;
        public bool Done;
        public bool PrevInput;
    }

    private sealed class CounterRuntime
    {
        public string Name = "";
        public PlcLogicalAddress Output;
        public int Preset;
        public PlcLogicalAddress? ResetAddress;
        public int Count;
        public bool Done;
        public bool LastInput;
    }

    private sealed class TraceBuffer
    {
        private readonly List<PlcLocalTraceEvent> _events = new();
        private readonly Func<PlcLogicalAddress, string> _vendor;
        public IReadOnlyList<PlcLocalTraceEvent> Events => _events;

        public TraceBuffer(Func<PlcLogicalAddress, string> vendor)
        {
            _vendor = vendor;
        }

        public void Add(long tMs, string kind, PlcLogicalAddress address, object? value)
        {
            if (_events.Count >= MaxTraceEvents)
                throw new PlcLocalSimulationException("PLC simulation exceeded the trace limit.",
                    new[] { $"trace: more than {MaxTraceEvents} change events were produced." });
            _events.Add(new PlcLocalTraceEvent(tMs, kind, address.Canonical, _vendor(address), value));
        }
    }

    private PlcLocalResult Execute(PlcLocalScenario scenario)
    {
        PlcVendorProfile profile = _profiles.GetOrDefault(scenario.VendorProfileId);
        var errors = new List<string>();
        Dictionary<string, double> effective = ComputeEffectiveParameters(scenario, profile, errors, out _);
        long duration = scenario.DurationMs!.Value;
        long scanCycle = scenario.ScanCycleMs ?? (long)Math.Round(Parameter(effective, "scanCycleMs", 10));
        scanCycle = Math.Max(1, scanCycle);
        int scanCount = (int)(duration / scanCycle + 1);

        bool[] inputs = new bool[256];
        bool[] outputs = new bool[256];
        bool[] memory = new bool[4096];
        int[] registers = new int[1024];

        bool ReadBit(PlcLogicalAddress a) => a.Area switch
        {
            PlcLogicalArea.Input => inputs[a.Index],
            PlcLogicalArea.Output => outputs[a.Index],
            PlcLogicalArea.Memory => memory[a.Index],
            _ => false
        };

        bool WriteBit(PlcLogicalAddress a, bool value)
        {
            bool old = ReadBit(a);
            if (old == value)
                return false;
            switch (a.Area)
            {
                case PlcLogicalArea.Input: inputs[a.Index] = value; break;
                case PlcLogicalArea.Output: outputs[a.Index] = value; break;
                case PlcLogicalArea.Memory: memory[a.Index] = value; break;
            }
            return true;
        }

        // Collect referenced addresses for the result maps and vendor formatting.
        var bitRefs = new SortedSet<string>(StringComparer.Ordinal);
        var registerRefs = new SortedSet<string>(StringComparer.Ordinal);
        void AddRef(PlcLogicalAddress a)
        {
            if (a.IsBit) bitRefs.Add(a.Canonical);
            else registerRefs.Add(a.Canonical);
        }
        foreach (PlcLocalEvent ev in scenario.Events ?? new List<PlcLocalEvent>())
        {
            if (TryParse(ev.Address, out PlcLogicalAddress a, out _)) AddRef(a);
        }
        foreach (PlcLocalRung rung in scenario.Rungs ?? new List<PlcLocalRung>())
        {
            foreach (PlcLocalCondition c in rung.Conditions ?? new List<PlcLocalCondition>())
                if (TryParse(c.Address, out PlcLogicalAddress a, out _)) AddRef(a);
            foreach (List<PlcLocalCondition> branch in rung.Parallel ?? new List<List<PlcLocalCondition>>())
                foreach (PlcLocalCondition c in branch)
                    if (TryParse(c.Address, out PlcLogicalAddress a, out _)) AddRef(a);
            if (TryParse(rung.Output?.Address, out PlcLogicalAddress oa, out _)) AddRef(oa);
            if (TryParse(rung.Output?.ResetAddress, out PlcLogicalAddress ra, out _)) AddRef(ra);
        }
        foreach (PlcPwmChannel pwm in scenario.PwmChannels ?? new List<PlcPwmChannel>())
            if (TryParse(pwm.Output, out PlcLogicalAddress a, out _)) AddRef(a);
        foreach (PlcHscChannel hsc in scenario.HighSpeedCounters ?? new List<PlcHscChannel>())
            if (TryParse(hsc.Input, out PlcLogicalAddress a, out _)) AddRef(a);

        var addressMap = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (string token in bitRefs.Concat(registerRefs))
        {
            if (TryParse(token, out PlcLogicalAddress a, out _))
                addressMap[token] = a.Format(profile);
        }
        var trace = new TraceBuffer(a => a.Format(profile));

        // Expand events and pulses.
        var scheduled = new List<ScheduledEvent>();
        List<PlcLocalEvent> rawEvents = scenario.Events ?? new List<PlcLocalEvent>();
        for (int i = 0; i < rawEvents.Count; i++)
        {
            PlcLocalEvent ev = rawEvents[i];
            TryParse(ev.Address, out PlcLogicalAddress a, out _);
            long at = ev.AtMs!.Value;
            long order = i * 2L;
            if (ev.Kind == "WRITE_REGISTER")
            {
                scheduled.Add(new ScheduledEvent { TimeMs = at, Order = order, Action = "WRITE_REGISTER", Address = a, RegisterValue = (int)ev.Value!.Value });
            }
            else if (ev.Kind == "PULSE_BIT")
            {
                scheduled.Add(new ScheduledEvent { TimeMs = at, Order = order, Action = "SET_BIT", Address = a, BitValue = true });
                scheduled.Add(new ScheduledEvent { TimeMs = at + ev.DurationMs!.Value, Order = order + 1, Action = "CLEAR_BIT", Address = a, BitValue = false });
            }
            else
            {
                scheduled.Add(new ScheduledEvent { TimeMs = at, Order = order, Action = ev.Kind!, Address = a, BitValue = ev.Kind == "SET_BIT" });
            }
        }
        scheduled.Sort((x, y) => x.TimeMs != y.TimeMs ? x.TimeMs.CompareTo(y.TimeMs) : x.Order.CompareTo(y.Order));

        // Compile rungs.
        var timers = new Dictionary<string, TimerRuntime>(StringComparer.Ordinal);
        var counters = new Dictionary<string, CounterRuntime>(StringComparer.Ordinal);
        var compiled = new List<(PlcLocalRung Rung, List<(PlcLogicalAddress Addr, bool Nc, string? Op, double Value)> Series,
            List<List<(PlcLogicalAddress Addr, bool Nc, string? Op, double Value)>> Parallel, PlcLogicalAddress OutputAddress)>();
        List<(PlcLogicalAddress Addr, bool Nc, string? Op, double Value)> Compile(List<PlcLocalCondition> conditions)
        {
            var list = new List<(PlcLogicalAddress, bool, string?, double)>();
            foreach (PlcLocalCondition c in conditions)
            {
                TryParse(c.Address, out PlcLogicalAddress a, out _);
                list.Add((a, c.NormallyClosed == true, c.Op, c.Value ?? 0));
            }
            return list;
        }
        foreach (PlcLocalRung rung in scenario.Rungs ?? new List<PlcLocalRung>())
        {
            TryParse(rung.Output!.Address, out PlcLogicalAddress oa, out _);
            PlcOutput__Ensure(rung.Output, oa, timers, counters);
            var parallel = (rung.Parallel ?? new List<List<PlcLocalCondition>>()).Select(Compile).ToList();
            compiled.Add((rung, Compile(rung.Conditions ?? new List<PlcLocalCondition>()), parallel, oa));
        }

        // High-speed counter edge tracking.
        var hscStates = new Dictionary<string, (PlcHscChannel Spec, PlcLogicalAddress Input, int Count, bool Last)>(StringComparer.Ordinal);
        foreach (PlcHscChannel hsc in scenario.HighSpeedCounters ?? new List<PlcHscChannel>())
        {
            TryParse(hsc.Input, out PlcLogicalAddress ia, out _);
            hscStates[hsc.Name!] = (hsc, ia, 0, false);
        }

        int eventPointer = 0;
        for (int n = 0; n < scanCount; n++)
        {
            long t = n * scanCycle;
            long dt = n == 0 ? 0 : scanCycle;
            while (eventPointer < scheduled.Count && scheduled[eventPointer].TimeMs <= t)
            {
                ScheduledEvent se = scheduled[eventPointer++];
                if (se.Action == "WRITE_REGISTER")
                {
                    if (registers[se.Address.Index] != se.RegisterValue)
                    {
                        registers[se.Address.Index] = se.RegisterValue;
                        trace.Add(t, "REGISTER", se.Address, se.RegisterValue);
                    }
                }
                else if (WriteBit(se.Address, se.BitValue))
                {
                    trace.Add(t, se.Address.Area == PlcLogicalArea.Input ? "INPUT" : "MEMORY", se.Address, se.BitValue);
                }
            }

            // High-speed counters sample the input image after stimuli and before rungs.
            foreach (string name in hscStates.Keys.ToList())
            {
                var state = hscStates[name];
                bool level = ReadBit(state.Input);
                int count = state.Count;
                if (level && !state.Last)
                {
                    if (count < int.MaxValue) count++;
                    trace.Add(t, "HSC", state.Input, count);
                }
                hscStates[name] = (state.Spec, state.Input, count, level);
            }

            foreach (var r in compiled)
            {
                bool result = EvalRung(r.Series, r.Parallel);
                PlcLocalOutput output = r.Rung.Output!;
                switch (output.Kind)
                {
                    case "COIL":
                        WriteOutput(t, r.OutputAddress, result);
                        break;
                    case "SET":
                        if (result) WriteOutput(t, r.OutputAddress, true);
                        break;
                    case "RESET":
                        if (result) WriteOutput(t, r.OutputAddress, false);
                        break;
                    case "TON":
                    case "TOF":
                        EvalTimer(timers[output.Name!], result, dt, t);
                        break;
                    case "CTU":
                        EvalCounter(counters[output.Name!], result, t);
                        break;
                }
            }
        }

        bool EvalCondition((PlcLogicalAddress Addr, bool Nc, string? Op, double Value) c)
        {
            bool result;
            if (c.Addr.IsBit)
            {
                result = ReadBit(c.Addr);
            }
            else
            {
                double actual = registers[c.Addr.Index];
                result = c.Op switch
                {
                    "==" => actual == c.Value,
                    "!=" => actual != c.Value,
                    "<" => actual < c.Value,
                    "<=" => actual <= c.Value,
                    ">" => actual > c.Value,
                    ">=" => actual >= c.Value,
                    _ => false
                };
            }
            return c.Nc != result;
        }

        bool EvalRung(List<(PlcLogicalAddress Addr, bool Nc, string? Op, double Value)> series,
            List<List<(PlcLogicalAddress Addr, bool Nc, string? Op, double Value)>> parallel)
        {
            foreach (var c in series)
            {
                if (!EvalCondition(c)) return false;
            }
            if (parallel.Count == 0) return true;
            foreach (var branch in parallel)
            {
                bool ok = true;
                foreach (var c in branch)
                {
                    if (!EvalCondition(c)) { ok = false; break; }
                }
                if (ok) return true;
            }
            return false;
        }

        void WriteOutput(long t, PlcLogicalAddress address, bool value)
        {
            if (WriteBit(address, value))
                trace.Add(t, "OUTPUT", address, value);
        }

        void EvalTimer(TimerRuntime timer, bool input, long dt, long t)
        {
            if (timer.Kind == "TON")
            {
                if (input)
                {
                    if (timer.PrevInput)
                        timer.ElapsedMs = Math.Min(timer.PresetMs, timer.ElapsedMs + dt);
                    timer.Done = timer.ElapsedMs >= timer.PresetMs;
                }
                else
                {
                    timer.ElapsedMs = 0;
                    timer.Done = false;
                }
                timer.PrevInput = input;
            }
            else
            {
                if (input)
                {
                    timer.ElapsedMs = 0;
                    timer.Done = true;
                }
                else if (timer.PrevInput)
                {
                    timer.ElapsedMs = 0;
                    if (timer.PresetMs == 0) timer.Done = false;
                }
                else if (timer.Done)
                {
                    timer.ElapsedMs = Math.Min(timer.PresetMs, timer.ElapsedMs + dt);
                    if (timer.ElapsedMs >= timer.PresetMs) timer.Done = false;
                }
                timer.PrevInput = input;
            }
            WriteOutput(t, timer.Output, timer.Done);
        }

        void EvalCounter(CounterRuntime counter, bool input, long t)
        {
            bool reset = counter.ResetAddress.HasValue && ReadBit(counter.ResetAddress.Value);
            bool rising = input && !counter.LastInput;
            counter.LastInput = input;
            if (reset)
            {
                counter.Count = 0;
                counter.Done = false;
            }
            else
            {
                if (rising && counter.Count < int.MaxValue) counter.Count++;
                counter.Done = counter.Count >= counter.Preset;
            }
            WriteOutput(t, counter.Output, counter.Done);
        }

        // Analog scaling.
        double rawMax = Math.Max(1, Parameter(effective, "analogRawMax", DefaultAnalogRawMax));
        var analogInputResults = new List<PlcAnalogResult>();
        List<PlcAnalogChannel> analogIns = scenario.AnalogInputs ?? new List<PlcAnalogChannel>();
        for (int i = 0; i < analogIns.Count; i++)
        {
            PlcAnalogChannel ch = analogIns[i];
            double min = ch.Min ?? 0, max = ch.Max ?? 100;
            double raw = ch.Raw ?? 0;
            double percent = raw / rawMax * 100.0;
            double value = min + (max - min) * raw / rawMax;
            analogInputResults.Add(new PlcAnalogResult(ch.Channel ?? $"AI{i}", raw, value, min, max, ch.Unit ?? "%", percent));
        }
        var analogOutputResults = new List<PlcAnalogResult>();
        List<PlcAnalogChannel> analogOuts = scenario.AnalogOutputs ?? new List<PlcAnalogChannel>();
        for (int i = 0; i < analogOuts.Count; i++)
        {
            PlcAnalogChannel ch = analogOuts[i];
            double min = ch.Min ?? 0, max = ch.Max ?? 100;
            double value = ch.Value ?? min;
            double percent = max > min ? (value - min) / (max - min) * 100.0 : 0;
            double raw = Math.Round(percent / 100.0 * rawMax);
            analogOutputResults.Add(new PlcAnalogResult(ch.Channel ?? $"AO{i}", raw, value, min, max, ch.Unit ?? "%", percent));
        }

        // PID loops (discrete PID with first-order process + optional dead time).
        var pidResults = new List<PlcPidResult>();
        foreach (PlcPidLoop loop in scenario.PidLoops ?? new List<PlcPidLoop>())
        {
            double kp = loop.Kp!.Value, ki = loop.Ki!.Value, kd = loop.Kd!.Value;
            double sp = loop.Setpoint!.Value;
            double pv = loop.InitialPv ?? 0;
            double gain = loop.ProcessGain ?? 1;
            double tauMs = loop.TimeConstantMs ?? 500;
            long deadMs = (long)Math.Round(loop.DeadTimeMs ?? 0);
            double outMin = loop.OutputMin ?? 0, outMax = loop.OutputMax ?? 100;
            long sampleMs = loop.SampleMs ?? 100;
            int steps = (int)Math.Max(1, duration / sampleMs);
            double dtSec = sampleMs / 1000.0;
            int deadSteps = (int)Math.Min(steps, Math.Round(deadMs / (double)sampleMs));
            var delay = new Queue<double>();
            double integral = 0, prevError = sp - pv, maxPv = pv, minPv = pv;
            for (int k = 0; k < steps; k++)
            {
                double error = sp - pv;
                integral += error * dtSec;
                double derivative = (error - prevError) / dtSec;
                double raw = kp * error + ki * integral + kd * derivative;
                double output = Math.Clamp(raw, outMin, outMax);
                if (output != raw)
                    integral -= error * dtSec; // conditional integration anti-windup
                double processInput = output;
                if (deadSteps > 0)
                {
                    delay.Enqueue(output);
                    processInput = delay.Count > deadSteps ? delay.Dequeue() : 0;
                }
                pv += dtSec / (tauMs / 1000.0) * (gain * processInput - pv);
                maxPv = Math.Max(maxPv, pv);
                minPv = Math.Min(minPv, pv);
                prevError = error;
            }
            double overshoot = Math.Abs(sp) > 1e-9 ? Math.Max(0, (maxPv - sp) / Math.Abs(sp) * 100.0) : 0;
            double errorEnd = sp - pv;
            double integralEnd = integral;
            double outputEnd = Math.Clamp(kp * errorEnd + ki * integralEnd + kd * (errorEnd - prevError) / dtSec, outMin, outMax);
            pidResults.Add(new PlcPidResult(loop.Name!, pv, outputEnd, maxPv, minPv, overshoot, errorEnd, steps));
        }

        // PWM channels.
        var pwmResults = new List<PlcPwmResult>();
        foreach (PlcPwmChannel ch in scenario.PwmChannels ?? new List<PlcPwmChannel>())
        {
            TryParse(ch.Output, out PlcLogicalAddress oa, out _);
            double freq = ch.FrequencyHz!.Value;
            double duty = ch.DutyPercent!.Value;
            double periodUs = 1_000_000.0 / freq;
            double onUs = periodUs * duty / 100.0;
            pwmResults.Add(new PlcPwmResult(ch.Name!, oa.Canonical, oa.Format(profile), freq, duty, periodUs, onUs, periodUs - onUs));
        }

        // HSC results.
        var hscResults = new List<PlcHscResult>();
        foreach (PlcHscChannel hsc in scenario.HighSpeedCounters ?? new List<PlcHscChannel>())
        {
            var state = hscStates[hsc.Name!];
            int preset = hsc.Preset ?? 1;
            hscResults.Add(new PlcHscResult(hsc.Name!, state.Input.Canonical, state.Input.Format(profile), preset, state.Count, state.Count >= preset));
        }

        var inputMap = new SortedDictionary<string, bool>(StringComparer.Ordinal);
        var outputMap = new SortedDictionary<string, bool>(StringComparer.Ordinal);
        var memoryMap = new SortedDictionary<string, bool>(StringComparer.Ordinal);
        foreach (string token in bitRefs)
        {
            TryParse(token, out PlcLogicalAddress a, out _);
            switch (a.Area)
            {
                case PlcLogicalArea.Input: inputMap[token] = inputs[a.Index]; break;
                case PlcLogicalArea.Output: outputMap[token] = outputs[a.Index]; break;
                case PlcLogicalArea.Memory: memoryMap[token] = memory[a.Index]; break;
            }
        }
        var registerMap = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (string token in registerRefs)
        {
            TryParse(token, out PlcLogicalAddress a, out _);
            registerMap[token] = registers[a.Index];
        }

        var timerStates = timers.Values.OrderBy(t => t.Name, StringComparer.Ordinal)
            .Select(t => new PlcLocalTimerState(t.Name, t.Kind, t.Output.Canonical, t.PresetMs, t.ElapsedMs, t.Done)).ToList();
        var counterStates = counters.Values.OrderBy(c => c.Name, StringComparer.Ordinal)
            .Select(c => new PlcLocalCounterState(c.Name, c.Output.Canonical, c.Preset, c.ResetAddress?.Canonical, c.Count, c.Done)).ToList();

        var effectiveOut = new Dictionary<string, double>(effective, StringComparer.Ordinal);
        if (!effectiveOut.ContainsKey("scanCycleMs"))
            effectiveOut["scanCycleMs"] = scanCycle;

        return new PlcLocalResult(
            "1.0",
            scenario.Name!.Trim(),
            profile.Id,
            profile.Vendor,
            profile.Family,
            scanCycle,
            duration,
            scanCount,
            new Dictionary<string, double>(effectiveOut, StringComparer.Ordinal),
            new Dictionary<string, bool>(inputMap, StringComparer.Ordinal),
            new Dictionary<string, bool>(outputMap, StringComparer.Ordinal),
            new Dictionary<string, bool>(memoryMap, StringComparer.Ordinal),
            new Dictionary<string, int>(registerMap, StringComparer.Ordinal),
            new Dictionary<string, string>(addressMap, StringComparer.Ordinal),
            timerStates,
            counterStates,
            analogInputResults,
            analogOutputResults,
            pidResults,
            pwmResults,
            hscResults,
            trace.Events.ToList());
    }

    private static void PlcOutput__Ensure(PlcLocalOutput output, PlcLogicalAddress outputAddress,
        Dictionary<string, TimerRuntime> timers, Dictionary<string, CounterRuntime> counters)
    {
        switch (output.Kind)
        {
            case "TON":
            case "TOF":
                if (!timers.ContainsKey(output.Name!))
                {
                    timers[output.Name!] = new TimerRuntime
                    {
                        Name = output.Name!,
                        Kind = output.Kind!,
                        Output = outputAddress,
                        PresetMs = output.PresetMs ?? 0,
                        ElapsedMs = 0,
                        Done = false,
                        PrevInput = false
                    };
                }
                break;
            case "CTU":
                if (!counters.ContainsKey(output.Name!))
                {
                    PlcLogicalAddress? reset = null;
                    if (TryParse(output.ResetAddress, out PlcLogicalAddress resetAddress, out _))
                        reset = resetAddress;
                    counters[output.Name!] = new CounterRuntime
                    {
                        Name = output.Name!,
                        Output = outputAddress,
                        Preset = output.Preset ?? 1,
                        ResetAddress = reset,
                        Count = 0,
                        Done = false,
                        LastInput = false
                    };
                }
                break;
        }
    }
}