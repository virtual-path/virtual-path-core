using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using VirtualPathCore.Models.Plc;
using VirtualPathCore.Services.Plc;
using Xunit;

namespace VirtualPathCore.Tests;

public class PlcLocalSimulatorTests
{
    private static PlcLocalSimulator CreateSimulator() => new(new PlcProfileRegistry());

    private static PlcLocalCondition No(string a) => new(a);
    private static PlcLocalCondition Nc(string a) => new(a, true);
    private static PlcLocalCondition Cmp(string a, string op, double v) => new(a, null, op, v);
    private static PlcLocalOutput Coil(string a) => new("COIL", a);
    private static PlcLocalOutput Ton(string name, string a, long ms) => new("TON", a, Name: name, PresetMs: ms);
    private static PlcLocalOutput Tof(string name, string a, long ms) => new("TOF", a, Name: name, PresetMs: ms);
    private static PlcLocalOutput Ctu(string name, string a, int preset, string reset) => new("CTU", a, Name: name, Preset: preset, ResetAddress: reset);
    private static List<List<PlcLocalCondition>> Or(params string[] addresses)
        => addresses.Select(a => new List<PlcLocalCondition> { new(a) }).ToList();
    private static PlcLocalRung Rung(string id, PlcLocalOutput output, PlcLocalCondition[] conditions, List<List<PlcLocalCondition>>? parallel = null)
        => new(id, id, conditions.ToList(), parallel, output);

    private static PlcLocalScenario LatchTimerCounterScenario() => new(
        Name: "Latch, timer and counter",
        Description: "simulator unit test",
        VendorProfileId: "iec-generic",
        DurationMs: 1000,
        Parameters: new Dictionary<string, double> { ["scanCycleMs"] = 10 },
        Events: new List<PlcLocalEvent>
        {
            new(50, "PULSE_BIT", "I0", null, 100),
            new(300, "PULSE_BIT", "I4", null, 40),
            new(400, "PULSE_BIT", "I4", null, 40),
            new(500, "PULSE_BIT", "I4", null, 40),
            new(600, "WRITE_REGISTER", "D0", 2, null)
        },
        Rungs: new List<PlcLocalRung>
        {
            // A rung is true when every series condition and at least one parallel branch are true.
            Rung("r0", Coil("Q0"), new[] { Nc("I1") }, Or("I0", "Q0")),
            Rung("r1", Ton("T1", "Q1", 200), new[] { No("Q0") }),
            Rung("r2", Ctu("C1", "Q2", 3, "I5"), new[] { No("I4") }),
            Rung("r3", new PlcLocalOutput("SET", "M10"), new[] { No("Q2") }),
            Rung("r4", Coil("Q3"), new[] { Cmp("D0", ">=", 2) }),
            Rung("r5", Tof("T2", "Q4", 100), new[] { No("I0") })
        });

    [Fact]
    public void Run_LatchTimerCounterComparisonAndTof_ProduceExpectedOutputsAndTrace()
    {
        PlcLocalSimulator simulator = CreateSimulator();
        PlcLocalScenario scenario = LatchTimerCounterScenario();
        Assert.Empty(simulator.Validate(scenario));

        PlcLocalResult result = simulator.Run(scenario);

        Assert.Equal("1.0", result.SchemaVersion);
        Assert.Equal("iec-generic", result.VendorProfileId);
        Assert.Equal(10, result.ScanCycleMs);
        Assert.Equal(1000, result.DurationMs);
        Assert.Equal(101, result.ScanCount);
        Assert.Equal(10, result.EffectiveParameters["scanCycleMs"]);

        // Seal-in latch: Q0 turns on at 50 ms and stays on after I0 is released.
        Assert.True(result.Outputs["Q0"], string.Join("\n", result.Trace.Select(e => $"{e.TMs} {e.Kind} {e.Address} {e.Value}")));
        Assert.True(result.Outputs["Q1"]);
        Assert.True(result.Outputs["Q2"]);
        Assert.True(result.Outputs["Q3"]);
        Assert.True(result.MemoryBits["M10"]);
        Assert.False(result.Outputs["Q4"]); // TOF off-delay elapsed while I0 was released from 150 ms.
        Assert.False(result.Inputs["I0"]);
        Assert.False(result.Inputs["I4"]);
        Assert.False(result.Inputs["I5"]);
        Assert.False(result.Inputs["I1"]);
        Assert.Equal(2, result.Registers["D0"]);
        Assert.Equal("QX0.0", result.AddressMap["Q0"]);
        Assert.Equal("MW0", result.AddressMap["D0"]);
        Assert.Equal("IX0.4", result.AddressMap["I4"]);

        var q0Trace = result.Trace.Where(e => e.Kind == "OUTPUT" && e.Address == "Q0").ToList();
        Assert.Single(q0Trace);
        Assert.Equal(50, q0Trace[0].TMs);
        Assert.Equal(true, q0Trace[0].Value);
        Assert.Equal("QX0.0", q0Trace[0].VendorAddress);

        var q1Trace = result.Trace.Where(e => e.Kind == "OUTPUT" && e.Address == "Q1").ToList();
        Assert.Single(q1Trace);
        Assert.Equal((250L, true), (q1Trace[0].TMs, (bool)q1Trace[0].Value!));
        var q4Trace = result.Trace.Where(e => e.Kind == "OUTPUT" && e.Address == "Q4").ToList();
        Assert.Equal(2, q4Trace.Count);
        Assert.Equal((50L, true), (q4Trace[0].TMs, (bool)q4Trace[0].Value!));
        Assert.Equal((250L, false), (q4Trace[1].TMs, (bool)q4Trace[1].Value!));

        var counterTrace = result.Trace.Where(e => e.Kind == "OUTPUT" && e.Address == "Q2").ToList();
        Assert.Single(counterTrace);
        Assert.Equal(500, counterTrace[0].TMs);
        Assert.Contains(result.Trace, e => e.Kind == "OUTPUT" && e.Address == "M10" && (bool)e.Value! && e.TMs == 500);
        Assert.Contains(result.Trace, e => e.Kind == "REGISTER" && e.Address == "D0" && (int)e.Value! == 2 && e.TMs == 600);

        PlcLocalTimerState t1 = Assert.Single(result.Timers, t => t.Name == "T1");
        Assert.Equal("TON", t1.Kind);
        Assert.True(t1.Done);
        Assert.Equal(200, t1.PresetMs);
        Assert.Equal("Q1", t1.Output);
        PlcLocalTimerState t2 = Assert.Single(result.Timers, t => t.Name == "T2");
        Assert.Equal("TOF", t2.Kind);
        Assert.False(t2.Done);
        PlcLocalCounterState c1 = Assert.Single(result.Counters);
        Assert.Equal("C1", c1.Name);
        Assert.Equal(3, c1.Count);
        Assert.Equal(3, c1.Preset);
        Assert.True(c1.Done);
        Assert.Equal("I5", c1.ResetAddress);

        // Deterministic: identical input yields byte-identical JSON.
        string first = JsonSerializer.Serialize(result);
        string second = JsonSerializer.Serialize(CreateSimulator().Run(LatchTimerCounterScenario()));
        Assert.Equal(first, second);
    }

    [Fact]
    public void Run_TonTiming_AndTofHoldoff_AreExactToTheScan()
    {
        PlcLocalSimulator simulator = CreateSimulator();
        PlcLocalScenario at250 = new(
            Name: "Timers A", VendorProfileId: "iec-generic", DurationMs: 250,
            Parameters: new Dictionary<string, double> { ["scanCycleMs"] = 10 },
            Events: new List<PlcLocalEvent> { new(100, "PULSE_BIT", "I0", null, 100) },
            Rungs: new List<PlcLocalRung>
            {
                Rung("r0", Ton("T1", "Q1", 50), new[] { No("I0") }),
                Rung("r1", Tof("T2", "Q2", 100), new[] { No("I0") })
            });
        Assert.Empty(simulator.Validate(at250));
        PlcLocalResult result250 = simulator.Run(at250);
        var q1 = result250.Trace.Where(e => e.Kind == "OUTPUT" && e.Address == "Q1").ToList();
        Assert.Equal(2, q1.Count);
        Assert.Equal((150L, true), (q1[0].TMs, (bool)q1[0].Value!));
        Assert.Equal((200L, false), (q1[1].TMs, (bool)q1[1].Value!));
        Assert.False(result250.Outputs["Q1"]);
        // TOF keeps Q2 on for its 100 ms off-delay after I0 falls at 200 ms.
        Assert.True(result250.Outputs["Q2"]);

        PlcLocalScenario at350 = at250 with { DurationMs = 350 };
        PlcLocalResult result350 = simulator.Run(at350);
        var q2 = result350.Trace.Where(e => e.Kind == "OUTPUT" && e.Address == "Q2").ToList();
        Assert.Equal(2, q2.Count);
        Assert.Equal((100L, true), (q2[0].TMs, (bool)q2[0].Value!));
        Assert.Equal((300L, false), (q2[1].TMs, (bool)q2[1].Value!));
        Assert.False(result350.Outputs["Q2"]);
    }

    [Fact]
    public void Run_CounterResetAndSetResetCoil_WorkInScanOrder()
    {
        PlcLocalSimulator simulator = CreateSimulator();
        PlcLocalScenario scenario = new(
            Name: "Counter reset", VendorProfileId: "iec-generic", DurationMs: 800,
            Parameters: new Dictionary<string, double> { ["scanCycleMs"] = 10 },
            Events: new List<PlcLocalEvent>
            {
                new(100, "PULSE_BIT", "I4", null, 30),
                new(200, "PULSE_BIT", "I4", null, 30),
                new(300, "PULSE_BIT", "I5", null, 30),
                new(400, "PULSE_BIT", "I4", null, 30),
                new(500, "SET_BIT", "I6", null, null)
            },
            Rungs: new List<PlcLocalRung>
            {
                Rung("r0", Ctu("C1", "Q2", 2, "I5"), new[] { No("I4") }),
                Rung("r1", new PlcLocalOutput("SET", "M20"), new[] { No("I6") }),
                Rung("r2", new PlcLocalOutput("RESET", "M20"), new[] { No("I7") }),
                Rung("r3", new PlcLocalOutput("COIL", "M21"), new[] { Nc("M20") })
            });
        Assert.Empty(simulator.Validate(scenario));
        PlcLocalResult result = simulator.Run(scenario);
        // Two pulses before reset -> done at 200 ms, reset pulse at 300 clears count, pulse at 400 counts once.
        PlcLocalCounterState c1 = Assert.Single(result.Counters);
        Assert.Equal(1, c1.Count);
        Assert.False(c1.Done);
        Assert.False(result.Outputs["Q2"]);
        // SET M20 at 500 ms turns the NC contact M21 off from that scan on.
        Assert.True(result.MemoryBits["M20"]);
        Assert.False(result.MemoryBits["M21"]);
        Assert.Contains(result.Trace, e => e.Kind == "OUTPUT" && e.Address == "Q2" && (bool)e.Value! && e.TMs == 200);
        Assert.Contains(result.Trace, e => e.Kind == "OUTPUT" && e.Address == "Q2" && !(bool)e.Value! && e.TMs == 300);
        Assert.Contains(result.Trace, e => e.Kind == "OUTPUT" && e.Address == "M21" && !(bool)e.Value! && e.TMs == 500);
    }

    [Fact]
    public void Run_AnalogScaling_Pid_Pwm_AndHighSpeedCounter_AreDeterministic()
    {
        PlcLocalSimulator simulator = CreateSimulator();
        var scenario = new PlcLocalScenario(
            Name: "Analog PID PWM HSC",
            VendorProfileId: "siemens-s7-1500",
            DurationMs: 3000,
            Parameters: new Dictionary<string, double> { ["scanCycleMs"] = 10 },
            Events: new List<PlcLocalEvent>
            {
                new(100, "PULSE_BIT", "I3", null, 20),
                new(200, "PULSE_BIT", "I3", null, 20),
                new(300, "PULSE_BIT", "I3", null, 20),
                new(400, "PULSE_BIT", "I3", null, 20)
            },
            Rungs: new List<PlcLocalRung>(),
            AnalogInputs: new List<PlcAnalogChannel> { new("AI0", Raw: 13824, Min: 0, Max: 100, Unit: "%") },
            AnalogOutputs: new List<PlcAnalogChannel> { new("AO0", Value: 50, Min: 0, Max: 100, Unit: "%") },
            PidLoops: new List<PlcPidLoop>
            {
                new("PID1", Kp: 2, Ki: 1, Kd: 0, Setpoint: 50, InitialPv: 0, ProcessGain: 1, TimeConstantMs: 500,
                    DeadTimeMs: 0, OutputMin: 0, OutputMax: 100, SampleMs: 100)
            },
            PwmChannels: new List<PlcPwmChannel> { new("PWM1", "Q7", 1000, 25) },
            HighSpeedCounters: new List<PlcHscChannel> { new("HSC1", "I3", 4) });
        Assert.Empty(simulator.Validate(scenario));

        PlcLocalResult result = simulator.Run(scenario);

        PlcAnalogResult ai = Assert.Single(result.AnalogInputs);
        Assert.Equal("AI0", ai.Channel);
        Assert.Equal(50, ai.Value, 6);
        Assert.Equal(50, ai.Percent, 6);
        Assert.Equal(13824, ai.Raw);
        PlcAnalogResult ao = Assert.Single(result.AnalogOutputs);
        Assert.Equal(50, ao.Value, 6);
        Assert.Equal(50, ao.Percent, 6);
        Assert.Equal(13824, ao.Raw);

        PlcPidResult pid = Assert.Single(result.PidLoops);
        Assert.Equal("PID1", pid.Name);
        Assert.Equal(30, pid.SampleCount);
        Assert.InRange(pid.FinalPv, 42.0, 58.0);
        Assert.InRange(pid.SteadyError, -8.0, 8.0);
        Assert.InRange(pid.FinalOutput, 0.0, 100.0);
        Assert.True(pid.MaxPv >= pid.MinPv);
        Assert.True(pid.OvershootPercent >= 0);

        PlcPwmResult pwm = Assert.Single(result.PwmChannels);
        Assert.Equal("Q7", pwm.Output);
        Assert.Equal("Q0.7", pwm.VendorOutput);
        Assert.Equal(1000, pwm.PeriodUs);
        Assert.Equal(250, pwm.OnTimeUs);
        Assert.Equal(750, pwm.OffTimeUs);

        PlcHscResult hsc = Assert.Single(result.HighSpeedCounters);
        Assert.Equal("I3", hsc.Input);
        Assert.Equal("I0.3", hsc.VendorInput);
        Assert.Equal(4, hsc.Count);
        Assert.Equal(4, hsc.Preset);
        Assert.True(hsc.Reached);
        Assert.Equal(4, result.Trace.Count(e => e.Kind == "HSC"));

        // Dead-time PID variant (no dead time above); run a second variant with dead time and verify validity.
        var deadTime = scenario with
        {
            PidLoops = new List<PlcPidLoop>
            {
                new("PID_Dead", Kp: 1.2, Ki: 0.5, Kd: 0.05, Setpoint: 40, InitialPv: 10, ProcessGain: 1,
                    TimeConstantMs: 600, DeadTimeMs: 200, OutputMin: 0, OutputMax: 100, SampleMs: 100)
            }
        };
        Assert.Empty(simulator.Validate(deadTime));
        PlcPidResult deadResult = Assert.Single(simulator.Run(deadTime).PidLoops);
        Assert.Equal("PID_Dead", deadResult.Name);
        Assert.True(deadResult.SampleCount == 30);
    }

    [Fact]
    public void Run_AppliesVendorAddressFormatting_FromTheSelectedProfile()
    {
        PlcLocalSimulator simulator = CreateSimulator();
        var scenario = new PlcLocalScenario(
            Name: "Mitsubishi formatting",
            VendorProfileId: "mitsubishi-fx5u",
            DurationMs: 100,
            Events: new List<PlcLocalEvent> { new(0, "SET_BIT", "I0", null, null) },
            Rungs: new List<PlcLocalRung> { Rung("r0", Coil("Q0"), new[] { No("I0") }) });
        Assert.Empty(simulator.Validate(scenario));
        PlcLocalResult result = simulator.Run(scenario);
        Assert.True(result.Outputs["Q0"]);
        Assert.Equal("X0", result.AddressMap["I0"]);
        Assert.Equal("Y0", result.AddressMap["Q0"]);
        PlcLocalTraceEvent outputEvent = Assert.Single(result.Trace, e => e.Kind == "OUTPUT");
        Assert.Equal("Y0", outputEvent.VendorAddress);
        Assert.Equal("Mitsubishi Electric", result.Vendor);
        Assert.Equal("MELSEC iQ-F FX5U", result.Family);
    }

    [Fact]
    public void Validation_ReportsReadableContractViolations_AndRunThrows()
    {
        PlcLocalSimulator simulator = CreateSimulator();
        var good = new PlcLocalScenario(
            Name: "Good", VendorProfileId: "siemens-s7-1200", DurationMs: 500,
            Parameters: new Dictionary<string, double> { ["scanCycleMs"] = 10 },
            Events: new List<PlcLocalEvent> { new(100, "PULSE_BIT", "I0", null, 50) },
            Rungs: new List<PlcLocalRung> { Rung("r0", Coil("Q0"), new[] { No("I0") }) });
        Assert.Empty(simulator.Validate(good));

        var cases = new List<(PlcLocalScenario Scenario, string Expected)>
        {
            (good with { Name = "" }, "name"),
            (good with { DurationMs = null }, "durationMs"),
            (good with { DurationMs = 0 }, "durationMs"),
            (good with { DurationMs = PlcLocalSimulator.MaxDurationMs + 1 }, "durationMs"),
            (good with { VendorProfileId = "missing-vendor" }, "unknown profile"),
            (good with { Parameters = new Dictionary<string, double> { ["unknownParam"] = 1 } }, "unknown parameter"),
            (good with { Parameters = new Dictionary<string, double> { ["scanCycleMs"] = 0 } }, "within"),
            (good with { Parameters = new Dictionary<string, double> { ["scanCycleMs"] = double.NaN } }, "finite"),
            (good with { ScanCycleMs = 500 }, "scanCycleMs"),
            (good with { DurationMs = 600_000, ScanCycleMs = 1, Events = new List<PlcLocalEvent>(), Rungs = new List<PlcLocalRung>() }, "200000"),
            (good with { Events = new List<PlcLocalEvent> { new(null, "SET_BIT", "I0") } }, "atMs"),
            (good with { Events = new List<PlcLocalEvent> { new(600, "SET_BIT", "I0") } }, "atMs"),
            (good with { Events = new List<PlcLocalEvent> { new(10, "TOGGLE", "I0") } }, "kind"),
            (good with { Events = new List<PlcLocalEvent> { new(10, "SET_BIT", "X9") } }, "invalid address"),
            (good with { Events = new List<PlcLocalEvent> { new(10, "SET_BIT", "Q0") } }, "input (I) or memory (M)"),
            (good with { Events = new List<PlcLocalEvent> { new(10, "SET_BIT", "I0", 1) } }, "value"),
            (good with { Events = new List<PlcLocalEvent> { new(10, "WRITE_REGISTER", "I0", 5) } }, "register address"),
            (good with { Events = new List<PlcLocalEvent> { new(10, "WRITE_REGISTER", "D0", 1.5) } }, "integer"),
            (good with { Events = new List<PlcLocalEvent> { new(10, "PULSE_BIT", "I0") } }, "durationMs"),
            (good with { Events = new List<PlcLocalEvent> { new(480, "PULSE_BIT", "I0", null, 50) } }, "ends after"),
            (good with { Rungs = new List<PlcLocalRung> { Rung("r0", Coil("Q0"), new[] { No("I0") }), Rung("r0", Coil("Q1"), new[] { No("I0") }) } }, "duplicate rung id"),
            (good with { Rungs = new List<PlcLocalRung> { Rung("r0", Coil("Q0"), Array.Empty<PlcLocalCondition>()) } }, "at least one condition"),
            (good with { Rungs = new List<PlcLocalRung> { Rung("r0", Coil("Q0"), new[] { Cmp("D0", "??", 1) }) } }, "op"),
            (good with { Rungs = new List<PlcLocalRung> { Rung("r0", Coil("Q0"), new[] { new PlcLocalCondition("I0", Op: "==") }) } }, "only valid for register"),
            (good with { Rungs = new List<PlcLocalRung> { Rung("r0", new PlcLocalOutput("LATCH", "Q0"), new[] { No("I0") }) } }, "kind"),
            (good with { Rungs = new List<PlcLocalRung> { Rung("r0", Coil("I0"), new[] { No("I1") }) } }, "output must be Q or M"),
            (good with { Rungs = new List<PlcLocalRung> { Rung("r0", Ton("T1", "Q1", 100), new[] { No("I0") }), Rung("r1", Ton("T1", "Q2", 100), new[] { No("I0") }) } }, "duplicate timer name"),
            (good with { Rungs = new List<PlcLocalRung> { Rung("r0", new PlcLocalOutput("TON", "Q1", Name: "T1"), new[] { No("I0") }) } }, "presetMs"),
            (good with { Rungs = new List<PlcLocalRung> { Rung("r0", Ctu("C1", "Q2", 0, "I5"), new[] { No("I0") }) } }, "preset"),
            (good with { AnalogInputs = new List<PlcAnalogChannel> { new("AI0", Min: 0, Max: 100) } }, "raw: required"),
            (good with { AnalogInputs = new List<PlcAnalogChannel> { new("AI0", Raw: 99999, Min: 0, Max: 100) } }, "profile analogRawMax"),
            (good with { AnalogOutputs = new List<PlcAnalogChannel> { new("AO0", Min: 0, Max: 100) } }, "value: required"),
            (good with { AnalogOutputs = new List<PlcAnalogChannel> { new("AO0", Value: 120, Min: 0, Max: 100) } }, "within min..max"),
            (good with { PidLoops = new List<PlcPidLoop> { new("PID1", Ki: 1, Kd: 0, Setpoint: 50) } }, "kp"),
            (good with { PidLoops = new List<PlcPidLoop> { new("PID1", Kp: 1, Ki: 1, Kd: 0, Setpoint: 50, TimeConstantMs: 0) } }, "timeConstantMs"),
            (good with { PwmChannels = new List<PlcPwmChannel> { new("PWM1", "Q7", 500_000, 50) } }, "pwmMaxFrequencyHz"),
            (good with { PwmChannels = new List<PlcPwmChannel> { new("PWM1", "D0", 1000, 50) } }, "output: must be Q or M"),
            (good with { PwmChannels = new List<PlcPwmChannel> { new("PWM1", "Q7", 1000, 150) } }, "dutyPercent"),
            (good with { HighSpeedCounters = new List<PlcHscChannel> { new("HSC1", "Q0", 3) } }, "input: must be I or M")
        };
        foreach ((PlcLocalScenario scenario, string expected) in cases)
        {
            IReadOnlyList<string> errors = simulator.Validate(scenario);
            Assert.True(errors.Count > 0, $"Expected a validation error containing '{expected}' for scenario '{scenario.Name}'.");
            Assert.True(errors.Any(e => e.Contains(expected, StringComparison.OrdinalIgnoreCase)),
                $"Expected error containing '{expected}', got: {string.Join(" | ", errors)}");
        }

        IReadOnlyList<string> nullErrors = simulator.Validate(null);
        Assert.Contains(nullErrors, e => e.Contains("scenario"));
        var exception = Assert.Throws<PlcLocalSimulationException>(() => simulator.Run(good with { Name = "" }));
        Assert.NotEmpty(exception.Details);
        Assert.False(simulator.TryRun(good with { Name = "" }, out PlcLocalResult? result, out IReadOnlyList<string> tryErrors));
        Assert.Null(result);
        Assert.NotEmpty(tryErrors);
        Assert.True(simulator.TryRun(good, out PlcLocalResult? ok, out IReadOnlyList<string> okErrors));
        Assert.NotNull(ok);
        Assert.Empty(okErrors);
    }

    [Fact]
    public void Validation_EnforcesProfileChannelCapacities_ForTimersAnalogPidPwmAndHsc()
    {
        var registry = new PlcProfileRegistry();
        registry.TryGet("iec-generic", out PlcVendorProfile template);
        PlcParameterSpec Spec(string key, double value) => template.Parameters.First(p => p.Key == key) with { Min = 0, Max = Math.Max(value, 10), Default = value };
        PlcVendorProfile small = template with
        {
            Id = "small-plc",
            Vendor = "Test",
            Family = "Small",
            Parameters = new List<PlcParameterSpec>
            {
                Spec("scanCycleMs", 10), Spec("timerCount", 1), Spec("counterCount", 1), Spec("analogInputs", 1),
                Spec("analogOutputs", 1), Spec("analogRawMax", 1000), Spec("pidLoops", 1), Spec("pwmChannels", 1),
                Spec("pwmMaxFrequencyHz", 1000), Spec("highSpeedCounters", 0), Spec("hscMaxFrequencyKhz", 10)
            }
        };
        Assert.True(registry.TryRegister(small, "test", out IReadOnlyList<string> regErrors), string.Join("; ", regErrors));
        var simulator = new PlcLocalSimulator(registry);
        var scenario = new PlcLocalScenario(
            Name: "Capacities", VendorProfileId: "small-plc", DurationMs: 500,
            Rungs: new List<PlcLocalRung>
            {
                Rung("r0", Ton("T1", "Q1", 50), new[] { No("I0") }),
                Rung("r1", Ton("T2", "Q2", 50), new[] { No("I0") }),
                Rung("r2", Ctu("C1", "Q3", 1, "I5"), new[] { No("I0") }),
                Rung("r3", Ctu("C2", "Q4", 1, "I5"), new[] { No("I0") })
            },
            AnalogInputs: new List<PlcAnalogChannel> { new("AI0", Raw: 500, Min: 0, Max: 100), new("AI1", Raw: 500, Min: 0, Max: 100) },
            AnalogOutputs: new List<PlcAnalogChannel> { new("AO0", Value: 10, Min: 0, Max: 100), new("AO1", Value: 10, Min: 0, Max: 100) },
            PidLoops: new List<PlcPidLoop>
            {
                new("P1", Kp: 1, Ki: 0, Kd: 0, Setpoint: 10),
                new("P2", Kp: 1, Ki: 0, Kd: 0, Setpoint: 10)
            },
            PwmChannels: new List<PlcPwmChannel> { new("W1", "Q5", 500, 50), new("W2", "Q6", 5000, 50) },
            HighSpeedCounters: new List<PlcHscChannel> { new("H1", "I3", 2) });
        IReadOnlyList<string> errors = simulator.Validate(scenario);
        Assert.Contains(errors, e => e.Contains("allows 1 timers"));
        Assert.Contains(errors, e => e.Contains("allows 1 counters"));
        Assert.Contains(errors, e => e.Contains("analogInputs") && e.Contains("allows 1"));
        Assert.Contains(errors, e => e.Contains("analogOutputs") && e.Contains("allows 1"));
        Assert.Contains(errors, e => e.Contains("pidLoops") && e.Contains("allows 1"));
        Assert.Contains(errors, e => e.Contains("pwmChannels") && e.Contains("allows 1"));
        Assert.Contains(errors, e => e.Contains("highSpeedCounters") && e.Contains("allows 0"));
        Assert.Contains(errors, e => e.Contains("frequencyHz") && e.Contains("pwmMaxFrequencyHz"));
    }
}
