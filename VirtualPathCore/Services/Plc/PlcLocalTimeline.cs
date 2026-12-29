using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using VirtualPathCore.Models.Plc;

namespace VirtualPathCore.Services.Plc;

/// <summary>Discrete PLC bit and register state reconstructed at one simulation instant.</summary>
public sealed class PlcLocalState
{
    private readonly Dictionary<string, bool> _bits;
    private readonly Dictionary<string, int> _registers;

    public double TimeMs { get; }

    public PlcLocalState(double timeMs, Dictionary<string, bool> bits, Dictionary<string, int> registers)
    {
        TimeMs = timeMs;
        _bits = bits ?? new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        _registers = registers ?? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyDictionary<string, bool> Bits => _bits;
    public IReadOnlyDictionary<string, int> Registers => _registers;

    public bool Bit(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
            return false;
        return _bits.TryGetValue(Normalize(address), out bool value) && value;
    }

    public int Register(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
            return 0;
        return _registers.TryGetValue(Normalize(address), out int value) ? value : 0;
    }

    public static string Normalize(string address) => address.Trim().ToUpperInvariant();

    public static PlcLocalState Empty(double timeMs = 0) =>
        new(timeMs, new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase));
}

/// <summary>Conversion helpers for trace values (typed in-process objects or JSON-deserialized elements).</summary>
public static class PlcTraceValue
{
    public static bool TryBool(object? value, out bool result)
    {
        switch (value)
        {
            case bool b:
                result = b;
                return true;
            case JsonElement element:
                if (element.ValueKind == JsonValueKind.True) { result = true; return true; }
                if (element.ValueKind == JsonValueKind.False) { result = false; return true; }
                if (element.ValueKind == JsonValueKind.String && bool.TryParse(element.GetString(), out bool parsed)) { result = parsed; return true; }
                break;
            case string text when bool.TryParse(text, out bool parsedText):
                result = parsedText;
                return true;
        }
        result = false;
        return false;
    }

    public static bool TryInt(object? value, out int result)
    {
        switch (value)
        {
            case int i:
                result = i;
                return true;
            case long l when l is >= int.MinValue and <= int.MaxValue:
                result = (int)l;
                return true;
            case double d when !double.IsNaN(d) && !double.IsInfinity(d):
                result = (int)Math.Round(d);
                return true;
            case float f when !float.IsNaN(f) && !float.IsInfinity(f):
                result = (int)Math.Round(f);
                return true;
            case JsonElement element:
                if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out int intValue)) { result = intValue; return true; }
                if (element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out double dblValue)) { result = (int)Math.Round(dblValue); return true; }
                if (element.ValueKind == JsonValueKind.String && int.TryParse(element.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)) { result = parsed; return true; }
                break;
            case string text when int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedText):
                result = parsedText;
                return true;
        }
        result = 0;
        return false;
    }
}

/// <summary>
/// Replays a <see cref="PlcLocalResult"/> trace as instant-addressable PLC state. It is UI-free and deterministic:
/// every bit starts OFF and every register starts at 0, then change events up to the requested time are applied.
/// Used by the generated 3D model presenter and by tests.
/// </summary>
public sealed class PlcLocalTimeline
{
    private readonly List<PlcLocalTraceEvent> _events;

    public PlcLocalTimeline(PlcLocalResult? result)
    {
        Result = result;
        _events = (result?.Trace ?? new List<PlcLocalTraceEvent>())
            .Where(e => e != null && !string.IsNullOrWhiteSpace(e.Address) && !double.IsNaN(e.TMs))
            .OrderBy(e => e.TMs)
            .ToList();
        DurationMs = Math.Max(0, result?.DurationMs ?? 0);
        if (_events.Count > 0)
            DurationMs = Math.Max(DurationMs, _events.Max(e => (double)e.TMs));
    }

    public PlcLocalResult? Result { get; }
    public double DurationMs { get; }
    public IReadOnlyList<PlcLocalTraceEvent> Events => _events;
    public int EventCount => _events.Count;

    /// <summary>Builds the complete PLC state at <paramref name="timeMs"/> by applying trace events up to that time.</summary>
    public PlcLocalState StateAt(double timeMs)
    {
        var bits = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var registers = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        double limit = double.IsNaN(timeMs) || double.IsInfinity(timeMs) ? 0 : Math.Max(0, timeMs);
        foreach (PlcLocalTraceEvent ev in _events)
        {
            if (ev.TMs > limit)
                break;
            string address = PlcLocalState.Normalize(ev.Address);
            string kind = (ev.Kind ?? "").Trim().ToUpperInvariant();
            if (kind == "REGISTER")
            {
                if (PlcTraceValue.TryInt(ev.Value, out int registerValue))
                    registers[address] = registerValue;
            }
            else if (kind is "INPUT" or "OUTPUT" or "MEMORY" or "BIT" or "COIL")
            {
                if (PlcTraceValue.TryBool(ev.Value, out bool bitValue))
                    bits[address] = bitValue;
            }
        }
        // Pin the final maps only when the trace is missing (hand-authored result fixtures): for a normal simulator
        // run every change is traced from OFF / 0, so replaying events is complete.
        if (_events.Count == 0 && Result != null)
        {
            foreach (KeyValuePair<string, bool> pair in Result.Inputs)
                bits[PlcLocalState.Normalize(pair.Key)] = pair.Value;
            foreach (KeyValuePair<string, bool> pair in Result.Outputs)
                bits[PlcLocalState.Normalize(pair.Key)] = pair.Value;
            foreach (KeyValuePair<string, bool> pair in Result.MemoryBits)
                bits[PlcLocalState.Normalize(pair.Key)] = pair.Value;
            foreach (KeyValuePair<string, int> pair in Result.Registers)
                registers[PlcLocalState.Normalize(pair.Key)] = pair.Value;
        }
        return new PlcLocalState(limit, bits, registers);
    }

    /// <summary>All output addresses that ever change in this trace (canonical, sorted).</summary>
    public IReadOnlyList<string> OutputAddresses => _events
        .Where(e => string.Equals(e.Kind, "OUTPUT", StringComparison.OrdinalIgnoreCase))
        .Select(e => e.Address)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .OrderBy(a => a, StringComparer.Ordinal)
        .ToList();

    /// <summary>All register addresses that ever change in this trace (canonical, sorted).</summary>
    public IReadOnlyList<string> RegisterAddresses => _events
        .Where(e => string.Equals(e.Kind, "REGISTER", StringComparison.OrdinalIgnoreCase))
        .Select(e => e.Address)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .OrderBy(a => a, StringComparer.Ordinal)
        .ToList();
}
