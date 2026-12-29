using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using VirtualPathCore.Models.Plc;

namespace VirtualPathCore.Services.Plc;

/// <summary>
/// Built-in PLC vendor/family profiles covering the major PLC ecosystems plus a generic IEC profile.
/// Every profile exposes the same canonical parameter keys (scan cycle, watchdog, digital / analog I/O,
/// analog raw range, memory, timers, counters, high-speed counters, PWM, PID, ports) so third-party
/// callers and the AI agent can compare across vendors and override values consistently.
/// </summary>
public static class PlcVendorCatalog
{
    public const string FallbackProfileId = "iec-generic";

    public static IReadOnlyList<PlcVendorProfile> CreateBuiltins() => new List<PlcVendorProfile>
    {
        Build("siemens-s7-1200", "Siemens", "SIMATIC S7-1200 (CPU 1214C)", "Compact S7-1200 controller with integrated I/O, PROFINET and up to 6 high-speed counters.",
            new[] { "PROFINET", "S7", "Modbus TCP", "OPC UA" }, new PlcAddressScheme("I{byte}.{bit}", "Q{byte}.{bit}", "M{byte}.{bit}", "DB1.DBW{index}", "T{index}", "C{index}", "IW{index}", "QW{index}"),
            scan: (1, 100, 10), watchdog: (100, 10000, 500), di: 14, dout: 10, ai: 2, ao: 0, rawMax: 27648, workKb: 75, retKb: 10, timers: 2048, counters: 256, hsc: 6, hscKhz: 100, pwm: 4, pwmHz: 100000, pid: 16, serial: 1, ethernet: 1),
        Build("siemens-s7-1500", "Siemens", "SIMATIC S7-1500 (CPU 1516-3 PN/DP)", "High-end S7-1500 controller with large memory, integrated motion / PID and dual PROFINET interfaces.",
            new[] { "PROFINET", "S7", "Modbus TCP", "OPC UA" }, new PlcAddressScheme("I{byte}.{bit}", "Q{byte}.{bit}", "M{byte}.{bit}", "DB1.DBW{index}", "T{index}", "C{index}", "IW{index}", "QW{index}"),
            scan: (1, 100, 1), watchdog: (50, 10000, 300), di: 32, dout: 32, ai: 8, ao: 4, rawMax: 27648, workKb: 1024, retKb: 128, timers: 4096, counters: 512, hsc: 8, hscKhz: 100, pwm: 8, pwmHz: 100000, pid: 64, serial: 2, ethernet: 2),
        Build("mitsubishi-fx5u", "Mitsubishi Electric", "MELSEC iQ-F FX5U", "Compact FX5U controller with built-in Ethernet, analog and high-speed counter inputs.",
            new[] { "MELSEC", "Modbus RTU", "Modbus TCP", "Ethernet" }, new PlcAddressScheme("X{index}", "Y{index}", "M{index}", "D{index}", "T{index}", "C{index}", "AI{index}", "AO{index}"),
            scan: (1, 200, 1), watchdog: (10, 10000, 100), di: 16, dout: 16, ai: 2, ao: 1, rawMax: 4000, workKb: 64, retKb: 12, timers: 512, counters: 256, hsc: 8, hscKhz: 200, pwm: 4, pwmHz: 100000, pid: 4, serial: 1, ethernet: 1),
        Build("mitsubishi-q03udv", "Mitsubishi Electric", "MELSEC iQ-R Q03UDV", "Modular iQ-R CPU with multi-CPU / motion support.",
            new[] { "MELSEC", "Modbus RTU", "Modbus TCP", "Ethernet" }, new PlcAddressScheme("X{index}", "Y{index}", "M{index}", "D{index}", "T{index}", "C{index}", "AI{index}", "AO{index}"),
            scan: (1, 200, 1), watchdog: (10, 10000, 100), di: 256, dout: 256, ai: 32, ao: 16, rawMax: 4000, workKb: 256, retKb: 64, timers: 2048, counters: 1024, hsc: 8, hscKhz: 200, pwm: 8, pwmHz: 100000, pid: 64, serial: 2, ethernet: 1),
        Build("omron-nx102", "Omron", "SYSMAC NX102-9000", "NX1 machine automation controller with EtherCAT, EtherNet/IP and OPC UA.",
            new[] { "EtherNet/IP", "EtherCAT", "Modbus TCP", "OPC UA" }, new PlcAddressScheme("CIO{byte}.{bit}", "CIO{byte}.{bit}", "W{byte}.{bit}", "D{index}", "T{index}", "C{index}", "AI{index}", "AO{index}"),
            scan: (1, 100, 1), watchdog: (10, 10000, 100), di: 16, dout: 16, ai: 4, ao: 2, rawMax: 6000, workKb: 512, retKb: 64, timers: 2048, counters: 1024, hsc: 4, hscKhz: 100, pwm: 4, pwmHz: 100000, pid: 32, serial: 1, ethernet: 2),
        Build("omron-cj2m", "Omron", "SYSMAC CJ2M-CPU31", "CJ2M modular controller with EtherNet/IP and serial options.",
            new[] { "EtherNet/IP", "Modbus RTU", "Modbus TCP", "Host Link" }, new PlcAddressScheme("CIO{byte}.{bit}", "CIO{byte}.{bit}", "W{byte}.{bit}", "D{index}", "T{index}", "C{index}", "AI{index}", "AO{index}"),
            scan: (1, 200, 1), watchdog: (10, 10000, 100), di: 32, dout: 32, ai: 8, ao: 4, rawMax: 6000, workKb: 64, retKb: 16, timers: 1024, counters: 512, hsc: 4, hscKhz: 50, pwm: 2, pwmHz: 100000, pid: 8, serial: 2, ethernet: 1),
        Build("allen-bradley-compactlogix", "Rockwell Automation", "Allen-Bradley CompactLogix 5380", "CompactLogix 5380 with integrated EtherNet/IP and CIP motion.",
            new[] { "EtherNet/IP", "CIP", "Modbus TCP", "OPC UA" }, new PlcAddressScheme("I:0/{index}", "O:0/{index}", "B3:{byte}/{bit}", "N7:{index}", "T4:{index}", "C5:{index}", "I:1/{index}", "O:1/{index}"),
            scan: (1, 100, 10), watchdog: (100, 5000, 500), di: 16, dout: 16, ai: 4, ao: 2, rawMax: 32767, workKb: 1024, retKb: 128, timers: 512, counters: 256, hsc: 4, hscKhz: 100, pwm: 4, pwmHz: 100000, pid: 16, serial: 1, ethernet: 1),
        Build("allen-bradley-controllogix", "Rockwell Automation", "Allen-Bradley ControlLogix 5580", "High-capacity ControlLogix 5580 for large plants and motion.",
            new[] { "EtherNet/IP", "CIP", "Modbus TCP", "OPC UA" }, new PlcAddressScheme("I:0/{index}", "O:0/{index}", "B3:{byte}/{bit}", "N7:{index}", "T4:{index}", "C5:{index}", "I:1/{index}", "O:1/{index}"),
            scan: (1, 100, 10), watchdog: (100, 5000, 500), di: 64, dout: 64, ai: 16, ao: 8, rawMax: 32767, workKb: 4096, retKb: 512, timers: 2048, counters: 1024, hsc: 8, hscKhz: 100, pwm: 8, pwmHz: 100000, pid: 64, serial: 2, ethernet: 2),
        Build("schneider-modicon-m580", "Schneider Electric", "Modicon M580", "Ethernet-native PAC with Modbus TCP / EtherNet/IP and cyber-security services.",
            new[] { "Modbus TCP", "Modbus RTU", "EtherNet/IP", "OPC UA" }, new PlcAddressScheme("%I{byte}.{bit}", "%Q{byte}.{bit}", "%M{index}", "%MW{index}", "%TM{index}", "%C{index}", "%IW{index}", "%QW{index}"),
            scan: (1, 100, 10), watchdog: (100, 10000, 500), di: 32, dout: 32, ai: 8, ao: 4, rawMax: 10000, workKb: 1024, retKb: 128, timers: 1024, counters: 512, hsc: 4, hscKhz: 100, pwm: 4, pwmHz: 100000, pid: 32, serial: 2, ethernet: 3),
        Build("delta-dvp-es3", "Delta Electronics", "DVP-ES3", "Cost-effective DVP-ES3 with Modbus RTU / TCP and CANopen.",
            new[] { "Modbus RTU", "Modbus TCP", "CANopen" }, new PlcAddressScheme("X{index}", "Y{index}", "M{index}", "D{index}", "T{index}", "C{index}", "AI{index}", "AO{index}"),
            scan: (1, 200, 1), watchdog: (10, 10000, 100), di: 16, dout: 16, ai: 4, ao: 2, rawMax: 16000, workKb: 32, retKb: 8, timers: 256, counters: 256, hsc: 4, hscKhz: 100, pwm: 2, pwmHz: 100000, pid: 8, serial: 2, ethernet: 1),
        Build("panasonic-fp0r", "Panasonic", "FP0R-C32", "Compact FP0R controller with MEWTOCOL and Modbus RTU.",
            new[] { "MEWTOCOL", "Modbus RTU" }, new PlcAddressScheme("X{index}", "Y{index}", "R{index}", "DT{index}", "T{index}", "C{index}", "AI{index}", "AO{index}"),
            scan: (1, 200, 1), watchdog: (10, 10000, 100), di: 16, dout: 16, ai: 2, ao: 1, rawMax: 4000, workKb: 32, retKb: 8, timers: 256, counters: 256, hsc: 4, hscKhz: 100, pwm: 2, pwmHz: 100000, pid: 4, serial: 2, ethernet: 0),
        Build("beckhoff-cx5140", "Beckhoff", "CX5140 / TwinCAT 3", "Embedded PC / TwinCAT 3 soft PLC with EtherCAT and ADS.",
            new[] { "EtherCAT", "ADS", "OPC UA", "Modbus TCP", "Modbus RTU" }, new PlcAddressScheme("%IX{byte}.{bit}", "%QX{byte}.{bit}", "%MX{byte}.{bit}", "%MW{index}", "T{index}", "C{index}", "%IW{index}", "%QW{index}"),
            scan: (1, 50, 1), watchdog: (50, 10000, 200), di: 16, dout: 16, ai: 8, ao: 4, rawMax: 32767, workKb: 2048, retKb: 256, timers: 4096, counters: 2048, hsc: 8, hscKhz: 100, pwm: 8, pwmHz: 100000, pid: 64, serial: 2, ethernet: 2),
        Build("keyence-kv8000", "Keyence", "KV-8000", "High-speed KV-8000 controller with built-in EtherNet/IP, Modbus TCP and data memory.",
            new[] { "KV Studio", "EtherNet/IP", "Modbus TCP", "OPC UA" }, new PlcAddressScheme("R{index}", "R{index}", "MR{index}", "DM{index}", "T{index}", "C{index}", "AI{index}", "AO{index}"),
            scan: (1, 100, 1), watchdog: (10, 10000, 100), di: 16, dout: 16, ai: 4, ao: 2, rawMax: 32767, workKb: 256, retKb: 64, timers: 2048, counters: 1024, hsc: 8, hscKhz: 200, pwm: 4, pwmHz: 100000, pid: 32, serial: 2, ethernet: 2),
        Build("ls-xgk", "LS Electric", "XGK (XGK-CPUH)", "Korean XGK modular PLC with EtherNet/IP, Modbus TCP and high-speed motion I/O.",
            new[] { "EtherNet/IP", "Modbus TCP", "Modbus RTU", "OPC UA" }, new PlcAddressScheme("P{index}", "K{index}", "M{index}", "D{index}", "T{index}", "C{index}", "AI{index}", "AO{index}"),
            scan: (1, 200, 1), watchdog: (10, 10000, 100), di: 32, dout: 32, ai: 8, ao: 4, rawMax: 16000, workKb: 512, retKb: 128, timers: 2048, counters: 1024, hsc: 8, hscKhz: 100, pwm: 4, pwmHz: 100000, pid: 32, serial: 2, ethernet: 2),
        Build("inovance-am400", "Inovance", "AM400 (汇川)", "CODESYS-based AM400 medium PLC with EtherCAT, CANopen and Modbus TCP.",
            new[] { "EtherCAT", "Modbus TCP", "Modbus RTU", "CANopen", "OPC UA" }, new PlcAddressScheme("X{index}", "Y{index}", "M{index}", "D{index}", "T{index}", "C{index}", "AI{index}", "AO{index}"),
            scan: (1, 100, 4), watchdog: (10, 10000, 100), di: 32, dout: 32, ai: 8, ao: 4, rawMax: 16000, workKb: 512, retKb: 64, timers: 1024, counters: 1024, hsc: 6, hscKhz: 200, pwm: 4, pwmHz: 100000, pid: 32, serial: 2, ethernet: 2),
        Build("xinje-xd5e", "Xinje", "XD5E (信捷)", "Compact Chinese XD5E controller with Ethernet, Modbus TCP/RTU and pulse motion.",
            new[] { "Modbus TCP", "Modbus RTU", "Ethernet", "CANopen" }, new PlcAddressScheme("X{index}", "Y{index}", "M{index}", "D{index}", "T{index}", "C{index}", "AI{index}", "AO{index}"),
            scan: (1, 200, 1), watchdog: (10, 10000, 100), di: 16, dout: 16, ai: 4, ao: 2, rawMax: 16383, workKb: 64, retKb: 16, timers: 512, counters: 512, hsc: 4, hscKhz: 200, pwm: 4, pwmHz: 100000, pid: 16, serial: 2, ethernet: 1),
        Build("fatek-fbs", "Fatek", "FBs-24MC", "Fatek FBs series micro PLC with high-speed counters, pulse outputs and Modbus RTU/TCP.",
            new[] { "Modbus RTU", "Modbus TCP", "Fatek Protocol" }, new PlcAddressScheme("X{index}", "Y{index}", "M{index}", "D{index}", "T{index}", "C{index}", "AI{index}", "AO{index}"),
            scan: (1, 200, 1), watchdog: (10, 10000, 100), di: 16, dout: 16, ai: 4, ao: 2, rawMax: 16383, workKb: 32, retKb: 8, timers: 256, counters: 256, hsc: 4, hscKhz: 100, pwm: 2, pwmHz: 100000, pid: 8, serial: 2, ethernet: 1),
        Build("fuji-micrex-sx", "Fuji Electric", "MICREX-SX SPH", "MICREX-SX modular controller with SX-BUS, EtherNet/IP and Modbus TCP.",
            new[] { "EtherNet/IP", "Modbus TCP", "Modbus RTU", "OPC UA" }, new PlcAddressScheme("%IX{byte}.{bit}", "%QX{byte}.{bit}", "%MX{byte}.{bit}", "%MW{index}", "%TM{index}", "C{index}", "%IW{index}", "%QW{index}"),
            scan: (1, 100, 1), watchdog: (10, 10000, 100), di: 32, dout: 32, ai: 8, ao: 4, rawMax: 32000, workKb: 256, retKb: 64, timers: 2048, counters: 1024, hsc: 4, hscKhz: 100, pwm: 4, pwmHz: 100000, pid: 32, serial: 2, ethernet: 2),
        Build(FallbackProfileId, "Generic IEC 61131-3", "SoftPLC / IEC generic", "Vendor-neutral IEC 61131-3 profile used as fallback and for custom soft PLCs.",
            new[] { "IEC 61131-3", "Modbus TCP", "OPC UA" }, new PlcAddressScheme("IX{byte}.{bit}", "QX{byte}.{bit}", "MX{byte}.{bit}", "MW{index}", "T{index}", "C{index}", "AI{index}", "AO{index}"),
            scan: (1, 200, 10), watchdog: (50, 10000, 500), di: 32, dout: 32, ai: 8, ao: 4, rawMax: 27648, workKb: 512, retKb: 64, timers: 1024, counters: 512, hsc: 4, hscKhz: 100, pwm: 4, pwmHz: 100000, pid: 16, serial: 1, ethernet: 1)
    };

    private static PlcVendorProfile Build(string id, string vendor, string family, string description, string[] protocols,
        PlcAddressScheme scheme, (double Min, double Max, double Default) scan, (double Min, double Max, double Default) watchdog,
        int di, int dout, int ai, int ao, double rawMax, int workKb, int retKb, int timers, int counters, int hsc, double hscKhz,
        int pwm, double pwmHz, int pid, int serial, int ethernet)
    {
        var parameters = new List<PlcParameterSpec>
        {
            Number("scanCycleMs", "Scan cycle", "Scan", "ms", scan.Min, scan.Max, scan.Default, "Main task scan period."),
            Number("watchdogMs", "Watchdog timeout", "Scan", "ms", watchdog.Min, watchdog.Max, watchdog.Default, "Cycle watchdog timeout before a fault is raised."),
            Number("digitalInputs", "Digital inputs", "Digital IO", "ch", 0, 4096, di, "On-board / configured digital input channels."),
            Number("digitalOutputs", "Digital outputs", "Digital IO", "ch", 0, 4096, dout, "On-board / configured digital output channels."),
            Number("analogInputs", "Analog inputs", "Analog IO", "ch", 0, 512, ai, "Analog input channels."),
            Number("analogOutputs", "Analog outputs", "Analog IO", "ch", 0, 512, ao, "Analog output channels."),
            Number("analogRawMax", "Analog raw full scale", "Analog IO", "counts", 100, 65535, rawMax, "Raw ADC / DAC full-scale value for 100% of the analog range."),
            Number("workMemoryKb", "Work memory", "Memory", "KB", 1, 65536, workKb, "Program / data work memory size."),
            Number("retentiveMemoryKb", "Retentive memory", "Memory", "KB", 0, 65536, retKb, "Retentive memory size."),
            Number("timerCount", "Timers", "Timers", "instances", 1, 8192, timers, "Available timer instances."),
            Number("counterCount", "Counters", "Counters", "instances", 1, 8192, counters, "Available counter instances."),
            Number("highSpeedCounters", "High-speed counters", "Motion", "ch", 0, 64, hsc, "High-speed counter channels."),
            Number("hscMaxFrequencyKhz", "HSC max frequency", "Motion", "kHz", 1, 5000, hscKhz, "Maximum high-speed counter input frequency."),
            Number("pwmChannels", "PWM channels", "Motion", "ch", 0, 64, pwm, "PWM output channels."),
            Number("pwmMaxFrequencyHz", "PWM max frequency", "Motion", "Hz", 1, 1_000_000, pwmHz, "Maximum PWM output frequency."),
            Number("pidLoops", "PID loops", "Control", "loops", 0, 1024, pid, "Available PID control loops."),
            Number("serialPorts", "Serial ports", "Communication", "ports", 0, 16, serial, "RS-232 / RS-485 ports."),
            Number("ethernetPorts", "Ethernet ports", "Communication", "ports", 0, 16, ethernet, "Ethernet interfaces.")
        };
        return new PlcVendorProfile(id, vendor, family, description, protocols.ToList(), scheme, parameters, "builtin");
    }

    private static PlcParameterSpec Number(string key, string label, string category, string unit, double min, double max, double value, string description)
        => new(key, label, category, unit, min, max, value, description);
}

/// <summary>Thread-safe registry of built-in and AI/custom PLC vendor profiles.</summary>
public sealed class PlcProfileRegistry
{
    private static readonly Regex IdPattern = new("^[a-zA-Z0-9][a-zA-Z0-9_.-]{0,63}$", RegexOptions.Compiled);
    private static readonly Regex KeyPattern = new("^[a-zA-Z_][a-zA-Z0-9_]{0,63}$", RegexOptions.Compiled);

    private readonly object _sync = new();
    private readonly Dictionary<string, PlcVendorProfile> _profiles = new(StringComparer.OrdinalIgnoreCase);

    public event Action? Changed;

    public PlcProfileRegistry()
    {
        foreach (PlcVendorProfile profile in PlcVendorCatalog.CreateBuiltins())
            _profiles[profile.Id] = profile;
    }

    /// <summary>All profiles (built-in first in catalog order, then custom profiles sorted by id).</summary>
    public IReadOnlyList<PlcVendorProfile> All
    {
        get
        {
            lock (_sync)
            {
                return _profiles.Values
                    .OrderBy(p => string.Equals(p.Source, "builtin", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .ThenBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }
    }

    public bool TryGet(string? id, out PlcVendorProfile profile)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            profile = null!;
            return false;
        }
        lock (_sync)
            return _profiles.TryGetValue(id.Trim(), out profile!);
    }

    public PlcVendorProfile GetOrDefault(string? id)
    {
        if (TryGet(id, out PlcVendorProfile profile))
            return profile;
        TryGet(PlcVendorCatalog.FallbackProfileId, out PlcVendorProfile fallback);
        return fallback;
    }

    /// <summary>Validates and registers a custom / AI-generated profile. Built-in ids cannot be replaced.</summary>
    public bool TryRegister(PlcVendorProfile? profile, string source, out IReadOnlyList<string> errors)
    {
        List<string> problems = Validate(profile);
        if (problems.Count > 0)
        {
            errors = problems;
            return false;
        }
        PlcVendorProfile normalized = profile! with
        {
            Id = profile.Id.Trim(),
            Source = string.IsNullOrWhiteSpace(source) ? "custom" : source,
            Protocols = profile.Protocols?.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? new List<string>()
        };
        lock (_sync)
        {
            if (_profiles.TryGetValue(normalized.Id, out PlcVendorProfile? existing)
                && string.Equals(existing.Source, "builtin", StringComparison.OrdinalIgnoreCase))
            {
                errors = new[] { $"profile.id: '{normalized.Id}' is a built-in profile and cannot be replaced." };
                return false;
            }
            _profiles[normalized.Id] = normalized;
        }
        errors = Array.Empty<string>();
        Changed?.Invoke();
        return true;
    }

    public static List<string> Validate(PlcVendorProfile? profile)
    {
        var errors = new List<string>();
        if (profile == null)
        {
            errors.Add("profile: must not be null.");
            return errors;
        }
        if (string.IsNullOrWhiteSpace(profile.Id) || !IdPattern.IsMatch(profile.Id.Trim()))
            errors.Add("profile.id: must match ^[a-zA-Z0-9][a-zA-Z0-9_.-]{0,63}$.");
        if (string.IsNullOrWhiteSpace(profile.Vendor))
            errors.Add("profile.vendor: must not be blank.");
        if (string.IsNullOrWhiteSpace(profile.Family))
            errors.Add("profile.family: must not be blank.");
        PlcAddressScheme? scheme = profile.Addressing;
        if (scheme == null)
        {
            errors.Add("profile.addressing: must not be null.");
        }
        else
        {
            string?[] templates =
            {
                scheme.InputBit, scheme.OutputBit, scheme.MemoryBit, scheme.Register, scheme.Timer, scheme.Counter,
                scheme.AnalogInput, scheme.AnalogOutput
            };
            string[] names = { "inputBit", "outputBit", "memoryBit", "register", "timer", "counter", "analogInput", "analogOutput" };
            for (int i = 0; i < templates.Length; i++)
            {
                if (string.IsNullOrWhiteSpace(templates[i]))
                    errors.Add($"profile.addressing.{names[i]}: must not be blank.");
            }
        }
        if (profile.Protocols == null || profile.Protocols.Count == 0)
            errors.Add("profile.protocols: must contain at least one protocol.");
        if (profile.Parameters == null || profile.Parameters.Count == 0)
        {
            errors.Add("profile.parameters: must contain at least one parameter.");
        }
        else if (profile.Parameters.Count > 64)
        {
            errors.Add("profile.parameters: must contain at most 64 parameters.");
        }
        else
        {
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < profile.Parameters.Count; i++)
            {
                PlcParameterSpec? p = profile.Parameters[i];
                string path = $"profile.parameters[{i}]";
                if (p == null)
                {
                    errors.Add(path + ": must not be null.");
                    continue;
                }
                if (string.IsNullOrWhiteSpace(p.Key) || !KeyPattern.IsMatch(p.Key))
                    errors.Add(path + ".key: must match ^[a-zA-Z_][a-zA-Z0-9_]{0,63}$.");
                else if (!keys.Add(p.Key))
                    errors.Add(path + ".key: duplicate parameter key '" + p.Key + "'.");
                if (p.Min.HasValue && p.Max.HasValue && p.Min.Value > p.Max.Value)
                    errors.Add(path + ": min must be <= max.");
                if (p.Default.HasValue && ((p.Min.HasValue && p.Default.Value < p.Min.Value) || (p.Max.HasValue && p.Default.Value > p.Max.Value)))
                    errors.Add(path + ": default must be within min..max.");
            }
        }
        return errors;
    }
}
