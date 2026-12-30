using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Silk.NET.Maths;
using VirtualPathCore.Models.Plc;

namespace VirtualPathCore.Services.Plc;

/// <summary>
/// Sanitizes an AI- or user-generated <see cref="PlcModelSpec"/> before it reaches the 3D scene builder. Invalid
/// values are repaired to safe defaults (and reported as warnings) instead of aborting the whole model, so a
/// partially malformed AI answer still renders a usable cell.
/// </summary>
public static class PlcModelSpecNormalizer
{
    public const int MaxNodes = 260;
    public const string DefaultColorHex = "#7C8794";
    public const int DefaultMaxWarnings = 24;

    public static readonly IReadOnlyList<string> SupportedShapes = new[]
    {
        "box", "cylinder", "sphere", "cone", "torus", "prism", "tube",
        "screen", "vent", "gear", "hose", "frame", "pallet", "button"
    };

    public static readonly IReadOnlyList<string> SupportedBindModes = new[]
    {
        "emissive", "visible", "spin"
    };

    private static readonly Dictionary<string, string> ShapeAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["cube"] = "box",
        ["plate"] = "box",
        ["panel"] = "box",
        ["plane"] = "box",
        ["disc"] = "cylinder",
        ["disk"] = "cylinder",
        ["barrel"] = "cylinder",
        ["ring"] = "torus",
        ["pyramid"] = "cone",
        ["polygon"] = "prism",
        ["hex"] = "prism",
        ["pipe"] = "tube",
        ["hollow"] = "tube",
        ["monitor"] = "screen",
        ["display"] = "screen",
        ["lcd"] = "screen",
        ["hmi"] = "screen",
        ["louver"] = "vent",
        ["louvre"] = "vent",
        ["grille"] = "vent",
        ["cog"] = "gear",
        ["cable"] = "hose",
        ["wire"] = "hose",
        ["rack"] = "frame",
        ["cage"] = "frame",
        ["cabletray"] = "frame",
        ["skid"] = "pallet"
    };

    private static readonly Regex BitPattern = new("^([IQM])([0-9]{1,4})$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex RegisterPattern = new("^D([0-9]{1,4})$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex ColorPattern = new("^#?([0-9a-fA-F]{6}|[0-9a-fA-F]{8})$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex IdPattern = new("[^a-zA-Z0-9_.-]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Dictionary<string, (float X, float Y, float Z)> DefaultSizes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["box"] = (0.5f, 0.5f, 0.5f),
        ["cylinder"] = (0.4f, 0.6f, 0.4f),
        ["sphere"] = (0.4f, 0.4f, 0.4f),
        ["cone"] = (0.4f, 0.6f, 0.4f),
        ["torus"] = (0.8f, 0.24f, 0.8f),
        ["prism"] = (0.5f, 0.5f, 0.5f),
        ["tube"] = (0.4f, 0.5f, 0.4f),
        ["screen"] = (0.5f, 0.36f, 0.04f),
        ["vent"] = (0.42f, 0.22f, 0.03f),
        ["gear"] = (0.4f, 0.08f, 0.4f),
        ["hose"] = (0.6f, 0.26f, 0.05f),
        ["frame"] = (0.6f, 0.42f, 0.6f),
        ["pallet"] = (0.9f, 0.14f, 0.7f),
        ["button"] = (0.09f, 0.09f, 0.04f)
    };

    public static PlcModelSpec Normalize(PlcModelSpec? spec) => Normalize(spec, out _);

    public static PlcModelSpec Normalize(PlcModelSpec? spec, out IReadOnlyList<string> warnings)
    {
        var warn = new List<string>();
        if (spec == null)
        {
            warnings = warn;
            return new PlcModelSpec("Empty Stage", null, new List<PlcModelNode>(), null);
        }

        var nodes = new List<PlcModelNode>();
        var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<PlcModelNode>? rawNodes = spec.Nodes;
        if (rawNodes == null)
        {
            AddWarning(warn, "model.nodes: missing; the stage will be empty.");
        }
        else
        {
            if (rawNodes.Count > MaxNodes)
                AddWarning(warn, $"model.nodes: {rawNodes.Count} nodes supplied; only the first {MaxNodes} are kept.");
            for (int i = 0; i < rawNodes.Count && nodes.Count < MaxNodes; i++)
            {
                PlcModelNode? raw = rawNodes[i];
                if (raw == null)
                {
                    AddWarning(warn, $"model.nodes[{i}]: null node skipped.");
                    continue;
                }
                nodes.Add(NormalizeNode(raw, i, usedIds, warn));
            }
        }

        string name = string.IsNullOrWhiteSpace(spec.Name) ? "AI Generated Cell" : spec.Name.Trim();
        if (name.Length > 120) name = name[..120];
        string? description = string.IsNullOrWhiteSpace(spec.Description) ? null : spec.Description.Trim();
        if (description is { Length: > 800 }) description = description[..800];

        warnings = warn;
        return new PlcModelSpec(name, description, nodes, NormalizeCamera(spec.Camera, warn));
    }

    private static PlcModelNode NormalizeNode(PlcModelNode raw, int index, HashSet<string> usedIds, List<string> warn)
    {
        string path = $"model.nodes[{index}]";
        string id = NormalizeId(raw.Id, index, usedIds, warn, path);
        string displayName = string.IsNullOrWhiteSpace(raw.Name) ? id : raw.Name.Trim();
        if (displayName.Length > 120) displayName = displayName[..120];

        string rawShape = string.IsNullOrWhiteSpace(raw.Shape) ? "box" : raw.Shape.Trim().ToLowerInvariant();
        string shape = ShapeAliases.TryGetValue(rawShape, out string? alias) ? alias : rawShape;
        if (!DefaultSizes.ContainsKey(shape))
        {
            AddWarning(warn, $"{path}.shape: unsupported shape '{rawShape}', using 'box'.");
            shape = "box";
        }

        double[] position = NormalizeVector(raw.Position, path + ".position", 0.0, 0.0, 0.0, -25.0, 25.0, warn);
        (float dx, float dy, float dz) = DefaultSizes[shape];
        double[] size = NormalizeVector(raw.Size, path + ".size", dx, dy, dz, 0.004, 12.0, warn, roundToDefaultWhenZero: true);
        double[] rotation = NormalizeVector(raw.Rotation, path + ".rotation", 0.0, 0.0, 0.0, -720.0, 720.0, warn);

        string color = CleanColor(raw.Color) ?? DefaultColorHex;
        float metallic = ClampFinite(raw.Metallic, 0.25f, 0f, 1f);
        float roughness = ClampFinite(raw.Roughness, 0.55f, 0f, 1f);
        float emissive = ClampFinite(raw.Emissive, 0f, 0f, 6f);
        string? detail = NormalizeDetail(raw.Detail);
        string? bindBit = NormalizeBit(raw.BindBit, path + ".bindBit", warn);
        string? bindRegister = NormalizeRegister(raw.BindRegister, path + ".bindRegister", warn);
        double? spin = NormalizeSpin(raw.SpinDegreesPerUnit, path + ".spinDegreesPerUnit", warn);
        double? emissiveOn = NormalizeEmissiveOn(raw.EmissiveWhenOn, path + ".emissiveWhenOn", warn);
        string? bindMode = NormalizeBindMode(raw.BindMode, bindBit != null || bindRegister != null, path + ".bindMode", warn);
        int sides = raw.Sides is int s && s is >= 3 and <= 16 ? s : 6;
        if (raw.Sides is int bad && (bad < 3 || bad > 16) && string.Equals(shape, "prism", StringComparison.Ordinal))
            AddWarning(warn, $"{path}.sides: must be in 3..16, using 6.");

        return new PlcModelNode(
            Id: id,
            Name: displayName,
            Shape: shape,
            Position: position,
            Size: size,
            Rotation: rotation,
            Color: color,
            Metallic: metallic,
            Roughness: roughness,
            Emissive: emissive,
            Detail: detail,
            Visible: raw.Visible ?? true,
            BindBit: bindBit,
            BindRegister: bindRegister,
            SpinDegreesPerUnit: spin,
            EmissiveWhenOn: emissiveOn,
            Sides: sides,
            BindMode: bindMode);
    }

    private static string NormalizeId(string? raw, int index, HashSet<string> usedIds, List<string> warn, string path)
    {
        string id = string.IsNullOrWhiteSpace(raw) ? $"node-{index + 1}" : IdPattern.Replace(raw.Trim(), "-").Trim('-', '.');
        if (id.Length == 0) id = $"node-{index + 1}";
        if (id.Length > 64) id = id[..64];
        string candidate = id;
        int suffix = 2;
        while (!usedIds.Add(candidate))
        {
            candidate = $"{id}-{suffix++}";
            if (suffix == 3)
                AddWarning(warn, $"{path}.id: duplicate node ids were made unique.");
        }
        return candidate;
    }

    private static PlcModelCamera? NormalizeCamera(PlcModelCamera? camera, List<string> warn)
    {
        if (camera == null) return null;
        double[]? target = null;
        if (camera.Target is { Length: >= 3 })
            target = NormalizeVector(camera.Target, "model.camera.target", 0.0, 0.5, 0.0, -25.0, 25.0, warn);
        double? distance = null;
        if (camera.Distance is double d && IsFinite(d))
            distance = Math.Clamp(d, 2.5, 30.0);
        else if (camera.Distance != null)
            AddWarning(warn, "model.camera.distance: must be finite; auto-framing is used.");
        double? pitch = null;
        if (camera.PitchDegrees is double p && IsFinite(p))
            pitch = Math.Clamp(p, -85.0, 85.0);
        double? yaw = null;
        if (camera.YawDegrees is double y && IsFinite(y))
            yaw = Math.Clamp(y, -720.0, 720.0);
        return new PlcModelCamera(target, distance, pitch, yaw);
    }

    private static double[] NormalizeVector(double[]? raw, string path, double defaultX, double defaultY, double defaultZ,
        double min, double max, List<string> warn, bool roundToDefaultWhenZero = false)
    {
        if (raw == null || raw.Length < 3)
        {
            if (raw != null)
                AddWarning(warn, $"{path}: expected [x, y, z]; defaults were used.");
            return new[] { defaultX, defaultY, defaultZ };
        }
        double[] defaults = { defaultX, defaultY, defaultZ };
        var result = new double[3];
        for (int i = 0; i < 3; i++)
        {
            double value = raw[i];
            if (!IsFinite(value))
            {
                AddWarning(warn, $"{path}[{i}]: must be finite; default used.");
                result[i] = defaults[i];
                continue;
            }
            if (roundToDefaultWhenZero && Math.Abs(value) < 1e-9)
            {
                result[i] = defaults[i];
                continue;
            }
            double clamped = Math.Clamp(value, min, max);
            if (Math.Abs(clamped - value) > 1e-4)
                AddWarning(warn, $"{path}[{i}]: {value.ToString("0.###", CultureInfo.InvariantCulture)} clamped to {clamped.ToString("0.###", CultureInfo.InvariantCulture)}.");
            result[i] = clamped;
        }
        return result;
    }

    private static string? CleanColor(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim();
        if (ColorPattern.IsMatch(s))
        {
            string hex = s.TrimStart('#');
            if (hex.Length == 8) hex = hex.Substring(2); // ignore alpha, keep RGB
            return "#" + hex.ToUpperInvariant();
        }
        return NamedColors.TryGetValue(s, out string? named) ? named : null;
    }

    private static readonly Dictionary<string, string> NamedColors = new(StringComparer.OrdinalIgnoreCase)
    {
        ["red"] = "#EF4444", ["green"] = "#22C55E", ["blue"] = "#3B82F6", ["yellow"] = "#EAB308",
        ["orange"] = "#F97316", ["amber"] = "#F59E0B", ["white"] = "#F8FAFC", ["black"] = "#111827",
        ["gray"] = "#6B7280", ["grey"] = "#6B7280", ["silver"] = "#CBD5E1", ["cyan"] = "#06B6D4",
        ["teal"] = "#14B8A6", ["purple"] = "#8B5CF6", ["pink"] = "#EC4899", ["brown"] = "#92400E"
    };

    public static bool TryParseColor(string? raw, out Vector4D<float> color)
    {
        string? hex = CleanColor(raw);
        if (hex == null)
        {
            color = new Vector4D<float>(0.486f, 0.529f, 0.580f, 1f);
            return false;
        }
        int r = int.Parse(hex.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        int g = int.Parse(hex.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        int b = int.Parse(hex.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        color = new Vector4D<float>(r / 255f, g / 255f, b / 255f, 1f);
        return true;
    }

    private static string? NormalizeDetail(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string key = raw.Trim().Replace("_", "").Replace("-", "").Replace(" ", "").ToLowerInvariant();
        return key switch
        {
            "brushedmetal" or "metal" => "brushedmetal",
            "paintedmetal" or "painted" => "paintedmetal",
            "concrete" => "concrete",
            "cardboard" or "carton" => "cardboard",
            "wood" => "wood",
            "rubber" => "rubber",
            "screen" => "screen",
            "epoxyfloor" or "epoxy" => "epoxyfloor",
            "windowglass" or "glass" => "windowglass",
            "none" => null,
            _ => null
        };
    }

    private static string? NormalizeBit(string? raw, string path, List<string> warn)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim().ToUpperInvariant();
        Match match = BitPattern.Match(s);
        if (!match.Success)
        {
            AddWarning(warn, $"{path}: invalid bit address '{raw}' (expected I0, Q0 or M0); binding ignored.");
            return null;
        }
        int max = match.Groups[1].Value switch { "I" => 255, "Q" => 255, _ => 4095 };
        if (!int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int index) || index > max)
        {
            AddWarning(warn, $"{path}: bit index out of range in '{raw}'; binding ignored.");
            return null;
        }
        return match.Groups[1].Value + index.ToString(CultureInfo.InvariantCulture);
    }

    private static string? NormalizeRegister(string? raw, string path, List<string> warn)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim().ToUpperInvariant();
        Match match = RegisterPattern.Match(s);
        if (!match.Success || !int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int index) || index > 1023)
        {
            AddWarning(warn, $"{path}: invalid register address '{raw}' (expected D0..D1023); binding ignored.");
            return null;
        }
        return "D" + index.ToString(CultureInfo.InvariantCulture);
    }

    private static string? NormalizeBindMode(string? raw, bool hasBinding, string path, List<string> warn)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string mode = raw.Trim().ToLowerInvariant();
        if (!SupportedBindModes.Contains(mode))
        {
            AddWarning(warn, $"{path}: unsupported bind mode '{raw}' (emissive, visible, spin); default is used.");
            return null;
        }
        if (!hasBinding)
        {
            AddWarning(warn, $"{path}: bind mode '{mode}' ignored because the node has no bindBit or bindRegister.");
            return null;
        }
        return mode;
    }

    private static double? NormalizeSpin(double? raw, string path, List<string> warn)
    {
        if (raw == null) return null;
        if (!IsFinite(raw.Value))
        {
            AddWarning(warn, $"{path}: must be finite; ignored.");
            return null;
        }
        return Math.Clamp(raw.Value, -36000.0, 36000.0);
    }

    private static double? NormalizeEmissiveOn(double? raw, string path, List<string> warn)
    {
        if (raw == null) return null;
        if (!IsFinite(raw.Value))
        {
            AddWarning(warn, $"{path}: must be finite; ignored.");
            return null;
        }
        return Math.Clamp(raw.Value, 0.0, 6.0);
    }

    private static float ClampFinite(double? value, float fallback, float min, float max)
    {
        if (value == null || !IsFinite(value.Value)) return fallback;
        return (float)Math.Clamp(value.Value, min, max);
    }

    private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

    private static void AddWarning(List<string> warn, string message)
    {
        if (warn.Count < DefaultMaxWarnings)
            warn.Add(message);
        else if (warn.Count == DefaultMaxWarnings)
            warn.Add("... additional model warnings were suppressed.");
    }
}
