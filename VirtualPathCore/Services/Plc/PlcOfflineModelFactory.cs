using System;
using System.Collections.Generic;
using System.Linq;
using VirtualPathCore.Models.Plc;

namespace VirtualPathCore.Services.Plc;

/// <summary>
/// Composes detailed procedural offline-demo models for the AI PLC studio. Everything is generated dynamically from
/// the parsed request and vendor profile: there is no catalog of pre-authored scenes; helper builders assemble
/// machines from many small parts (frames, fasteners, hoses, vents, buttons, screens, pipes, cabinets, lamps).
/// </summary>
internal static class PlcOfflineModelFactory
{
    private const string Painted = "paintedmetal";
    private const string Brushed = "brushedmetal";
    private const string RubberDetail = "rubber";
    private const string ScreenDetail = "screen";
    private const string CardboardDetail = "cardboard";
    private const string WoodDetail = "wood";

    // =================================================================================================================
    //  Sorting conveyor cell
    // =================================================================================================================

    public static PlcModelSpec BuildConveyorModel(PlcVendorProfile profile, bool chinese)
    {
        var nodes = new List<PlcModelNode>();
        AddControlCabinet(nodes, "cabinet", -2.44, -0.82, 1.02, 1.68, 0.62, "#5B6978",
            new (string, string, string?)[]
            {
                ("run", "#22C55E", "Q0"), ("cycle", "#38BDF8", "Q6"), ("batch", "#F59E0B", "Q5")
            });
        AddSignalTower(nodes, "stack", -2.75, 1.71, -0.86,
            new (string Color, string BindBit)[] { ("#22C55E", "Q0"), ("#F59E0B", "Q6"), ("#EF4444", "Q5") });
        AddRollerConveyor(nodes, "conveyor", 0.30, 0.0, 3.46, 0.96, "Q1");
        AddPusherCylinder(nodes, "pusher", -0.35, 0.68, "Q2");
        AddVisionStation(nodes, "vision", 0.95, 0.06, "Q3");
        AddCarton(nodes, "carton-a", -0.64, 0.56, 0.0, 0.36, 0.25, 0.31);
        AddCarton(nodes, "carton-b", 1.58, 0.56, 0.03, 0.34, 0.24, 0.30);
        AddLightCurtain(nodes, "curtain", -1.86, 2.34, 0.66);
        // Flexible hose/cable runs around the cabinet and along the bench.
        nodes.Add(N("cabinet-hose", "hose", -1.90, 0.13, -0.78, 0.86, 0.22, 0.055, "#0F172A", 0.05, 0.72, 0, RubberDetail));
        nodes.Add(N("pusher-hose", "hose", -0.91, 0.84, -0.74, 0.52, 0.24, 0.05, "#1D4ED8", 0.1, 0.45, 0, RubberDetail, new[] { 0.0, 0.0, 180.0 }));
        string name = chinese ? $"AI 分拣输送单元模型 ({profile.Family})" : $"AI Sorting Cell Model ({profile.Family})";
        return new PlcModelSpec(name,
            "Detailed multi-part sorting cell generated from the AI scenario; Q0/Q1/Q2/Q3/Q4/Q5/Q6 and I4 drive live nodes.",
            nodes, new PlcModelCamera(new[] { 0.0, 0.68, -0.05 }, 8.4, -18, -145));
    }

    // =================================================================================================================
    //  Tank / pump PID process cell
    // =================================================================================================================

    public static PlcModelSpec BuildProcessModel(PlcVendorProfile profile, bool chinese)
    {
        var nodes = new List<PlcModelNode>();
        AddControlCabinet(nodes, "cabinet", -2.42, -0.72, 1.02, 1.68, 0.62, "#5B6978",
            new (string, string, string?)[]
            {
                ("run", "#22C55E", "Q0"), ("valve", "#38BDF8", "Q1"), ("alarm", "#EF4444", "Q2"), ("high", "#F59E0B", "Q3")
            });
        AddSignalTower(nodes, "stack", -2.73, 1.71, -0.76,
            new (string Color, string BindBit)[] { ("#22C55E", "Q0"), ("#EF4444", "Q2"), ("#F59E0B", "Q3") });
        AddProcessTank(nodes, "tank");
        AddProcessPipingAndPump(nodes, "process");
        nodes.Add(N("cabinet-hose", "hose", -1.88, 0.13, -0.70, 0.86, 0.22, 0.055, "#0F172A", 0.05, 0.72, 0, RubberDetail));
        string name = chinese ? $"AI 液位过程控制模型 ({profile.Family})" : $"AI Tank Process Model ({profile.Family})";
        return new PlcModelSpec(name,
            "Detailed process cell generated from the AI scenario; D0 register drives pump rotation and Q0/Q1/Q2/Q3 animate live valves, lamps and alarms.",
            nodes, new PlcModelCamera(new[] { 0.05, 0.95, 0.0 }, 8.8, -17, -145));
    }

    // =================================================================================================================
    //  Traffic light street diorama
    // =================================================================================================================

    public static PlcModelSpec BuildTrafficModel(PlcVendorProfile profile, bool chinese)
    {
        var nodes = new List<PlcModelNode>();
        AddTrafficRoad(nodes, "road");
        AddTrafficSignalHead(nodes, "signal", -0.25, -0.78);
        AddPedestrianSignal(nodes, "pedestrian", 1.42, -0.78);
        AddControlCabinet(nodes, "cabinet", -2.56, -0.62, 0.74, 1.34, 0.46, "#5B6978",
            new (string, string, string?)[] { ("run", "#22C55E", "Q0"), ("phase", "#38BDF8", "Q1") }, includeButtons: false);
        AddCar(nodes, "car", -1.18, 0.54);
        AddTrafficCone(nodes, "cone-a", -1.92, 0.98);
        AddTrafficCone(nodes, "cone-b", 2.02, 0.96);
        AddTrafficCone(nodes, "cone-c", 2.06, -0.98);
        string name = chinese ? $"AI 红绿灯三维模型 ({profile.Family})" : $"AI Traffic Signal Model ({profile.Family})";
        return new PlcModelSpec(name,
            "Detailed street diorama generated from the AI scenario; Q1/Q2/Q3 cycle the signal lenses and pedestrian lights.",
            nodes, new PlcModelCamera(new[] { 0.0, 0.82, 0.0 }, 9.0, -19, -145));
    }

    // =================================================================================================================
    //  Shared machine builders
    // =================================================================================================================

    private static void AddControlCabinet(List<PlcModelNode> nodes, string prefix, double x, double z, double width,
        double height, double depth, string bodyColor, IReadOnlyList<(string Id, string Color, string? BindBit)> lamps,
        bool includeButtons = true)
    {
        double frontZ = z + depth * 0.5;
        foreach (double sx in new[] { -1.0, 1.0 })
        {
            foreach (double sz in new[] { -1.0, 1.0 })
                nodes.Add(N($"{prefix}-foot-{(sx < 0 ? "l" : "r")}{(sz < 0 ? "b" : "f")}", "cylinder",
                    x + sx * (width * 0.5 - 0.09), 0.015, z + sz * (depth * 0.5 - 0.09),
                    0.09, 0.03, 0.09, "#0B1220", 0.05, 0.85, 0, RubberDetail));
        }
        nodes.Add(N($"{prefix}-plinth", "box", x, 0.035, z, width + 0.04, 0.07, depth + 0.04, "#1F2937", 0.35, 0.5, 0, Painted));
        nodes.Add(N($"{prefix}-body", "box", x, (height + 0.06) * 0.5, z, width, height - 0.06, depth, bodyColor, 0.45, 0.45, 0, Painted));
        nodes.Add(N($"{prefix}-cap", "box", x, height + 0.02, z, width + 0.05, 0.045, depth + 0.05, "#334155", 0.45, 0.45, 0, Painted));
        nodes.Add(N($"{prefix}-door-seam", "box", x, height * 0.50, frontZ + 0.008, width - 0.11, height - 0.19, 0.018, "#334155", 0.35, 0.5, 0, Painted));
        nodes.Add(N($"{prefix}-door", "box", x, height * 0.50, frontZ + 0.021, width - 0.16, height - 0.23, 0.022, "#6C7B8C", 0.45, 0.42, 0, Painted));
        // Side cooling fins.
        for (int i = 0; i < 4; i++)
            nodes.Add(N($"{prefix}-side-fin-{i + 1}", "box", x - width * 0.5 - 0.012, height * (0.34 + i * 0.085), z + depth * 0.05,
                0.025, 0.05, depth * 0.46, "#374151", 0.4, 0.5, 0, Painted));
        // Hinges and handle.
        for (int i = 0; i < 3; i++)
            nodes.Add(N($"{prefix}-hinge-{i + 1}", "box", x - width * 0.5 + 0.105, height * (0.32 + i * 0.20), frontZ + 0.036,
                0.035, 0.09, 0.025, "#2F3945", 0.55, 0.42, 0, Painted));
        nodes.Add(N($"{prefix}-handle", "box", x + width * 0.5 - 0.19, height * 0.52, frontZ + 0.052, 0.035, 0.18, 0.035, "#CBD5E1", 0.85, 0.28, 0, Brushed));
        foreach (double dy in new[] { -0.075, 0.075 })
            nodes.Add(N($"{prefix}-handle-post-{(dy < 0 ? "b" : "t")}", "box", x + width * 0.5 - 0.19, height * 0.52 + dy, frontZ + 0.038,
                0.026, 0.026, 0.03, "#94A3B8", 0.8, 0.3, 0, Brushed));
        // HMI bezel + screen.
        double screenCy = height * 0.68;
        nodes.Add(N($"{prefix}-hmi-bezel", "box", x, screenCy, frontZ + 0.040, width * 0.60, height * 0.235, 0.035, "#0B1220", 0.4, 0.4, 0, Painted));
        nodes.Add(N($"{prefix}-hmi-screen", "screen", x, screenCy, frontZ + 0.064, width * 0.50, height * 0.165, 0.026,
            "#0EA5E9", 0.15, 0.18, 0.32, ScreenDetail));
        // HMI touch buttons.
        double buttonD = Math.Min(0.07, width * 0.075);
        double buttonY = screenCy - height * 0.165;
        nodes.Add(N($"{prefix}-button-start", "button", x - width * 0.11, buttonY, frontZ + 0.045, buttonD, buttonD, 0.03, "#22C55E", 0.2, 0.35, 0, Painted));
        nodes.Add(N($"{prefix}-button-stop", "button", x + width * 0.11, buttonY, frontZ + 0.045, buttonD, buttonD, 0.03, "#EF4444", 0.2, 0.35, 0, Painted));
        // Breaker / terminal row.
        for (int i = 0; i < 4; i++)
            nodes.Add(N($"{prefix}-breaker-{i + 1}", "box", x + (i - 1.5) * width * 0.105, height * 0.43, frontZ + 0.036,
                width * 0.045, height * 0.075, 0.022, i % 2 == 0 ? "#CBD5E1" : "#94A3B8", 0.45, 0.4, 0, Painted));
        // Vent louvre.
        nodes.Add(N($"{prefix}-vent", "vent", x, height * 0.20, frontZ + 0.030, width * 0.46, height * 0.115, 0.028,
            "#1F2937", 0.35, 0.5, 0, Painted));
        // Warning triangle + nameplate.
        nodes.Add(N($"{prefix}-warning", "box", x + width * 0.5 - 0.20, height * 0.275, frontZ + 0.036, 0.09, 0.09, 0.010,
            "#EAB308", 0.15, 0.48, 0.03, Painted, new[] { 0.0, 0.0, 45.0 }));
        nodes.Add(N($"{prefix}-warning-mark", "box", x + width * 0.5 - 0.20, height * 0.275, frontZ + 0.043, 0.016, 0.052, 0.008,
            "#111827", 0.1, 0.5, 0, null, new[] { 0.0, 0.0, 45.0 }));
        nodes.Add(N($"{prefix}-nameplate", "box", x, height * 0.925, frontZ + 0.035, width * 0.30, 0.045, 0.012, "#CBD5E1", 0.75, 0.3, 0, Brushed));
        if (includeButtons && width >= 0.85)
        {
            double ex = x + width * 0.5 - 0.21;
            double ey = height * 0.46;
            nodes.Add(N($"{prefix}-estop-plate", "box", ex, ey, frontZ + 0.038, 0.15, 0.15, 0.025, "#FACC15", 0.2, 0.45, 0.04, Painted));
            nodes.Add(N($"{prefix}-estop", "button", ex, ey, frontZ + 0.062, 0.115, 0.115, 0.05, "#EF4444", 0.2, 0.35, 0.05, Painted));
        }
        // Panel lamps (bound to PLC outputs) with chrome bezels.
        double lampY = height * 0.855;
        double span = width * 0.48;
        for (int i = 0; i < lamps.Count; i++)
        {
            double lx = x - span * 0.5 + (lamps.Count == 1 ? span * 0.5 : i * span / (lamps.Count - 1));
            AddLamp(nodes, $"{prefix}-lamp-{lamps[i].Id}", lx, lampY, frontZ + 0.034, Math.Min(0.072, width * 0.085),
                lamps[i].Color, lamps[i].BindBit, 2.5);
        }
        // Top cable entry glands.
        for (int i = -1; i <= 1; i++)
            nodes.Add(N($"{prefix}-gland-{i + 1}", "cylinder", x + i * width * 0.20, height + 0.055, z - depth * 0.18,
                0.065, 0.035, 0.065, "#111827", 0.3, 0.5, 0, Painted));
    }

    private static void AddLamp(List<PlcModelNode> nodes, string id, double x, double y, double z, double size, string color,
        string? bindBit, double emissiveWhenOn = 2.4)
    {
        nodes.Add(N(id, "sphere", x, y, z + 0.018, size, size, size, color, 0.08, 0.30, 0.05,
            null, null, bindBit, null, bindBit != null ? "emissive" : null, null, bindBit != null ? emissiveWhenOn : null));
        nodes.Add(N(id + "-bezel", "torus", x, y, z, size * 1.42, size * 0.24, size * 1.42, "#CBD5E1", 0.85, 0.28, 0,
            Brushed, new[] { 90.0, 0.0, 0.0 }));
    }

    private static void AddSignalTower(List<PlcModelNode> nodes, string prefix, double x, double baseY, double z,
        IReadOnlyList<(string Color, string BindBit)> lamps)
    {
        nodes.Add(N($"{prefix}-base", "cylinder", x, baseY + 0.02, z, 0.15, 0.04, 0.15, "#1F2937", 0.4, 0.5, 0, Painted));
        double poleHeight = 0.30;
        nodes.Add(N($"{prefix}-pole", "cylinder", x, baseY + 0.04 + poleHeight * 0.5, z, 0.055, poleHeight, 0.055, "#CBD5E1", 0.85, 0.28, 0, Brushed));
        double segBase = baseY + 0.04 + poleHeight;
        nodes.Add(N($"{prefix}-ring-bottom", "cylinder", x, segBase + 0.012, z, 0.155, 0.024, 0.155, "#111827", 0.3, 0.5, 0, Painted));
        for (int i = 0; i < lamps.Count; i++)
        {
            double cy = segBase + 0.065 + i * 0.108;
            nodes.Add(N($"{prefix}-lamp-{i + 1}", "cylinder", x, cy, z, 0.135, 0.098, 0.135, lamps[i].Color, 0.08, 0.28, 0.05,
                null, null, lamps[i].BindBit, null, "emissive", null, 2.7));
            nodes.Add(N($"{prefix}-ring-{i + 1}", "cylinder", x, cy + 0.054, z, 0.15, 0.016, 0.15, "#111827", 0.35, 0.45, 0, Painted));
        }
        nodes.Add(N($"{prefix}-cap", "cylinder", x, segBase + 0.065 + lamps.Count * 0.108, z, 0.145, 0.028, 0.145, "#0F172A", 0.35, 0.45, 0, Painted));
    }

    private static void AddRollerConveyor(List<PlcModelNode> nodes, string prefix, double cx, double z, double length,
        double width, string runBit)
    {
        double xL = cx - length * 0.5, xR = cx + length * 0.5;
        double frameY = 0.255, rollerY = 0.345;
        // Legs and rubber feet.
        int legIndex = 0;
        foreach (double lx in new[] { xL + 0.17, cx, xR - 0.17 })
        {
            foreach (double lz in new[] { z - width * 0.5 + 0.03, z + width * 0.5 - 0.03 })
            {
                legIndex++;
                nodes.Add(N($"{prefix}-leg-{legIndex}", "box", lx, 0.115, lz, 0.075, 0.19, 0.075, "#9CA3AF", 0.8, 0.32, 0, Brushed));
                nodes.Add(N($"{prefix}-foot-{legIndex}", "cylinder", lx, 0.012, lz, 0.115, 0.024, 0.115, "#111827", 0.08, 0.85, 0, RubberDetail));
            }
        }
        // Side extrusion beams with dark T-slot strips.
        foreach (double sz in new[] { -1.0, 1.0 })
        {
            double beamZ = z + sz * (width * 0.5 + 0.02);
            string side = sz < 0 ? "b" : "f";
            nodes.Add(N($"{prefix}-beam-{side}", "box", cx, frameY, beamZ, length, 0.13, 0.065, "#B8C0CA", 0.82, 0.30, 0, Brushed));
            nodes.Add(N($"{prefix}-slot-{side}-top", "box", cx, frameY + 0.036, beamZ + sz * 0.035, length - 0.08, 0.012, 0.010, "#1F2937", 0.3, 0.55, 0, Painted));
            nodes.Add(N($"{prefix}-slot-{side}-bottom", "box", cx, frameY - 0.036, beamZ + sz * 0.035, length - 0.08, 0.012, 0.010, "#1F2937", 0.3, 0.55, 0, Painted));
            nodes.Add(N($"{prefix}-lower-rail-{side}", "box", cx, 0.105, z + sz * (width * 0.5 - 0.02), length - 0.30, 0.04, 0.04,
                "#B8C0CA", 0.82, 0.30, 0, Brushed));
        }
        // Cross members.
        for (int i = 0; i < 5; i++)
        {
            double crossX = xL + 0.13 + i * (length - 0.26) / 4;
            nodes.Add(N($"{prefix}-cross-{i + 1}", "box", crossX, frameY, z, 0.055, 0.085, width - 0.03, "#64748B", 0.7, 0.38, 0, Painted));
        }
        // Dark belt underlay visible between rollers.
        nodes.Add(N($"{prefix}-underlay", "box", cx, 0.302, z, length - 0.18, 0.018, width - 0.12, "#0B1220", 0.05, 0.9, 0, RubberDetail));
        // Rollers, shaft hubs and bearing blocks.
        const int rollerCount = 9;
        double x0 = xL + 0.18, x1 = xR - 0.18;
        for (int i = 0; i < rollerCount; i++)
        {
            double rx = x0 + i * (x1 - x0) / (rollerCount - 1);
            string suffix = (i + 1).ToString("00");
            nodes.Add(N($"{prefix}-roller-{suffix}", "cylinder", rx, rollerY, z, 0.185, width + 0.085, 0.185,
                "#B4BEC9", 0.92, 0.22, 0, Brushed, new[] { 90.0, 0.0, 0.0 }, runBit, null, "spin", 720));
            foreach (double sz in new[] { -1.0, 1.0 })
            {
                string side = sz < 0 ? "b" : "f";
                nodes.Add(N($"{prefix}-hub-{suffix}-{side}", "cylinder", rx, rollerY, z + sz * (width * 0.5 + 0.075),
                    0.055, 0.065, 0.055, "#475569", 0.82, 0.30, 0, Brushed, new[] { 90.0, 0.0, 0.0 }));
                nodes.Add(N($"{prefix}-bearing-{suffix}-{side}", "box", rx, rollerY + 0.008, z + sz * (width * 0.5 + 0.020),
                    0.075, 0.060, 0.040, "#1F2937", 0.45, 0.45, 0, Painted));
            }
        }
        // Side guide rails with support posts.
        foreach (double sz in new[] { -1.0, 1.0 })
        {
            double railZ = z + sz * (width * 0.5 - 0.125);
            string side = sz < 0 ? "b" : "f";
            nodes.Add(N($"{prefix}-guide-{side}", "box", cx, rollerY + 0.115, railZ, length - 0.28, 0.06, 0.025, "#CBD5E1", 0.82, 0.28, 0, Brushed));
            for (int k = 0; k < 4; k++)
            {
                double px = xL + 0.34 + k * (length - 0.68) / 3;
                nodes.Add(N($"{prefix}-guide-post-{side}-{k + 1}", "box", px, rollerY + 0.065, railZ, 0.04, 0.10, 0.04, "#475569", 0.7, 0.35, 0, Painted));
            }
        }
        // Drive: gearbox, coupling, finned motor.
        double mx = xR + 0.15, mz = z - width * 0.5 - 0.10, my = 0.30;
        nodes.Add(N($"{prefix}-gearbox-mount", "box", mx - 0.04, 0.10, mz, 0.34, 0.06, 0.30, "#334155", 0.5, 0.45, 0, Painted));
        nodes.Add(N($"{prefix}-gearbox", "box", mx, my, mz, 0.27, 0.25, 0.22, "#2563EB", 0.55, 0.35, 0, Painted));
        nodes.Add(N($"{prefix}-gearbox-cover", "box", mx, my + 0.14, mz, 0.18, 0.03, 0.16, "#1E40AF", 0.55, 0.35, 0, Painted));
        nodes.Add(N($"{prefix}-coupling", "cylinder", mx + 0.19, my, mz, 0.10, 0.12, 0.10, "#94A3B8", 0.85, 0.30, 0, Brushed, new[] { 0.0, 0.0, 90.0 }));
        nodes.Add(N($"{prefix}-motor", "cylinder", mx + 0.42, my, mz, 0.24, 0.46, 0.24, "#1D4ED8", 0.55, 0.35, 0, Painted,
            new[] { 0.0, 0.0, 90.0 }, runBit, null, "spin", 540));
        for (int k = 0; k < 5; k++)
            nodes.Add(N($"{prefix}-motor-fin-{k + 1}", "cylinder", mx + 0.25 + k * 0.085, my, mz, 0.265, 0.028, 0.265, "#1E40AF", 0.5, 0.35, 0, Painted,
                new[] { 0.0, 0.0, 90.0 }, runBit, null, "spin", 540));
        nodes.Add(N($"{prefix}-motor-terminal", "box", mx + 0.42, my + 0.145, mz, 0.14, 0.07, 0.14, "#0F172A", 0.3, 0.5, 0, Painted));
        nodes.Add(N($"{prefix}-motor-foot", "box", mx + 0.42, 0.08, mz, 0.22, 0.06, 0.20, "#334155", 0.5, 0.45, 0, Painted));
        // Retro-reflective entry sensor pair (driven by I4 in the scenarios).
        double sx = cx - 0.52;
        foreach (double sz in new[] { -1.0, 1.0 })
        {
            string side = sz < 0 ? "b" : "f";
            double postZ = z + sz * (width * 0.5 + 0.065);
            nodes.Add(N($"{prefix}-sensor-post-{side}", "box", sx, 0.445, postZ, 0.038, 0.26, 0.038, "#1F2937", 0.4, 0.45, 0, Painted));
            nodes.Add(N($"{prefix}-sensor-post-foot-{side}", "box", sx, 0.33, postZ, 0.07, 0.04, 0.07, "#334155", 0.5, 0.45, 0, Painted));
        }
        nodes.Add(N($"{prefix}-sensor-head", "box", sx, 0.585, z - width * 0.5 - 0.085, 0.07, 0.09, 0.06, "#EAB308", 0.35, 0.40, 0.08,
            Painted, null, "I4", null, "emissive", null, 1.9));
        nodes.Add(N($"{prefix}-sensor-reflector", "box", sx, 0.585, z + width * 0.5 + 0.085, 0.07, 0.09, 0.06, "#F8FAFC", 0.2, 0.25, 0.12));
        // Cable duct along the front frame.
        nodes.Add(N($"{prefix}-cable-duct", "box", cx - 0.10, 0.17, z + width * 0.5 + 0.072, length - 0.55, 0.05, 0.035, "#334155", 0.4, 0.5, 0, Painted));
    }

    private static void AddPusherCylinder(List<PlcModelNode> nodes, string prefix, double cx, double cy, string extendBit)
    {
        double cz = -0.74;
        // Pedestal, riser and saddles.
        nodes.Add(N($"{prefix}-base", "box", cx - 0.46, 0.05, cz, 0.62, 0.10, 0.40, "#475569", 0.55, 0.45, 0, Painted));
        foreach (double bx in new[] { -0.25, 0.25 })
        {
            foreach (double bz in new[] { -0.13, 0.13 })
                nodes.Add(N($"{prefix}-base-bolt-{bx.ToString("0")}-{bz.ToString("0")}", "cylinder", cx - 0.46 + bx, 0.112, cz + bz,
                    0.038, 0.024, 0.038, "#CBD5E1", 0.85, 0.28, 0, Brushed));
        }
        nodes.Add(N($"{prefix}-riser", "box", cx - 0.70, 0.37, cz, 0.10, 0.55, 0.34, "#334155", 0.5, 0.45, 0, Painted));
        nodes.Add(N($"{prefix}-riser-gusset-a", "box", cx - 0.60, 0.20, cz - 0.13, 0.24, 0.24, 0.04, "#334155", 0.5, 0.45, 0, Painted, new[] { 0.0, 0.0, -28.0 }));
        nodes.Add(N($"{prefix}-riser-gusset-b", "box", cx - 0.60, 0.20, cz + 0.13, 0.24, 0.24, 0.04, "#334155", 0.5, 0.45, 0, Painted, new[] { 0.0, 0.0, -28.0 }));
        double barrelX = cx - 0.50;
        nodes.Add(N($"{prefix}-saddle-a", "box", barrelX - 0.22, 0.56, cz, 0.10, 0.10, 0.32, "#334155", 0.5, 0.42, 0, Painted));
        nodes.Add(N($"{prefix}-saddle-b", "box", barrelX + 0.22, 0.56, cz, 0.10, 0.10, 0.32, "#334155", 0.5, 0.42, 0, Painted));
        nodes.Add(N($"{prefix}-saddle-post", "box", barrelX + 0.22, 0.30, cz, 0.08, 0.42, 0.22, "#334155", 0.5, 0.42, 0, Painted));
        // Anodized barrel, end caps, cushion rings.
        nodes.Add(N($"{prefix}-barrel", "cylinder", barrelX, cy, cz, 0.28, 0.74, 0.28, "#B8C0CA", 0.88, 0.28, 0, Brushed, new[] { 0.0, 0.0, 90.0 }));
        nodes.Add(N($"{prefix}-cap-rear", "cylinder", barrelX - 0.39, cy, cz, 0.35, 0.07, 0.35, "#7C8794", 0.82, 0.30, 0, Brushed, new[] { 0.0, 0.0, 90.0 }));
        nodes.Add(N($"{prefix}-cap-front", "cylinder", barrelX + 0.39, cy, cz, 0.35, 0.07, 0.35, "#7C8794", 0.82, 0.30, 0, Brushed, new[] { 0.0, 0.0, 90.0 }));
        nodes.Add(N($"{prefix}-cushion-rear", "cylinder", barrelX - 0.33, cy, cz, 0.305, 0.03, 0.305, "#94A3B8", 0.8, 0.30, 0, Brushed, new[] { 0.0, 0.0, 90.0 }));
        nodes.Add(N($"{prefix}-cushion-front", "cylinder", barrelX + 0.33, cy, cz, 0.305, 0.03, 0.305, "#94A3B8", 0.8, 0.30, 0, Brushed, new[] { 0.0, 0.0, 90.0 }));
        // Four tie rods + front nuts.
        foreach (double oy in new[] { -0.13, 0.13 })
        {
            foreach (double oz in new[] { -0.13, 0.13 })
            {
                string key = $"{(oy < 0 ? "b" : "t")}{(oz < 0 ? "b" : "f")}";
                nodes.Add(N($"{prefix}-tierod-{key}", "cylinder", barrelX, cy + oy, cz + oz, 0.024, 0.92, 0.024, "#64748B", 0.8, 0.32, 0, Brushed, new[] { 0.0, 0.0, 90.0 }));
                nodes.Add(N($"{prefix}-nut-{key}", "cylinder", barrelX + 0.47, cy + oy, cz + oz, 0.044, 0.028, 0.044, "#CBD5E1", 0.85, 0.3, 0, Brushed, new[] { 0.0, 0.0, 90.0 }));
            }
        }
        // Brass push-in fittings and air hoses.
        nodes.Add(N($"{prefix}-fitting-a", "cylinder", barrelX - 0.26, cy + 0.16, cz, 0.07, 0.10, 0.07, "#C89B3C", 0.85, 0.28, 0, Brushed));
        nodes.Add(N($"{prefix}-fitting-b", "cylinder", barrelX + 0.26, cy + 0.16, cz, 0.07, 0.10, 0.07, "#C89B3C", 0.85, 0.28, 0, Brushed));
        // Front gland collar.
        nodes.Add(N($"{prefix}-gland", "cylinder", barrelX + 0.44, cy, cz, 0.24, 0.055, 0.24, "#334155", 0.6, 0.4, 0, Painted, new[] { 0.0, 0.0, 90.0 }));
        // Extended rod + pusher plate + ribs (visible only while the output bit is ON).
        nodes.Add(N($"{prefix}-rod", "cylinder", cx + 0.08, cy, cz, 0.11, 0.46, 0.11, "#E2E8F0", 0.95, 0.12, 0, Brushed,
            new[] { 0.0, 0.0, 90.0 }, extendBit, null, "visible"));
        nodes.Add(N($"{prefix}-plate", "box", cx + 0.34, cy, cz, 0.065, 0.40, 0.34, "#F59E0B", 0.45, 0.40, 0.05, Painted,
            null, extendBit, null, "visible"));
        nodes.Add(N($"{prefix}-plate-rib-a", "box", cx + 0.30, cy, cz - 0.10, 0.05, 0.34, 0.045, "#D97706", 0.45, 0.42, 0.03, Painted,
            null, extendBit, null, "visible"));
        nodes.Add(N($"{prefix}-plate-rib-b", "box", cx + 0.30, cy, cz + 0.10, 0.05, 0.34, 0.045, "#D97706", 0.45, 0.42, 0.03, Painted,
            null, extendBit, null, "visible"));
    }

    private static void AddVisionStation(List<PlcModelNode> nodes, string prefix, double cx, double z, string passBit)
    {
        double postX = cx + 0.38, postZ = z - 0.80;
        double armY = 1.33, camY = 1.10;
        // Base plate, bolts, T-slot post with grooves, gusset brackets.
        nodes.Add(N($"{prefix}-base", "box", postX, 0.035, postZ, 0.40, 0.07, 0.36, "#334155", 0.55, 0.45, 0, Painted));
        foreach (double ox in new[] { -0.14, 0.14 })
        {
            foreach (double oz in new[] { -0.12, 0.12 })
                nodes.Add(N($"{prefix}-base-bolt-{ox:0.00}-{oz:0.00}", "cylinder", postX + ox, 0.082, postZ + oz, 0.038, 0.026, 0.038, "#CBD5E1", 0.85, 0.28, 0, Brushed));
        }
        nodes.Add(N($"{prefix}-post", "box", postX, 0.72, postZ, 0.10, 1.30, 0.10, "#B8C0CA", 0.84, 0.30, 0, Brushed));
        nodes.Add(N($"{prefix}-post-groove-a", "box", postX + 0.052, 0.72, postZ, 0.008, 1.16, 0.022, "#1F2937", 0.3, 0.55, 0, Painted));
        nodes.Add(N($"{prefix}-post-groove-b", "box", postX, 0.72, postZ + 0.052, 0.022, 1.16, 0.008, "#1F2937", 0.3, 0.55, 0, Painted));
        nodes.Add(N($"{prefix}-post-bracket-a", "box", postX - 0.09, 0.11, postZ, 0.10, 0.10, 0.055, "#475569", 0.7, 0.35, 0, Painted, new[] { 0.0, 0.0, -35.0 }));
        nodes.Add(N($"{prefix}-post-bracket-b", "box", postX + 0.09, 0.11, postZ, 0.10, 0.10, 0.055, "#475569", 0.7, 0.35, 0, Painted, new[] { 0.0, 0.0, 35.0 }));
        nodes.Add(N($"{prefix}-clamp", "box", postX, 1.28, postZ, 0.17, 0.14, 0.17, "#334155", 0.55, 0.42, 0, Painted));
        nodes.Add(N($"{prefix}-clamp-knob", "cylinder", postX + 0.14, 1.28, postZ, 0.085, 0.06, 0.085, "#0F172A", 0.3, 0.5, 0, Painted, new[] { 0.0, 0.0, 90.0 }));
        // T-slot arm along Z then cross arm along X to the camera mount.
        nodes.Add(N($"{prefix}-arm-z", "box", postX, armY, postZ + 0.40, 0.075, 0.075, 0.82, "#B8C0CA", 0.84, 0.30, 0, Brushed));
        nodes.Add(N($"{prefix}-arm-x", "box", postX - 0.19, armY, z, 0.40, 0.07, 0.07, "#B8C0CA", 0.84, 0.30, 0, Brushed));
        nodes.Add(N($"{prefix}-arm-endcap-a", "box", postX, armY, postZ + 0.82, 0.10, 0.10, 0.045, "#334155", 0.5, 0.45, 0, Painted));
        nodes.Add(N($"{prefix}-arm-endcap-b", "box", postX - 0.40, armY, z, 0.045, 0.10, 0.10, "#334155", 0.5, 0.45, 0, Painted));
        // Camera housing, top mount, front bezel, screws and connector.
        nodes.Add(N($"{prefix}-mount-plate", "box", cx, 1.285, z, 0.18, 0.045, 0.18, "#334155", 0.55, 0.45, 0, Painted));
        nodes.Add(N($"{prefix}-body", "box", cx, camY, z, 0.35, 0.32, 0.32, "#1F2937", 0.45, 0.40, 0, Painted));
        nodes.Add(N($"{prefix}-body-rib-top", "box", cx, camY + 0.17, z, 0.26, 0.025, 0.24, "#111827", 0.4, 0.42, 0, Painted));
        nodes.Add(N($"{prefix}-bezel", "box", cx, camY - 0.01, z + 0.17, 0.31, 0.275, 0.032, "#0B1220", 0.45, 0.38, 0, Painted));
        foreach (double ox in new[] { -0.125, 0.125 })
        {
            foreach (double oy in new[] { -0.10, 0.10 })
                nodes.Add(N($"{prefix}-screw-{ox:0.00}-{oy:0.00}", "cylinder", cx + ox, camY - 0.01 + oy, z + 0.19, 0.026, 0.016, 0.026, "#CBD5E1", 0.85, 0.28, 0, Brushed, new[] { 90.0, 0.0, 0.0 }));
        }
        nodes.Add(N($"{prefix}-connector", "cylinder", cx, camY + 0.05, z - 0.18, 0.07, 0.08, 0.07, "#0F172A", 0.4, 0.45, 0, Painted, new[] { 90.0, 0.0, 0.0 }));
        nodes.Add(N($"{prefix}-status-led", "sphere", cx - 0.125, camY + 0.11, z + 0.19, 0.042, 0.042, 0.042, "#22C55E", 0.1, 0.3, 0.05,
            null, null, passBit, null, "emissive", null, 2.2));
        // Lens barrel, focus ring, glass, bezel ring, LED ring light.
        nodes.Add(N($"{prefix}-lens-barrel", "cylinder", cx, 0.91, z, 0.20, 0.12, 0.20, "#334155", 0.8, 0.30, 0, Brushed));
        nodes.Add(N($"{prefix}-focus-ring", "cylinder", cx, 0.925, z, 0.225, 0.035, 0.225, "#0F172A", 0.55, 0.40, 0, Painted));
        nodes.Add(N($"{prefix}-lens-glass", "cylinder", cx, 0.842, z, 0.15, 0.024, 0.15, "#38BDF8", 0.25, 0.08, 0.32, null));
        nodes.Add(N($"{prefix}-lens-bezel", "torus", cx, 0.855, z, 0.215, 0.04, 0.215, "#0B1220", 0.65, 0.35, 0, Painted, new[] { 0.0, 0.0, 0.0 }));
        nodes.Add(N($"{prefix}-ring-light", "torus", cx, 0.805, z, 0.38, 0.075, 0.38, "#F8FAFC", 0.2, 0.30, 0.55, null));
        foreach (double ox in new[] { -0.12, 0.12 })
            nodes.Add(N($"{prefix}-ring-arm-{ox:0.00}", "box", cx + ox, 0.875, z, 0.035, 0.09, 0.045, "#334155", 0.5, 0.45, 0, Painted));
        // Inspection light cone (visible while Q3 is ON) and pass lamp.
        nodes.Add(N($"{prefix}-beam", "cylinder", cx, 0.635, z, 0.155, 0.33, 0.155, "#38BDF8", 0.05, 0.22, 1.6,
            null, null, passBit, null, "visible"));
        nodes.Add(N($"{prefix}-part", "box", cx, 0.50, z, 0.23, 0.11, 0.19, "#94A3B8", 0.75, 0.30, 0.04, Brushed));
        nodes.Add(N($"{prefix}-pass-bracket", "box", postX + 0.10, 1.12, postZ + 0.10, 0.16, 0.05, 0.05, "#334155", 0.5, 0.45, 0, Painted));
        nodes.Add(N($"{prefix}-pass-lamp", "sphere", postX + 0.02, 1.13, postZ + 0.16, 0.14, 0.14, 0.14, "#22C55E", 0.08, 0.3, 0.05,
            null, null, passBit, null, "emissive", null, 2.5));
        nodes.Add(N($"{prefix}-pass-bezel", "torus", postX + 0.02, 1.13, postZ + 0.135, 0.20, 0.032, 0.20, "#CBD5E1", 0.85, 0.28, 0, Brushed, new[] { 90.0, 0.0, 0.0 }));
        // Sagging camera cable along the arm.
        nodes.Add(N($"{prefix}-cable", "hose", postX - 0.02, 1.23, postZ + 0.54, 0.62, 0.18, 0.045, "#0B1220", 0.05, 0.75, 0, RubberDetail, new[] { 0.0, 90.0, 0.0 }));
    }

    private static void AddCarton(List<PlcModelNode> nodes, string prefix, double x, double y, double z, double sx, double sy, double sz)
    {
        nodes.Add(N(prefix + "-box", "box", x, y, z, sx, sy, sz, "#C7986A", 0.0, 0.82, 0, CardboardDetail));
        nodes.Add(N(prefix + "-tape-x", "box", x, y + sy * 0.5 + 0.004, z, sx * 0.98, 0.007, sz * 0.16, "#E7D3A9", 0.0, 0.68, 0, CardboardDetail));
        nodes.Add(N(prefix + "-tape-z", "box", x, y + sy * 0.5 + 0.004, z, sx * 0.16, 0.007, sz * 0.98, "#E7D3A9", 0.0, 0.68, 0, CardboardDetail));
        nodes.Add(N(prefix + "-label", "box", x + sx * 0.22, y + 0.015, z + sz * 0.5 + 0.004, sx * 0.30, sy * 0.30, 0.006, "#F8FAFC", 0.05, 0.62, 0));
        nodes.Add(N(prefix + "-label-barcode", "box", x + sx * 0.22, y - sy * 0.01, z + sz * 0.5 + 0.008, sx * 0.18, 0.018, 0.005, "#111827", 0.05, 0.62, 0));
    }

    private static void AddLightCurtain(List<PlcModelNode> nodes, string prefix, double xLeft, double xRight, double z)
    {
        int index = 0;
        foreach (double px in new[] { xLeft, xRight })
        {
            index++;
            string side = index == 1 ? "l" : "r";
            nodes.Add(N($"{prefix}-{side}-base", "cylinder", px, 0.022, z, 0.18, 0.044, 0.18, "#111827", 0.2, 0.6, 0, Painted));
            nodes.Add(N($"{prefix}-{side}-post", "box", px, 0.39, z, 0.065, 0.70, 0.065, "#FACC15", 0.25, 0.45, 0.02, Painted));
            for (int b = 0; b < 3; b++)
                nodes.Add(N($"{prefix}-{side}-band-{b + 1}", "box", px, 0.14 + b * 0.24, z, 0.072, 0.065, 0.072, "#111827", 0.25, 0.5, 0, Painted));
            nodes.Add(N($"{prefix}-{side}-strip", "box", px, 0.40, z - 0.045, 0.028, 0.55, 0.02, "#0F172A", 0.35, 0.25, 0.04, ScreenDetail));
            nodes.Add(N($"{prefix}-{side}-led", "sphere", px, 0.76, z, 0.036, 0.036, 0.036, "#22C55E", 0.08, 0.3, 0.4));
            nodes.Add(N($"{prefix}-{side}-cap", "box", px, 0.755, z, 0.085, 0.035, 0.085, "#111827", 0.35, 0.5, 0, Painted));
        }
    }

    // =================================================================================================================
    //  Process tank / piping / pump
    // =================================================================================================================

    private static void AddProcessTank(List<PlcModelNode> nodes, string prefix)
    {
        // Steel skid with yellow corner markings.
        nodes.Add(N($"{prefix}-skid", "box", 0.0, 0.025, 0.0, 2.10, 0.05, 1.92, "#475569", 0.55, 0.45, 0, Painted));
        foreach (double sx in new[] { -1.0, 1.0 })
        {
            foreach (double sz in new[] { -1.0, 1.0 })
                nodes.Add(N($"{prefix}-skid-mark-{sx:0}-{sz:0}", "box", sx * 0.98, 0.054, sz * 0.89, 0.18, 0.008, 0.10, "#EAB308", 0.15, 0.5, 0.02, Painted));
        }
        // Tank legs + foot plates.
        int leg = 0;
        foreach (double lx in new[] { -0.44, 0.44 })
        {
            foreach (double lz in new[] { -0.44, 0.44 })
            {
                leg++;
                nodes.Add(N($"{prefix}-leg-{leg}", "box", lx, 0.115, lz, 0.12, 0.13, 0.12, "#334155", 0.55, 0.45, 0, Painted));
                nodes.Add(N($"{prefix}-foot-{leg}", "box", lx, 0.058, lz, 0.19, 0.02, 0.19, "#1F2937", 0.45, 0.5, 0, Painted));
            }
        }
        // Tank shell, reinforcing hoops, lid, bolts, hatch and handle.
        nodes.Add(N($"{prefix}-shell", "cylinder", 0.0, 0.92, 0.0, 1.24, 1.48, 1.24, "#C7D0DA", 0.65, 0.28, 0, Brushed));
        foreach (double hy in new[] { 0.50, 0.94, 1.40 })
            nodes.Add(N($"{prefix}-hoop-{hy:0.00}", "cylinder", 0.0, hy, 0.0, 1.275, 0.032, 1.275, "#64748B", 0.75, 0.30, 0, Brushed));
        nodes.Add(N($"{prefix}-base-ring", "cylinder", 0.0, 0.21, 0.0, 1.40, 0.14, 1.40, "#334155", 0.55, 0.42, 0, Painted));
        nodes.Add(N($"{prefix}-lid", "cylinder", 0.0, 1.69, 0.0, 1.40, 0.08, 1.40, "#94A3B8", 0.7, 0.32, 0, Brushed));
        for (int i = 0; i < 8; i++)
        {
            double a = i * Math.PI / 4.0 + Math.PI / 8.0;
            nodes.Add(N($"{prefix}-lid-bolt-{i + 1}", "cylinder", Math.Cos(a) * 0.60, 1.742, Math.Sin(a) * 0.60,
                0.05, 0.024, 0.05, "#475569", 0.8, 0.30, 0, Brushed));
        }
        nodes.Add(N($"{prefix}-hatch", "cylinder", 0.0, 1.762, 0.0, 0.38, 0.07, 0.38, "#64748B", 0.65, 0.35, 0, Brushed));
        nodes.Add(N($"{prefix}-hatch-handle", "torus", 0.0, 1.825, 0.0, 0.28, 0.05, 0.28, "#CBD5E1", 0.85, 0.28, 0, Brushed));
        // Sight glass with backing scale, tick marks and brackets.
        double gx = 0.23, gz = 0.62;
        nodes.Add(N($"{prefix}-gauge-back", "box", gx, 0.89, gz, 0.16, 1.12, 0.026, "#E2E8F0", 0.25, 0.42, 0, Painted));
        nodes.Add(N($"{prefix}-gauge-glass", "cylinder", gx, 0.89, gz + 0.050, 0.060, 1.02, 0.060, "#38BDF8", 0.2, 0.10, 0.42, ScreenDetail));
        for (int i = 0; i < 7; i++)
            nodes.Add(N($"{prefix}-gauge-tick-{i + 1}", "box", gx + 0.105, 0.42 + i * 0.155, gz + 0.018, 0.06, 0.012, 0.008, "#111827", 0.1, 0.55, 0));
        foreach (double by in new[] { 0.36, 1.42 })
        {
            nodes.Add(N($"{prefix}-gauge-bracket-{by:0.00}", "box", gx, by, gz + 0.026, 0.22, 0.045, 0.055, "#334155", 0.55, 0.45, 0, Painted));
            nodes.Add(N($"{prefix}-gauge-bracket-bolt-{by:0.00}", "cylinder", gx, by, gz + 0.06, 0.038, 0.02, 0.038, "#CBD5E1", 0.85, 0.28, 0, Brushed, new[] { 90.0, 0.0, 0.0 }));
        }
        // Level probe + alarm beacons on the lid.
        nodes.Add(N($"{prefix}-probe", "cylinder", 0.0, 1.90, -0.24, 0.10, 0.34, 0.10, "#F59E0B", 0.45, 0.35, 0.05, Brushed));
        AddLampOnBase(nodes, $"{prefix}-alarm", -0.27, 1.73, 0.14, 0.15, "#EF4444", "Q2", 2.6);
        AddLampOnBase(nodes, $"{prefix}-high-alarm", 0.18, 1.73, 0.24, 0.13, "#F97316", "Q3", 2.4);
    }

    private static void AddLampOnBase(List<PlcModelNode> nodes, string id, double x, double baseY, double z, double size, string color,
        string bindBit, double emissiveWhenOn)
    {
        nodes.Add(N(id + "-base", "cylinder", x, baseY + 0.03, z, size * 1.15, 0.06, size * 1.15, "#1F2937", 0.45, 0.45, 0, Painted));
        nodes.Add(N(id, "sphere", x, baseY + 0.06 + size * 0.40, z, size, size, size, color, 0.08, 0.28, 0.05,
            null, null, bindBit, null, "emissive", null, emissiveWhenOn));
        nodes.Add(N(id + "-bezel", "torus", x, baseY + 0.058, z, size * 1.36, size * 0.22, size * 1.36, "#CBD5E1", 0.85, 0.28, 0, Brushed, new[] { 0.0, 0.0, 0.0 }));
    }

    private static void AddProcessPipingAndPump(List<PlcModelNode> nodes, string prefix)
    {
        // Inlet line: vertical riser -> elbow -> horizontal run -> tank flange.
        nodes.Add(N($"{prefix}-inlet-riser", "cylinder", -1.66, 0.77, 0.0, 0.16, 1.42, 0.16, "#94A3B8", 0.82, 0.28, 0, Brushed));
        nodes.Add(N($"{prefix}-inlet-elbow", "sphere", -1.66, 1.48, 0.0, 0.22, 0.22, 0.22, "#94A3B8", 0.82, 0.28, 0, Brushed));
        nodes.Add(N($"{prefix}-inlet-horizontal", "cylinder", -1.16, 1.48, 0.0, 0.16, 1.02, 0.16, "#94A3B8", 0.82, 0.28, 0, Brushed, new[] { 0.0, 0.0, 90.0 }));
        nodes.Add(N($"{prefix}-inlet-floor-flange", "cylinder", -1.66, 0.075, 0.0, 0.34, 0.06, 0.34, "#475569", 0.7, 0.35, 0, Painted));
        foreach (double ox in new[] { -0.13, 0.13 })
        {
            foreach (double oz in new[] { -0.13, 0.13 })
                nodes.Add(N($"{prefix}-inlet-floor-bolt-{ox:0.00}-{oz:0.00}", "cylinder", -1.66 + ox, 0.11, oz, 0.045, 0.03, 0.045, "#CBD5E1", 0.85, 0.28, 0, Brushed));
        }
        nodes.Add(N($"{prefix}-inlet-flange-wall", "cylinder", -0.70, 1.48, 0.0, 0.31, 0.065, 0.31, "#64748B", 0.75, 0.32, 0, Brushed, new[] { 0.0, 0.0, 90.0 }));
        nodes.Add(N($"{prefix}-inlet-flange-end", "cylinder", -1.62, 1.48, 0.0, 0.29, 0.055, 0.29, "#64748B", 0.75, 0.32, 0, Brushed, new[] { 0.0, 0.0, 90.0 }));
        // Inlet valve with flanges, stem and red handwheel.
        nodes.Add(N($"{prefix}-inlet-valve", "cylinder", -1.18, 1.48, 0.0, 0.24, 0.22, 0.24, "#DC2626", 0.45, 0.40, 0, Painted, new[] { 0.0, 0.0, 90.0 }));
        nodes.Add(N($"{prefix}-inlet-valve-flange-a", "cylinder", -1.31, 1.48, 0.0, 0.31, 0.04, 0.31, "#64748B", 0.75, 0.32, 0, Brushed, new[] { 0.0, 0.0, 90.0 }));
        nodes.Add(N($"{prefix}-inlet-valve-flange-b", "cylinder", -1.05, 1.48, 0.0, 0.31, 0.04, 0.31, "#64748B", 0.75, 0.32, 0, Brushed, new[] { 0.0, 0.0, 90.0 }));
        nodes.Add(N($"{prefix}-inlet-valve-stem", "cylinder", -1.18, 1.68, 0.0, 0.055, 0.24, 0.055, "#CBD5E1", 0.85, 0.28, 0, Brushed));
        nodes.Add(N($"{prefix}-inlet-valve-wheel", "torus", -1.18, 1.82, 0.0, 0.30, 0.05, 0.30, "#DC2626", 0.35, 0.4, 0.04, Painted));
        // Pressure gauge on the inlet line.
        nodes.Add(N($"{prefix}-gauge-stem", "cylinder", -0.94, 1.62, 0.0, 0.045, 0.20, 0.045, "#CBD5E1", 0.85, 0.28, 0, Brushed));
        nodes.Add(N($"{prefix}-pressure-gauge", "cylinder", -0.94, 1.80, 0.035, 0.23, 0.07, 0.23, "#F8FAFC", 0.2, 0.35, 0.04, null, new[] { 90.0, 0.0, 0.0 }));
        nodes.Add(N($"{prefix}-pressure-gauge-bezel", "torus", -0.94, 1.80, 0.072, 0.25, 0.028, 0.25, "#64748B", 0.8, 0.3, 0, Brushed, new[] { 90.0, 0.0, 0.0 }));
        nodes.Add(N($"{prefix}-pressure-gauge-needle", "box", -0.94, 1.82, 0.080, 0.016, 0.10, 0.010, "#DC2626", 0.2, 0.4, 0, null, new[] { 0.0, 0.0, 32.0 }));
        nodes.Add(N($"{prefix}-pressure-gauge-hub", "cylinder", -0.94, 1.80, 0.082, 0.042, 0.02, 0.042, "#111827", 0.4, 0.4, 0, Painted, new[] { 90.0, 0.0, 0.0 }));

        // Outlet line from tank bottom-right to pump suction.
        nodes.Add(N($"{prefix}-outlet-flange-tank", "cylinder", 0.66, 0.46, 0.0, 0.33, 0.06, 0.33, "#64748B", 0.75, 0.32, 0, Brushed, new[] { 0.0, 0.0, 90.0 }));
        nodes.Add(N($"{prefix}-outlet-pipe", "cylinder", 1.06, 0.46, 0.0, 0.18, 0.86, 0.18, "#94A3B8", 0.82, 0.28, 0, Brushed, new[] { 0.0, 0.0, 90.0 }));
        nodes.Add(N($"{prefix}-outlet-flange-pump", "cylinder", 1.48, 0.46, 0.0, 0.32, 0.06, 0.32, "#64748B", 0.75, 0.32, 0, Brushed, new[] { 0.0, 0.0, 90.0 }));

        // Pump and motor skid.
        nodes.Add(N($"{prefix}-pump-skid", "box", 1.84, 0.08, 0.0, 1.10, 0.16, 0.62, "#334155", 0.55, 0.45, 0, Painted));
        foreach (double ox in new[] { -0.42, 0.42 })
        {
            foreach (double oz in new[] { -0.20, 0.20 })
                nodes.Add(N($"{prefix}-pump-mount-{ox:0.00}-{oz:0.00}", "cylinder", 1.84 + ox, 0.18, oz, 0.10, 0.04, 0.10, "#111827", 0.1, 0.8, 0, RubberDetail));
        }
        nodes.Add(N($"{prefix}-pump-volute", "cylinder", 1.72, 0.46, 0.0, 0.52, 0.28, 0.52, "#1D4ED8", 0.55, 0.35, 0, Painted, new[] { 0.0, 0.0, 90.0 }));
        nodes.Add(N($"{prefix}-pump-flange", "cylinder", 1.55, 0.46, 0.0, 0.34, 0.055, 0.34, "#64748B", 0.75, 0.32, 0, Brushed, new[] { 0.0, 0.0, 90.0 }));
        nodes.Add(N($"{prefix}-pump-rib", "torus", 1.72, 0.46, 0.0, 0.50, 0.035, 0.50, "#1E40AF", 0.55, 0.35, 0, Painted, new[] { 0.0, 0.0, 90.0 }));
        nodes.Add(N($"{prefix}-coupling-guard", "cylinder", 2.02, 0.46, 0.0, 0.16, 0.26, 0.16, "#94A3B8", 0.85, 0.30, 0, Brushed, new[] { 0.0, 0.0, 90.0 }, null, "D0", "spin", 9));
        nodes.Add(N($"{prefix}-motor", "cylinder", 2.34, 0.46, 0.0, 0.40, 0.62, 0.40, "#2563EB", 0.55, 0.35, 0, Painted, new[] { 0.0, 0.0, 90.0 }, null, "D0", "spin", 9));
        for (int k = 0; k < 5; k++)
            nodes.Add(N($"{prefix}-motor-fin-{k + 1}", "cylinder", 2.14 + k * 0.10, 0.46, 0.0, 0.44, 0.028, 0.44, "#1E40AF", 0.5, 0.35, 0, Painted, new[] { 0.0, 0.0, 90.0 }, null, "D0", "spin", 9));
        nodes.Add(N($"{prefix}-motor-terminal", "box", 2.34, 0.695, 0.0, 0.16, 0.07, 0.16, "#0F172A", 0.3, 0.5, 0, Painted));
        nodes.Add(N($"{prefix}-motor-foot", "box", 2.34, 0.21, 0.0, 0.24, 0.10, 0.24, "#334155", 0.5, 0.45, 0, Painted));
        // Discharge riser, elbow, horizontal run with valve and support.
        nodes.Add(N($"{prefix}-discharge-riser", "cylinder", 1.72, 1.11, 0.0, 0.16, 0.78, 0.16, "#94A3B8", 0.82, 0.28, 0, Brushed));
        nodes.Add(N($"{prefix}-discharge-elbow", "sphere", 1.72, 1.50, 0.0, 0.22, 0.22, 0.22, "#94A3B8", 0.82, 0.28, 0, Brushed));
        nodes.Add(N($"{prefix}-discharge-pipe", "cylinder", 2.18, 1.50, 0.0, 0.16, 0.94, 0.16, "#94A3B8", 0.82, 0.28, 0, Brushed, new[] { 0.0, 0.0, 90.0 }));
        nodes.Add(N($"{prefix}-discharge-flange", "cylinder", 2.65, 1.50, 0.0, 0.29, 0.055, 0.29, "#64748B", 0.75, 0.32, 0, Brushed, new[] { 0.0, 0.0, 90.0 }));
        nodes.Add(N($"{prefix}-discharge-valve", "cylinder", 2.14, 1.50, 0.0, 0.24, 0.22, 0.24, "#2563EB", 0.45, 0.40, 0, Painted, new[] { 0.0, 0.0, 90.0 }));
        nodes.Add(N($"{prefix}-discharge-valve-flange-a", "cylinder", 2.01, 1.50, 0.0, 0.31, 0.04, 0.31, "#64748B", 0.75, 0.32, 0, Brushed, new[] { 0.0, 0.0, 90.0 }));
        nodes.Add(N($"{prefix}-discharge-valve-flange-b", "cylinder", 2.27, 1.50, 0.0, 0.31, 0.04, 0.31, "#64748B", 0.75, 0.32, 0, Brushed, new[] { 0.0, 0.0, 90.0 }));
        nodes.Add(N($"{prefix}-discharge-valve-stem", "cylinder", 2.14, 1.69, 0.0, 0.055, 0.22, 0.055, "#CBD5E1", 0.85, 0.28, 0, Brushed));
        nodes.Add(N($"{prefix}-discharge-valve-wheel", "torus", 2.14, 1.82, 0.0, 0.30, 0.05, 0.30, "#2563EB", 0.35, 0.4, 0.04, Painted));
        nodes.Add(N($"{prefix}-discharge-post", "box", 2.46, 0.74, 0.0, 0.06, 1.48, 0.06, "#334155", 0.55, 0.45, 0, Painted));
        nodes.Add(N($"{prefix}-discharge-clamp", "torus", 2.46, 1.50, 0.0, 0.24, 0.045, 0.24, "#64748B", 0.75, 0.32, 0, Brushed, new[] { 0.0, 0.0, 90.0 }));
        nodes.Add(N($"{prefix}-discharge-foot", "box", 2.46, 0.02, 0.0, 0.18, 0.04, 0.18, "#1F2937", 0.45, 0.5, 0, Painted));
    }

    // =================================================================================================================
    //  Traffic street diorama
    // =================================================================================================================

    private static void AddTrafficRoad(List<PlcModelNode> nodes, string prefix)
    {
        nodes.Add(N($"{prefix}-surface", "box", 0.0, 0.018, 0.0, 4.72, 0.036, 2.30, "#2A3038", 0.05, 0.86, 0, "concrete"));
        nodes.Add(N($"{prefix}-curb-front", "box", 0.0, 0.045, 1.18, 4.78, 0.055, 0.085, "#9CA3AF", 0.25, 0.62, 0, Painted));
        nodes.Add(N($"{prefix}-curb-back", "box", 0.0, 0.045, -1.18, 4.78, 0.055, 0.085, "#9CA3AF", 0.25, 0.62, 0, Painted));
        // Lane edge lines and centre dashes.
        foreach (double sz in new[] { -1.0, 1.0 })
            nodes.Add(N($"{prefix}-edge-{sz:0}", "box", 0.0, 0.038, sz * 1.03, 4.42, 0.006, 0.035, "#E5E7EB", 0.05, 0.68, 0, Painted));
        for (int i = 0; i < 6; i++)
            nodes.Add(N($"{prefix}-dash-{i + 1}", "box", -1.92 + i * 0.56, 0.038, -0.03, 0.30, 0.006, 0.055, "#FACC15", 0.05, 0.68, 0, Painted));
        nodes.Add(N($"{prefix}-stop-line", "box", 0.98, 0.038, 0.0, 0.075, 0.006, 2.00, "#F8FAFC", 0.05, 0.68, 0, Painted));
        // Zebra crossing.
        for (int i = 0; i < 7; i++)
            nodes.Add(N($"{prefix}-zebra-{i + 1}", "box", 1.56, 0.039, -0.84 + i * 0.28, 0.46, 0.006, 0.155, "#F8FAFC", 0.05, 0.68, 0, Painted));
    }

    private static void AddTrafficSignalHead(List<PlcModelNode> nodes, string prefix, double px, double pz)
    {
        // Base, anchor bolts, pole collars, junction box.
        nodes.Add(N($"{prefix}-base", "cylinder", px, 0.052, pz, 0.50, 0.095, 0.50, "#334155", 0.55, 0.45, 0, Painted));
        foreach (double ox in new[] { -0.17, 0.17 })
        {
            foreach (double oz in new[] { -0.17, 0.17 })
                nodes.Add(N($"{prefix}-base-bolt-{ox:0.00}-{oz:0.00}", "cylinder", px + ox, 0.112, pz + oz, 0.048, 0.028, 0.048, "#CBD5E1", 0.85, 0.28, 0, Brushed));
        }
        nodes.Add(N($"{prefix}-pole-collar-low", "cylinder", px, 0.14, pz, 0.21, 0.055, 0.21, "#64748B", 0.75, 0.32, 0, Brushed));
        nodes.Add(N($"{prefix}-pole", "cylinder", px, 1.28, pz, 0.15, 2.44, 0.15, "#64748B", 0.78, 0.30, 0, Brushed));
        nodes.Add(N($"{prefix}-pole-collar-mid", "cylinder", px, 1.08, pz, 0.20, 0.045, 0.20, "#64748B", 0.75, 0.32, 0, Brushed));
        nodes.Add(N($"{prefix}-pole-collar-high", "cylinder", px, 2.43, pz, 0.20, 0.045, 0.20, "#64748B", 0.75, 0.32, 0, Brushed));
        nodes.Add(N($"{prefix}-pole-cap", "cylinder", px, 2.525, pz, 0.19, 0.06, 0.19, "#1F2937", 0.5, 0.45, 0, Painted));
        nodes.Add(N($"{prefix}-junction-box", "box", px + 0.13, 1.02, pz + 0.06, 0.22, 0.30, 0.14, "#4B5563", 0.45, 0.48, 0, Painted));
        nodes.Add(N($"{prefix}-junction-seam", "box", px + 0.13, 1.02, pz + 0.134, 0.18, 0.25, 0.012, "#1F2937", 0.35, 0.5, 0, Painted));
        // Hanging signal housing, backplate, face, mounting brackets.
        double hx = px, hy = 1.83, hz = pz + 0.24;
        nodes.Add(N($"{prefix}-mount-bracket-top", "box", hx, 2.18, pz + 0.16, 0.10, 0.09, 0.14, "#334155", 0.55, 0.45, 0, Painted));
        nodes.Add(N($"{prefix}-mount-bracket-bottom", "box", hx, 1.46, pz + 0.16, 0.10, 0.09, 0.14, "#334155", 0.55, 0.45, 0, Painted));
        nodes.Add(N($"{prefix}-backplate", "box", hx, hy, pz + 0.03, 0.64, 1.38, 0.045, "#1F2937", 0.5, 0.45, 0, Painted));
        nodes.Add(N($"{prefix}-housing", "box", hx, hy, hz - 0.02, 0.46, 1.20, 0.32, "#0F172A", 0.45, 0.42, 0, Painted));
        nodes.Add(N($"{prefix}-faceplate", "box", hx, hy, hz + 0.148, 0.41, 1.13, 0.025, "#050A12", 0.35, 0.35, 0, Painted));
        AddTrafficLens(nodes, $"{prefix}-red", hx, 2.20, hz + 0.185, "#EF4444", "Q1");
        AddTrafficLens(nodes, $"{prefix}-amber", hx, 1.83, hz + 0.185, "#F59E0B", "Q3");
        AddTrafficLens(nodes, $"{prefix}-green", hx, 1.46, hz + 0.185, "#22C55E", "Q2");
    }

    private static void AddTrafficLens(List<PlcModelNode> nodes, string prefix, double x, double y, double z, string color, string bindBit)
    {
        nodes.Add(N(prefix + "-lens", "sphere", x, y, z, 0.23, 0.23, 0.23, color, 0.08, 0.25, 0.05,
            null, null, bindBit, null, "emissive", null, 2.9));
        nodes.Add(N(prefix + "-bezel", "torus", x, y, z - 0.012, 0.31, 0.034, 0.31, "#1F2937", 0.6, 0.38, 0, Painted, new[] { 90.0, 0.0, 0.0 }));
        // Hood visor: top plate + two side cheeks.
        nodes.Add(N(prefix + "-visor-top", "box", x, y + 0.155, z + 0.085, 0.34, 0.036, 0.21, "#0B1220", 0.45, 0.45, 0, Painted));
        nodes.Add(N(prefix + "-visor-left", "box", x - 0.17, y + 0.06, z + 0.085, 0.028, 0.23, 0.21, "#0B1220", 0.45, 0.45, 0, Painted));
        nodes.Add(N(prefix + "-visor-right", "box", x + 0.17, y + 0.06, z + 0.085, 0.028, 0.23, 0.21, "#0B1220", 0.45, 0.45, 0, Painted));
    }

    private static void AddPedestrianSignal(List<PlcModelNode> nodes, string prefix, double px, double pz)
    {
        nodes.Add(N($"{prefix}-base", "cylinder", px, 0.045, pz, 0.34, 0.08, 0.34, "#334155", 0.55, 0.45, 0, Painted));
        foreach (double ox in new[] { -0.12, 0.12 })
        {
            foreach (double oz in new[] { -0.12, 0.12 })
                nodes.Add(N($"{prefix}-base-bolt-{ox:0.00}-{oz:0.00}", "cylinder", px + ox, 0.095, pz + oz, 0.04, 0.028, 0.04, "#CBD5E1", 0.85, 0.28, 0, Brushed));
        }
        nodes.Add(N($"{prefix}-pole", "cylinder", px, 0.47, pz, 0.10, 0.76, 0.10, "#64748B", 0.78, 0.30, 0, Brushed));
        nodes.Add(N($"{prefix}-pole-collar", "cylinder", px, 0.20, pz, 0.15, 0.045, 0.15, "#64748B", 0.75, 0.32, 0, Brushed));
        double hy = 1.13, hz = pz + 0.20;
        nodes.Add(N($"{prefix}-backplate", "box", px, hy, pz + 0.035, 0.48, 0.90, 0.04, "#1F2937", 0.5, 0.45, 0, Painted));
        nodes.Add(N($"{prefix}-housing", "box", px, hy, hz - 0.02, 0.36, 0.78, 0.26, "#111827", 0.45, 0.42, 0, Painted));
        nodes.Add(N($"{prefix}-faceplate", "box", px, hy, hz + 0.114, 0.31, 0.72, 0.022, "#050A12", 0.35, 0.35, 0, Painted));
        nodes.Add(N($"{prefix}-red-lens", "box", px, 1.29, hz + 0.142, 0.21, 0.21, 0.035, "#EF4444", 0.1, 0.28, 0.05,
            null, null, "Q1", null, "emissive", null, 2.5));
        nodes.Add(N($"{prefix}-red-bezel", "frame", px, 1.29, hz + 0.135, 0.27, 0.27, 0.04, "#1F2937", 0.5, 0.4, 0, Painted));
        nodes.Add(N($"{prefix}-green-lens", "box", px, 0.98, hz + 0.142, 0.21, 0.21, 0.035, "#22C55E", 0.1, 0.28, 0.05,
            null, null, "Q2", null, "emissive", null, 2.5));
        nodes.Add(N($"{prefix}-green-bezel", "frame", px, 0.98, hz + 0.135, 0.27, 0.27, 0.04, "#1F2937", 0.5, 0.4, 0, Painted));
        nodes.Add(N($"{prefix}-visor-top", "box", px, hy + 0.41, hz + 0.08, 0.38, 0.035, 0.18, "#0B1220", 0.45, 0.45, 0, Painted));
        // Request-to-cross push button.
        nodes.Add(N($"{prefix}-push-box", "box", px, 0.80, pz + 0.075, 0.13, 0.19, 0.07, "#FACC15", 0.2, 0.48, 0.03, Painted));
        nodes.Add(N($"{prefix}-push-button", "button", px, 0.80, pz + 0.12, 0.065, 0.065, 0.035, "#F59E0B", 0.2, 0.38, 0.04, Painted));
        nodes.Add(N($"{prefix}-pull-cable", "hose", px, 0.62, pz + 0.03, 0.12, 0.30, 0.04, "#0B1220", 0.05, 0.75, 0, RubberDetail));
    }

    private static void AddCar(List<PlcModelNode> nodes, string prefix, double x, double z)
    {
        double y = 0.13;
        nodes.Add(N(prefix + "-body", "box", x, y + 0.10, z, 1.18, 0.18, 0.54, "#E5E7EB", 0.35, 0.32, 0, Painted));
        nodes.Add(N(prefix + "-body-skirt", "box", x, y + 0.02, z, 1.20, 0.06, 0.56, "#94A3B8", 0.4, 0.38, 0, Painted));
        nodes.Add(N(prefix + "-cabin", "box", x - 0.06, y + 0.265, z, 0.60, 0.16, 0.47, "#CBD5E1", 0.35, 0.32, 0, Painted));
        nodes.Add(N(prefix + "-windshield", "box", x + 0.245, y + 0.265, z, 0.018, 0.115, 0.38, "#0EA5E9", 0.3, 0.12, 0.12, ScreenDetail));
        nodes.Add(N(prefix + "-rear-window", "box", x - 0.365, y + 0.265, z, 0.018, 0.11, 0.36, "#0EA5E9", 0.3, 0.12, 0.10, ScreenDetail));
        foreach (double sz in new[] { -1.0, 1.0 })
            nodes.Add(N(prefix + $"-side-window-{sz:0}", "box", x - 0.06, y + 0.27, z + sz * 0.238, 0.42, 0.10, 0.012, "#0EA5E9", 0.3, 0.12, 0.10, ScreenDetail));
        // Wheels + hubcaps.
        foreach (double wx in new[] { x - 0.38, x + 0.38 })
        {
            foreach (double sz in new[] { -1.0, 1.0 })
            {
                nodes.Add(N(prefix + $"-wheel-{wx:0.00}-{sz:0}", "cylinder", wx, y + 0.01, z + sz * 0.27, 0.20, 0.10, 0.20, "#111827", 0.05, 0.85, 0, RubberDetail, new[] { 90.0, 0.0, 0.0 }));
                nodes.Add(N(prefix + $"-hubcap-{wx:0.00}-{sz:0}", "cylinder", wx, y + 0.01, z + sz * 0.325, 0.11, 0.016, 0.11, "#CBD5E1", 0.85, 0.28, 0, Brushed, new[] { 90.0, 0.0, 0.0 }));
            }
        }
        // Headlights / taillights / bumpers.
        foreach (double sz in new[] { -1.0, 1.0 })
        {
            nodes.Add(N(prefix + $"-headlight-{sz:0}", "sphere", x + 0.60, y + 0.11, z + sz * 0.16, 0.08, 0.075, 0.075, "#FEF3C7", 0.15, 0.2, 0.55));
            nodes.Add(N(prefix + $"-taillight-{sz:0}", "box", x - 0.60, y + 0.11, z + sz * 0.16, 0.024, 0.055, 0.10, "#EF4444", 0.1, 0.3, 0.35));
        }
        nodes.Add(N(prefix + "-bumper-front", "box", x + 0.615, y + 0.035, z, 0.045, 0.075, 0.50, "#475569", 0.55, 0.42, 0, Painted));
        nodes.Add(N(prefix + "-bumper-rear", "box", x - 0.615, y + 0.035, z, 0.045, 0.075, 0.50, "#475569", 0.55, 0.42, 0, Painted));
    }

    private static void AddTrafficCone(List<PlcModelNode> nodes, string prefix, double x, double z)
    {
        nodes.Add(N(prefix + "-base", "box", x, 0.047, z, 0.26, 0.035, 0.26, "#1F2937", 0.2, 0.6, 0, Painted));
        nodes.Add(N(prefix + "-cone", "cone", x, 0.19, z, 0.22, 0.28, 0.22, "#F97316", 0.15, 0.5, 0.04, Painted));
        nodes.Add(N(prefix + "-band", "cylinder", x, 0.22, z, 0.145, 0.045, 0.145, "#F8FAFC", 0.1, 0.48, 0.04, Painted));
    }

    // =================================================================================================================
    //  Node helper
    // =================================================================================================================

    private static PlcModelNode N(string id, string shape, double x, double y, double z, double sx, double sy, double sz,
        string color, double metallic = 0.3, double roughness = 0.5, double emissive = 0.0, string? detail = null,
        double[]? rotation = null, string? bindBit = null, string? bindRegister = null, string? bindMode = null,
        double? spin = null, double? emissiveWhenOn = null, int? sides = null)
        => new(Id: id, Name: id.Replace('-', ' '), Shape: shape, Position: new[] { x, y, z }, Size: new[] { sx, sy, sz },
            Rotation: rotation ?? new[] { 0.0, 0.0, 0.0 }, Color: color, Metallic: metallic, Roughness: roughness,
            Emissive: emissive, Detail: detail, Visible: true, BindBit: bindBit, BindRegister: bindRegister,
            SpinDegreesPerUnit: spin, EmissiveWhenOn: emissiveWhenOn, Sides: sides, BindMode: bindMode);
}
