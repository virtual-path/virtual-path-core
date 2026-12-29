using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using VirtualPathCore.Models.Plc;

namespace VirtualPathCore.Services.Plc;

/// <summary>
/// Deterministic offline planner used by the "Offline demo" provider when no external LLM endpoint is configured.
/// It parses the prompt for a vendor/family, timing parameters and an application domain, then synthesizes a
/// complete PLC scenario, parameter overrides and procedural 3D model from scratch. It is not a catalogue of
/// pre-authored scenes: rungs, events, timers and model nodes are composed from the parsed request and the chosen
/// vendor profile.
/// </summary>
public static class PlcOfflinePlanner
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly Regex ScanRegex = new(
        @"(?:scan(?:\s*cycle)?|扫描周期|扫描)\D{0,12}(\d{1,5})\s*ms", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex DurationRegex = new(
        @"(?:duration|时长|仿真时间|运行时间|for)\D{0,10}(\d+(?:\.\d+)?)\s*(ms|sec|seconds|s|毫秒|秒)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SetpointRegex = new(
        @"(?:setpoint|设定值|目标值|目标)\D{0,8}(\d+(?:\.\d+)?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string BuildResponseJson(string? prompt)
    {
        PlcAgentPayload payload = BuildPayload(prompt);
        return JsonSerializer.Serialize(payload, JsonOptions);
    }

    public static PlcAgentPayload BuildPayload(string? prompt)
    {
        string text = (prompt ?? "").Trim();
        if (text.Length == 0)
            text = "Create a PLC sorting cell with a conveyor, pusher cylinder and vision station.";
        string lower = text.ToLowerInvariant();
        bool chinese = text.Any(c => c >= 0x4E00 && c <= 0x9FFF);
        PlcVendorProfile profile = SelectProfile(lower, PlcVendorCatalog.CreateBuiltins());
        double scanDefault = DefaultParam(profile, "scanCycleMs", 10);
        double scanMin = ParamSpec(profile, "scanCycleMs")?.Min ?? 1;
        double scanMax = ParamSpec(profile, "scanCycleMs")?.Max ?? 200;
        double scanMs = scanDefault;
        Match scanMatch = ScanRegex.Match(text);
        if (scanMatch.Success && double.TryParse(scanMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out double requestedScan))
            scanMs = Math.Clamp(requestedScan, scanMin, scanMax);
        long durationMs = 4000;
        Match durationMatch = DurationRegex.Match(text);
        if (durationMatch.Success && double.TryParse(durationMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double amount))
        {
            string unit = durationMatch.Groups[2].Value.ToLowerInvariant();
            double ms = unit is "s" or "sec" or "seconds" or "秒" ? amount * 1000.0 : amount;
            durationMs = (long)Math.Round(Math.Clamp(ms, 500.0, 600_000.0));
        }

        string domain = DetectDomain(lower);
        var parameters = new Dictionary<string, double>(StringComparer.Ordinal) { ["scanCycleMs"] = scanMs };
        PlcLocalScenario scenario = domain switch
        {
            "traffic" => BuildTraffic(text, profile, parameters, scanMs, durationMs, chinese),
            "process" => BuildProcess(text, profile, parameters, scanMs, durationMs, chinese),
            _ => BuildConveyor(text, profile, parameters, scanMs, durationMs, chinese)
        };
        PlcModelSpec model = domain switch
        {
            "traffic" => BuildTrafficModel(profile, durationMs, chinese),
            "process" => BuildProcessModel(profile, durationMs, chinese),
            _ => BuildConveyorModel(profile, durationMs, chinese)
        };
        string reply = chinese
            ? $"已为 {profile.Vendor} {profile.Family} 生成 {scenario.Name}：扫描周期 {scanMs:0.#} ms、时长 {durationMs} ms、{scenario.Rungs!.Count} 条梯形图、{scenario.Events!.Count} 个激励事件，并生成 {model.Nodes!.Count} 个三维模型节点（可直接在场景中播放仿真）。"
            : $"Generated {scenario.Name} for {profile.Vendor} {profile.Family}: scan {scanMs:0.#} ms, {durationMs} ms duration, {scenario.Rungs!.Count} ladder rungs, {scenario.Events!.Count} stimuli and {model.Nodes!.Count} procedural 3D model nodes ready to simulate and animate.";
        return new PlcAgentPayload { Reply = reply, Scenario = scenario, Model = model };
    }

    private static string DetectDomain(string lower)
    {
        if (ContainsAny(lower, "traffic light", "traffic", "红绿灯", "交通灯", "信号灯", "pedestrian"))
            return "traffic";
        if (ContainsAny(lower, "pid", "tank", "pump", "valve", "level", "boiler", "temperature control", "水箱", "液位", "水泵", "阀门", "恒压", "温度控制", "加热", "process control", "反应釜"))
            return "process";
        return "conveyor";
    }

    private static bool ContainsAny(string text, params string[] keywords)
        => keywords.Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase));

    private static PlcVendorProfile SelectProfile(string lower, IReadOnlyList<PlcVendorProfile> profiles)
    {
        (string Id, string[] Keys)[] rules =
        {
            ("allen-bradley-controllogix", new[] { "controllogix", "5580" }),
            ("allen-bradley-compactlogix", new[] { "compactlogix", "allen-bradley", "allen bradley", "rockwell", "罗克韦尔" }),
            ("siemens-s7-1500", new[] { "s7-1500", "s7 1500", "1500", "1516", "s7-1500" }),
            ("siemens-s7-1200", new[] { "s7-1200", "s7 1200", "1200", "1214", "siemens", "西门子", "s7" }),
            ("mitsubishi-q03udv", new[] { "q03", "iq-r", "iqr" }),
            ("mitsubishi-fx5u", new[] { "fx5", "fx5u", "mitsubishi", "三菱", "melsec", "fx" }),
            ("omron-cj2m", new[] { "cj2m", "cj2" }),
            ("omron-nx102", new[] { "nx102", "nx1", "omron", "欧姆龙" }),
            ("schneider-modicon-m580", new[] { "m580", "modicon", "schneider", "施耐德" }),
            ("delta-dvp-es3", new[] { "dvp", "delta", "台达" }),
            ("panasonic-fp0r", new[] { "fp0r", "fp0", "panasonic", "松下" }),
            ("beckhoff-cx5140", new[] { "cx5140", "beckhoff", "twincat", "倍福" }),
            ("keyence-kv8000", new[] { "kv-8000", "kv8000", "keyence", "基恩士" }),
            ("ls-xgk", new[] { "xgk", "ls electric", "ls산전" }),
            ("inovance-am400", new[] { "am400", "inovance", "汇川" }),
            ("xinje-xd5e", new[] { "xd5e", "xinje", "信捷" }),
            ("fatek-fbs", new[] { "fbs-", "fatek", "永宏" }),
            ("fuji-micrex-sx", new[] { "micrex", "fuji electric", "富士" })
        };
        foreach ((string id, string[] keys) in rules)
        {
            if (keys.Any(k => lower.Contains(k, StringComparison.OrdinalIgnoreCase)))
            {
                PlcVendorProfile? found = profiles.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
                if (found != null) return found;
            }
        }
        return profiles.First(p => p.Id == PlcVendorCatalog.FallbackProfileId);
    }

    // ---- Conveyor / sorting cell ---------------------------------------------------------------------------------

    private static PlcLocalScenario BuildConveyor(string prompt, PlcVendorProfile profile, Dictionary<string, double> parameters,
        double scanMs, long durationMs, bool chinese)
    {
        double rawMax = DefaultParam(profile, "analogRawMax", 27648);
        double pwmMax = DefaultParam(profile, "pwmMaxFrequencyHz", 100_000);
        long startAt = Math.Max(1, (long)(durationMs * 0.02));
        long startHold = Math.Max(10, (long)(durationMs * 0.07));
        long pulseHold = Math.Max(10, Math.Min(120, (long)(durationMs * 0.03)));
        long[] partPulses = { (long)(durationMs * 0.20), (long)(durationMs * 0.34), (long)(durationMs * 0.48) };
        long timerPreset = Math.Max(20, (long)(durationMs * 0.38));
        List<PlcAnalogChannel>? analogOutputs = DefaultParam(profile, "analogOutputs", 0) >= 1
            ? new List<PlcAnalogChannel> { new("AO_Speed", Value: 50, Min: 0, Max: 100, Unit: "%") }
            : null;
        var events = new List<PlcLocalEvent>
        {
            new(startAt, "PULSE_BIT", "I0", null, startHold),
            new((long)(durationMs * 0.26), "PULSE_BIT", "I2", null, Math.Max(10, (long)(durationMs * 0.28))),
            new((long)(durationMs * 0.30), "PULSE_BIT", "I3", null, Math.Max(10, (long)(durationMs * 0.15))),
            new(partPulses[0], "PULSE_BIT", "I4", null, pulseHold),
            new(partPulses[1], "PULSE_BIT", "I4", null, pulseHold),
            new(partPulses[2], "PULSE_BIT", "I4", null, pulseHold)
        };
        var rungs = new List<PlcLocalRung>
        {
            Rung("r0", "Start/stop latch (I0 starts, NC I1 stops, Q0 seals in)", Coil("Q0"),
                new[] { Nc("I1") }, new List<List<PlcLocalCondition>> { Branch("I0"), Branch("Q0") }),
            Rung("r1", "Conveyor run output mirrors system run", Coil("Q1"), new[] { No("Q0") }),
            Rung("r2", "Pusher cylinder extends while part sensor I2 is active", Coil("Q2"), new[] { No("Q0"), No("I2") }),
            Rung("r3", "Vision inspection pass output", Coil("Q3"), new[] { No("Q0"), No("I3") }),
            Rung("r4", "Part counter (3 parts per batch, reset by I5)", Ctu("C_Parts", "Q4", 3, "I5"), new[] { No("I4") }),
            Rung("r5", "Batch complete output", Coil("Q5"), new[] { No("Q4") }),
            Rung("r6", "Run-stable timer", Ton("T_Run", "M11", timerPreset), new[] { No("Q0") }),
            Rung("r7", "Cycle-stable output", Coil("Q6"), new[] { No("M11") })
        };
        string name = chinese ? "AI 分拣输送单元" : "AI Sorting Conveyor Cell";
        return new PlcLocalScenario(
            Name: name,
            Description: "Generated by the offline planner from: " + Excerpt(prompt),
            VendorProfileId: profile.Id,
            ScanCycleMs: null,
            DurationMs: durationMs,
            Parameters: parameters,
            Events: events,
            Rungs: rungs,
            AnalogInputs: new List<PlcAnalogChannel> { new("AI_Temp", Raw: Math.Round(rawMax * 0.42), Min: 0, Max: 100, Unit: "C") },
            AnalogOutputs: analogOutputs,
            PidLoops: null,
            PwmChannels: new List<PlcPwmChannel> { new("PWM_Conveyor", "Q7", Math.Min(2000, pwmMax), 60) },
            HighSpeedCounters: new List<PlcHscChannel> { new("HSC_Parts", "I4", 3) });
    }

    private static PlcModelSpec BuildConveyorModel(PlcVendorProfile profile, long durationMs, bool chinese)
    {
        var nodes = new List<PlcModelNode>
        {
            N("control-cabinet", "box", -2.25, 0.75, -0.80, 0.90, 1.50, 0.55, "#5A6672", 0.55, 0.45, 0, "paintedmetal"),
            N("hmi-screen", "box", -2.25, 1.08, -0.51, 0.55, 0.34, 0.03, "#0F172A", 0.10, 0.20, 0.35, "screen"),
            N("plc-cpu", "box", -2.55, 0.44, -0.50, 0.16, 0.38, 0.06, "#CBD5E1", 0.60, 0.35, 0, "brushedmetal"),
            N("hmi-bezel", "box", -2.25, 1.08, -0.53, 0.62, 0.41, 0.025, "#1F2937", 0.40, 0.45, 0),
            N("run-lamp", "sphere", -2.00, 1.48, -0.50, 0.16, 0.16, 0.16, "#22C55E", 0.05, 0.30, 0.05, bindBit: "Q0", bindMode: "emissive", emissiveWhenOn: 2.4),
            N("cycle-lamp", "sphere", -2.24, 1.48, -0.50, 0.14, 0.14, 0.14, "#38BDF8", 0.05, 0.30, 0.05, bindBit: "Q6", bindMode: "emissive", emissiveWhenOn: 2.0),
            N("batch-lamp", "sphere", -1.83, 1.48, -0.50, 0.14, 0.14, 0.14, "#F59E0B", 0.05, 0.30, 0.05, bindBit: "Q5", bindMode: "emissive", emissiveWhenOn: 2.4),
            N("conveyor-frame", "box", 0.20, 0.18, 0.0, 3.30, 0.22, 1.00, "#334155", 0.65, 0.40, 0, "paintedmetal"),
            N("conveyor-belt", "box", 0.20, 0.31, 0.0, 3.10, 0.05, 0.76, "#111827", 0.05, 0.85, 0, "rubber"),
            N("roller-in", "cylinder", -1.20, 0.35, 0.0, 0.22, 0.90, 0.22, "#94A3B8", 0.90, 0.25, 0, "brushedmetal", new[] { 90.0, 0.0, 0.0 }, bindBit: "Q1", bindMode: "spin", spin: 720),
            N("roller-mid", "cylinder", 0.20, 0.35, 0.0, 0.22, 0.90, 0.22, "#94A3B8", 0.90, 0.25, 0, "brushedmetal", new[] { 90.0, 0.0, 0.0 }, bindBit: "Q1", bindMode: "spin", spin: 720),
            N("roller-out", "cylinder", 1.60, 0.35, 0.0, 0.22, 0.90, 0.22, "#94A3B8", 0.90, 0.25, 0, "brushedmetal", new[] { 90.0, 0.0, 0.0 }, bindBit: "Q1", bindMode: "spin", spin: 720),
            N("conveyor-motor", "cylinder", 2.05, 0.47, -0.62, 0.36, 0.55, 0.36, "#2563EB", 0.50, 0.35, 0, null, new[] { 0.0, 0.0, 90.0 }, bindBit: "Q1", bindMode: "spin", spin: 540),
            N("pusher-cylinder", "cylinder", -0.72, 0.68, -0.68, 0.28, 0.82, 0.28, "#B8C0CA", 0.85, 0.30, 0, "brushedmetal", new[] { 0.0, 0.0, 90.0 }),
            N("pusher-rod", "cylinder", 0.05, 0.68, -0.68, 0.13, 0.86, 0.13, "#E2E8F0", 0.90, 0.20, 0, null, new[] { 0.0, 0.0, 90.0 }, bindBit: "Q2", bindMode: "visible"),
            N("pusher-plate", "box", 0.53, 0.68, -0.68, 0.08, 0.44, 0.44, "#F59E0B", 0.35, 0.45, 0.05, null, null, bindBit: "Q2", bindMode: "visible"),
            N("vision-camera", "box", 0.95, 1.20, 0.15, 0.40, 0.34, 0.36, "#1F2937", 0.45, 0.40, 0, "paintedmetal"),
            N("vision-lens", "cylinder", 0.95, 0.97, 0.15, 0.22, 0.14, 0.22, "#0EA5E9", 0.30, 0.15, 0.05),
            N("vision-ring", "torus", 0.95, 0.90, 0.15, 0.36, 0.08, 0.36, "#F8FAFC", 0.20, 0.30, 0.25),
            N("vision-beam", "cylinder", 0.95, 0.62, 0.15, 0.12, 0.50, 0.12, "#38BDF8", 0.10, 0.20, 0.70, null, null, bindBit: "Q3", bindMode: "visible"),
            N("vision-pass-lamp", "sphere", 1.45, 1.20, -0.15, 0.16, 0.16, 0.16, "#22C55E", 0.05, 0.30, 0.05, bindBit: "Q3", bindMode: "emissive", emissiveWhenOn: 2.4),
            N("sensor-part", "box", -0.20, 0.52, 0.42, 0.16, 0.26, 0.12, "#EAB308", 0.30, 0.40, 0.10, bindBit: "I4", bindMode: "emissive", emissiveWhenOn: 1.8),
            N("counter-lamp", "sphere", 2.10, 1.20, -0.62, 0.16, 0.16, 0.16, "#F59E0B", 0.05, 0.30, 0.05, bindBit: "Q4", bindMode: "emissive", emissiveWhenOn: 2.4),
            N("cell-sign", "box", 0.20, 1.55, 0.90, 1.40, 0.28, 0.05, "#0F172A", 0.20, 0.35, 0.15, "screen")
        };
        string name = chinese ? $"AI 分拣输送单元模型 ({profile.Family})" : $"AI Sorting Cell Model ({profile.Family})";
        return new PlcModelSpec(name, "Procedural 3D model generated from the AI scenario; Q0/Q1/Q2/Q3/Q4/Q5/Q6 and I4 drive live nodes.",
            nodes, new PlcModelCamera(new[] { 0.0, 0.65, 0.0 }, 7.4, -18, -145));
    }

    // ---- Process tank / pump / PID -------------------------------------------------------------------------------

    private static PlcLocalScenario BuildProcess(string prompt, PlcVendorProfile profile, Dictionary<string, double> parameters,
        double scanMs, long durationMs, bool chinese)
    {
        double rawMax = DefaultParam(profile, "analogRawMax", 27648);
        double pwmMax = DefaultParam(profile, "pwmMaxFrequencyHz", 100_000);
        double setpoint = 65;
        Match spMatch = SetpointRegex.Match(prompt);
        if (spMatch.Success && double.TryParse(spMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double requestedSp))
            setpoint = Math.Clamp(requestedSp, 30, 95);
        long startAt = Math.Max(1, (long)(durationMs * 0.02));
        long startHold = Math.Max(10, (long)(durationMs * 0.07));
        var events = new List<PlcLocalEvent>
        {
            new(startAt, "PULSE_BIT", "I0", null, startHold),
            new(0, "WRITE_REGISTER", "D0", 25, null),
            new((long)(durationMs * 0.25), "WRITE_REGISTER", "D0", 55, null),
            new((long)(durationMs * 0.55), "WRITE_REGISTER", "D0", 78, null)
        };
        List<PlcAnalogChannel>? analogOutputs = DefaultParam(profile, "analogOutputs", 0) >= 1
            ? new List<PlcAnalogChannel> { new("AO_PumpDrive", Value: 62.5, Min: 0, Max: 100, Unit: "%") }
            : null;
        var rungs = new List<PlcLocalRung>
        {
            Rung("r0", "Pump run latch (I0 start, NC I1 stop)", Coil("Q0"),
                new[] { Nc("I1") }, new List<List<PlcLocalCondition>> { Branch("I0"), Branch("Q0") }),
            Rung("r1", "Soft-start timer", Ton("T_Soft", "M10", Math.Max(20, (long)(durationMs * 0.12))), new[] { No("Q0") }),
            Rung("r2", "Outlet valve opens after soft start", Coil("Q1"), new[] { No("M10") }),
            Rung("r3", "Level alarm (D0 >= 70)", Coil("Q2"), new[] { Cmp("D0", ">=", 70) }),
            Rung("r4", "High-high level alarm (D0 >= 85)", Coil("Q3"), new[] { Cmp("D0", ">=", 85) })
        };
        string name = chinese ? "AI 液位 PID 过程控制" : "AI Tank Level PID Process";
        return new PlcLocalScenario(
            Name: name,
            Description: "Generated by the offline planner from: " + Excerpt(prompt),
            VendorProfileId: profile.Id,
            ScanCycleMs: null,
            DurationMs: durationMs,
            Parameters: parameters,
            Events: events,
            Rungs: rungs,
            AnalogInputs: new List<PlcAnalogChannel> { new("AI_Level", Raw: Math.Round(rawMax * 0.55), Min: 0, Max: 100, Unit: "%") },
            AnalogOutputs: analogOutputs,
            PidLoops: new List<PlcPidLoop>
            {
                new("PID_Level", Kp: 1.6, Ki: 0.45, Kd: 0.12, Setpoint: setpoint, InitialPv: 25, ProcessGain: 1.1,
                    TimeConstantMs: 700, DeadTimeMs: 80, OutputMin: 0, OutputMax: 100, SampleMs: 100)
            },
            PwmChannels: new List<PlcPwmChannel> { new("PWM_Pump", "Q4", Math.Min(4000, pwmMax), 50) },
            HighSpeedCounters: null);
    }

    private static PlcModelSpec BuildProcessModel(PlcVendorProfile profile, long durationMs, bool chinese)
    {
        var nodes = new List<PlcModelNode>
        {
            N("control-cabinet", "box", -2.25, 0.75, -0.80, 0.90, 1.50, 0.55, "#5A6672", 0.55, 0.45, 0, "paintedmetal"),
            N("hmi-screen", "box", -2.25, 1.08, -0.51, 0.55, 0.34, 0.03, "#0F172A", 0.10, 0.20, 0.35, "screen"),
            N("plc-cpu", "box", -2.55, 0.44, -0.50, 0.16, 0.38, 0.06, "#CBD5E1", 0.60, 0.35, 0, "brushedmetal"),
            N("run-lamp", "sphere", -2.00, 1.48, -0.50, 0.16, 0.16, 0.16, "#22C55E", 0.05, 0.30, 0.05, bindBit: "Q0", bindMode: "emissive", emissiveWhenOn: 2.4),
            N("valve-lamp", "sphere", -2.24, 1.48, -0.50, 0.14, 0.14, 0.14, "#38BDF8", 0.05, 0.30, 0.05, bindBit: "Q1", bindMode: "emissive", emissiveWhenOn: 2.0),
            N("alarm-lamp", "sphere", -1.83, 1.48, -0.50, 0.14, 0.14, 0.14, "#EF4444", 0.05, 0.30, 0.05, bindBit: "Q2", bindMode: "emissive", emissiveWhenOn: 2.6),
            N("tank-body", "cylinder", 0.0, 0.76, 0.0, 1.22, 1.50, 1.22, "#CBD5E1", 0.55, 0.35, 0, "brushedmetal"),
            N("tank-lid", "torus", 0.0, 1.54, 0.0, 1.16, 0.14, 1.16, "#64748B", 0.80, 0.30),
            N("tank-base", "cylinder", 0.0, 0.05, 0.0, 1.36, 0.10, 1.36, "#334155", 0.60, 0.40, 0, "paintedmetal"),
            N("tank-liquid", "cylinder", 0.0, 0.55, 0.0, 1.04, 0.94, 1.04, "#0EA5E9", 0.10, 0.15, 0.18),
            N("level-gauge", "box", 0.0, 0.82, 0.58, 0.12, 1.00, 0.04, "#E2E8F0", 0.20, 0.35, 0.15),
            N("inlet-pipe", "cylinder", -1.10, 0.66, 0.0, 0.18, 0.92, 0.18, "#94A3B8", 0.85, 0.28, 0, "brushedmetal", new[] { 0.0, 0.0, 90.0 }),
            N("outlet-pipe", "cylinder", 1.12, 0.96, 0.0, 0.18, 1.04, 0.18, "#94A3B8", 0.85, 0.28, 0, "brushedmetal", new[] { 0.0, 0.0, 90.0 }),
            N("pump-body", "cylinder", 1.60, 0.50, 0.0, 0.58, 0.62, 0.58, "#2563EB", 0.55, 0.35, 0, "paintedmetal", new[] { 0.0, 0.0, 90.0 }, bindRegister: "D0", bindMode: "spin", spin: 9),
            N("pump-foot", "box", 1.60, 0.10, 0.0, 0.74, 0.16, 0.74, "#334155", 0.60, 0.45, 0, "paintedmetal"),
            N("valve-body", "box", 0.86, 0.96, 0.0, 0.26, 0.32, 0.26, "#DC2626", 0.35, 0.40, 0.05, null, null, bindBit: "Q1", bindMode: "emissive", emissiveWhenOn: 1.4),
            N("alarm-beacon", "sphere", 0.0, 1.92, 0.0, 0.22, 0.22, 0.22, "#EF4444", 0.05, 0.30, 0.05, bindBit: "Q2", bindMode: "emissive", emissiveWhenOn: 2.6),
            N("high-alarm-lamp", "sphere", 0.46, 1.92, 0.0, 0.17, 0.17, 0.17, "#F97316", 0.05, 0.30, 0.05, bindBit: "Q3", bindMode: "emissive", emissiveWhenOn: 2.4),
            N("level-probe", "cylinder", 0.0, 1.72, 0.0, 0.10, 0.36, 0.10, "#F59E0B", 0.45, 0.35, 0.05)
        };
        string name = chinese ? $"AI 液位过程控制模型 ({profile.Family})" : $"AI Tank Process Model ({profile.Family})";
        return new PlcModelSpec(name, "Procedural process cell generated from the AI scenario; D0 register drives pump rotation and alarms follow Q2/Q3.",
            nodes, new PlcModelCamera(new[] { 0.0, 0.95, 0.0 }, 7.4, -18, -145));
    }

    // ---- Traffic light -------------------------------------------------------------------------------------------

    private static PlcLocalScenario BuildTraffic(string prompt, PlcVendorProfile profile, Dictionary<string, double> parameters,
        double scanMs, long durationMs, bool chinese)
    {
        double rawMax = DefaultParam(profile, "analogRawMax", 27648);
        long startAt = Math.Max(1, (long)(durationMs * 0.02));
        long startHold = Math.Max(10, (long)(durationMs * 0.07));
        long redMs = Math.Max(20, (long)(durationMs * 0.22));
        long greenMs = Math.Max(20, (long)(durationMs * 0.30));
        long amberMs = Math.Max(20, (long)(durationMs * 0.14));
        var events = new List<PlcLocalEvent> { new(startAt, "PULSE_BIT", "I0", null, startHold) };
        var rungs = new List<PlcLocalRung>
        {
            Rung("r0", "Controller run latch (I0 start, NC I1 stop)", Coil("Q0"),
                new[] { Nc("I1") }, new List<List<PlcLocalCondition>> { Branch("I0"), Branch("Q0") }),
            Rung("r1", "Red phase timer (auto-reset after yellow)", Ton("T_Red", "M10", redMs), new[] { No("Q0"), Nc("M12") }),
            Rung("r2", "Green phase timer", Ton("T_Green", "M11", greenMs), new[] { No("M10") }),
            Rung("r3", "Amber phase timer", Ton("T_Yellow", "M12", amberMs), new[] { No("M11") }),
            Rung("r4", "Red lamp output", Coil("Q1"), new[] { No("Q0"), Nc("M10") }),
            Rung("r5", "Green lamp output", Coil("Q2"), new[] { No("M10"), Nc("M11") }),
            Rung("r6", "Amber lamp output", Coil("Q3"), new[] { No("M11"), Nc("M12") })
        };
        string name = chinese ? "AI 智能红绿灯控制器" : "AI Traffic Light Controller";
        return new PlcLocalScenario(
            Name: name,
            Description: "Generated by the offline planner from: " + Excerpt(prompt),
            VendorProfileId: profile.Id,
            ScanCycleMs: null,
            DurationMs: durationMs,
            Parameters: parameters,
            Events: events,
            Rungs: rungs,
            AnalogInputs: new List<PlcAnalogChannel> { new("AI_Ambient", Raw: Math.Round(rawMax * 0.50), Min: 0, Max: 100, Unit: "lux%") },
            AnalogOutputs: null,
            PidLoops: null,
            PwmChannels: null,
            HighSpeedCounters: null);
    }

    private static PlcModelSpec BuildTrafficModel(PlcVendorProfile profile, long durationMs, bool chinese)
    {
        var nodes = new List<PlcModelNode>
        {
            N("pole-base", "cylinder", 0.0, 0.06, 0.0, 0.56, 0.12, 0.56, "#334155", 0.55, 0.45, 0, "paintedmetal"),
            N("signal-pole", "cylinder", 0.0, 0.82, 0.0, 0.16, 1.52, 0.16, "#64748B", 0.75, 0.30, 0, "brushedmetal"),
            N("signal-housing", "box", 0.0, 1.74, 0.0, 0.50, 1.28, 0.36, "#111827", 0.35, 0.45, 0, "paintedmetal"),
            N("signal-backplate", "box", 0.0, 1.74, -0.20, 0.56, 1.34, 0.04, "#334155", 0.55, 0.40, 0),
            N("red-lens", "sphere", 0.0, 2.12, 0.20, 0.24, 0.24, 0.24, "#EF4444", 0.05, 0.25, 0.05, bindBit: "Q1", bindMode: "emissive", emissiveWhenOn: 2.8),
            N("amber-lens", "sphere", 0.0, 1.74, 0.20, 0.24, 0.24, 0.24, "#F59E0B", 0.05, 0.25, 0.05, bindBit: "Q3", bindMode: "emissive", emissiveWhenOn: 2.6),
            N("green-lens", "sphere", 0.0, 1.36, 0.20, 0.24, 0.24, 0.24, "#22C55E", 0.05, 0.25, 0.05, bindBit: "Q2", bindMode: "emissive", emissiveWhenOn: 2.8),
            N("red-visor", "box", 0.0, 2.29, 0.30, 0.34, 0.06, 0.24, "#0F172A", 0.30, 0.45, 0),
            N("amber-visor", "box", 0.0, 1.91, 0.30, 0.34, 0.06, 0.24, "#0F172A", 0.30, 0.45, 0),
            N("green-visor", "box", 0.0, 1.53, 0.30, 0.34, 0.06, 0.24, "#0F172A", 0.30, 0.45, 0),
            N("pedestrian-box", "box", 1.25, 1.22, 0.0, 0.36, 0.74, 0.26, "#111827", 0.35, 0.45, 0),
            N("pedestrian-pole", "cylinder", 1.25, 0.42, 0.0, 0.12, 0.82, 0.12, "#64748B", 0.75, 0.30, 0, "brushedmetal"),
            N("pedestrian-red", "sphere", 1.25, 1.40, 0.15, 0.16, 0.16, 0.16, "#EF4444", 0.05, 0.25, 0.05, bindBit: "Q1", bindMode: "emissive", emissiveWhenOn: 2.4),
            N("pedestrian-green", "sphere", 1.25, 1.04, 0.15, 0.16, 0.16, 0.16, "#22C55E", 0.05, 0.25, 0.05, bindBit: "Q2", bindMode: "emissive", emissiveWhenOn: 2.4),
            N("controller-cabinet", "box", -1.55, 0.66, -0.45, 0.82, 1.32, 0.52, "#5A6672", 0.55, 0.45, 0, "paintedmetal"),
            N("controller-hmi", "box", -1.55, 0.98, -0.18, 0.48, 0.30, 0.03, "#0F172A", 0.10, 0.20, 0.35, "screen"),
            N("controller-run-lamp", "sphere", -1.55, 1.46, -0.18, 0.14, 0.14, 0.14, "#22C55E", 0.05, 0.30, 0.05, bindBit: "Q0", bindMode: "emissive", emissiveWhenOn: 2.4),
            N("controller-panel", "box", -1.55, 0.48, -0.18, 0.60, 0.34, 0.03, "#1F2937", 0.45, 0.40, 0)
        };
        string name = chinese ? $"AI 红绿灯三维模型 ({profile.Family})" : $"AI Traffic Signal Model ({profile.Family})";
        return new PlcModelSpec(name, "Procedural traffic signal generated from the AI scenario; Q1/Q2/Q3 cycle the lenses and pedestrian signals.",
            nodes, new PlcModelCamera(new[] { -0.1, 1.15, 0.0 }, 7.6, -16, -150));
    }

    // ---- Builders ------------------------------------------------------------------------------------------------

    private static PlcLocalCondition No(string address) => new(address);
    private static PlcLocalCondition Nc(string address) => new(address, true);
    private static PlcLocalCondition Cmp(string address, string op, double value) => new(address, null, op, value);
    private static List<PlcLocalCondition> Branch(params string[] addresses) => addresses.Select(a => new PlcLocalCondition(a)).ToList();
    private static PlcLocalOutput Coil(string address) => new("COIL", address);
    private static PlcLocalOutput Ton(string name, string address, long presetMs) => new("TON", address, Name: name, PresetMs: presetMs);
    private static PlcLocalOutput Ctu(string name, string address, int preset, string resetAddress) => new("CTU", address, Name: name, Preset: preset, ResetAddress: resetAddress);

    private static PlcLocalRung Rung(string id, string comment, PlcLocalOutput output, PlcLocalCondition[] conditions,
        List<List<PlcLocalCondition>>? parallel = null)
        => new(id, comment, conditions.ToList(), parallel, output);

    private static PlcModelNode N(string id, string shape, double x, double y, double z, double sx, double sy, double sz,
        string color, double metallic = 0.3, double roughness = 0.5, double emissive = 0.0, string? detail = null,
        double[]? rotation = null, string? bindBit = null, string? bindRegister = null, string? bindMode = null,
        double? spin = null, double? emissiveWhenOn = null)
        => new(Id: id, Name: id.Replace('-', ' '), Shape: shape, Position: new[] { x, y, z }, Size: new[] { sx, sy, sz },
            Rotation: rotation ?? new[] { 0.0, 0.0, 0.0 }, Color: color, Metallic: metallic, Roughness: roughness,
            Emissive: emissive, Detail: detail, Visible: true, BindBit: bindBit, BindRegister: bindRegister,
            SpinDegreesPerUnit: spin, EmissiveWhenOn: emissiveWhenOn, Sides: null, BindMode: bindMode);

    private static PlcParameterSpec? ParamSpec(PlcVendorProfile profile, string key)
        => profile.Parameters.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));

    private static double DefaultParam(PlcVendorProfile profile, string key, double fallback)
        => ParamSpec(profile, key)?.Default ?? fallback;

    private static string Excerpt(string text)
    {
        string single = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return single.Length <= 140 ? single : single[..140] + "...";
    }
}
