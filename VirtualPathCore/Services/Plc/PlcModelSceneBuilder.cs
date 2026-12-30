using System;
using System.Collections.Generic;
using System.Linq;
using Silk.NET.Maths;
using VirtualPathCore.Graphics.Core;
using VirtualPathCore.Helpers;
using VirtualPathCore.Models.Plc;
using VirtualPathCore.ViewModels;

namespace VirtualPathCore.Services.Plc;

/// <summary>
/// Builds a detailed factory-studio presentation for an AI-generated <see cref="PlcModelSpec"/> and animates its
/// bound nodes from a reconstructed <see cref="PlcLocalState"/>. Nodes are generated procedurally from
/// <see cref="MeshBuilder"/> primitives — including composite procedural shapes (<c>screen</c>, <c>vent</c>,
/// <c>gear</c>, <c>hose</c>, <c>frame</c>, <c>pallet</c>, <c>button</c>) — on a full industrial stage (epoxy floor
/// with safety markings, panelled factory wall with windows, columns, cable tray and utilities, detailed T-slot
/// workbench with drawers/bins/pallet props and bollards) under a three-light rig. No scene is pre-authored: every
/// machine node comes from the model spec. UI-free and deterministic for headless tests.
/// </summary>
public sealed class PlcModelSceneBuilder
{
    public const string RoleProperty = "PlcStudioRole";
    public const string NodeIdProperty = PlcSimulationScene.PlcDeviceIdProperty;
    public const string DynamicMarker = PlcSimulationScene.DynamicTransformMarker;
    public const string ModelNodeRole = "model-node";
    public const float FloorY = -0.90f;

    private static readonly Vector4D<float> FloorColor = new(0.15f, 0.17f, 0.20f, 1f);
    private static readonly Vector4D<float> BenchColor = new(0.20f, 0.23f, 0.28f, 1f);
    private static readonly Vector4D<float> Aluminum = new(0.70f, 0.73f, 0.77f, 1f);
    private static readonly Vector4D<float> Rubber = new(0.06f, 0.065f, 0.07f, 1f);
    private static readonly Vector4D<float> DarkSteel = new(0.18f, 0.22f, 0.27f, 1f);
    private static readonly Vector4D<float> Steel = new(0.42f, 0.46f, 0.52f, 1f);
    private static readonly Vector4D<float> Yellow = new(0.92f, 0.70f, 0.10f, 1f);
    private static readonly Vector4D<float> WallUpper = new(0.23f, 0.29f, 0.37f, 1f);
    private static readonly Vector4D<float> WallLower = new(0.17f, 0.22f, 0.29f, 1f);
    private static readonly Vector4D<float> WallTrim = new(0.10f, 0.13f, 0.17f, 1f);
    private static readonly Vector4D<float> WindowGlass = new(0.24f, 0.48f, 0.66f, 1f);
    private static readonly Vector4D<float> Wood = new(0.46f, 0.33f, 0.20f, 1f);
    private static readonly Vector4D<float> Cardboard = new(0.62f, 0.48f, 0.33f, 1f);
    private static readonly Vector4D<float> Tape = new(0.80f, 0.72f, 0.56f, 1f);

    private sealed class NodeVisual
    {
        public PlcModelNode Node = null!;
        public SceneObjectViewModel ViewModel = null!;
        public Vector4D<float> Color;
        public Quaternion<float> BaseRotation;
        public bool BaseVisible;
        public string? BindMode;
        public bool? AppliedOn;
        public bool? AppliedActive;
    }

    private readonly SceneService _scene;
    private readonly List<SceneObjectViewModel> _roots = new();
    private readonly List<NodeVisual> _nodes = new();

    public PlcModelSceneBuilder(SceneService scene)
    {
        _scene = scene ?? throw new ArgumentNullException(nameof(scene));
    }

    public bool IsBuilt { get; private set; }
    public PlcModelSpec? Model { get; private set; }
    public IReadOnlyList<string> Warnings { get; private set; } = Array.Empty<string>();
    public PlcCameraPose CameraPose { get; private set; } = new(new Vector3D<float>(0f, 0.4f, 0f), 6.5f, -20f, -145f);
    public int NodeCount => _nodes.Count;
    public int BoundNodeCount => _nodes.Count(n => n.BindMode != null);
    public int StageObjectCount => _roots.Count - _nodes.Count;
    public int TotalObjectCount => _roots.Count;
    public int TotalTriangleCount => _roots.Sum(r => (r.SceneObject.MeshBlueprint?.Indices.Length ?? 0) / 3);

    public SceneObjectViewModel? FindNode(string id)
    {
        foreach (NodeVisual node in _nodes)
        {
            if (string.Equals(node.Node.Id, id, StringComparison.OrdinalIgnoreCase))
                return node.ViewModel;
        }
        return null;
    }

    public SceneObjectViewModel? FindObjectByRole(string role)
        => _roots.FirstOrDefault(r => string.Equals(r.SceneObject.GetCustomProperty<string>(RoleProperty), role, StringComparison.Ordinal));

    public IReadOnlyList<SceneObjectViewModel> StageObjects
        => _roots.Where(r => !string.Equals(r.SceneObject.GetCustomProperty<string>(RoleProperty), ModelNodeRole, StringComparison.Ordinal)).ToList();

    public IReadOnlyList<SceneObjectViewModel> NodeObjects => _nodes.Select(n => n.ViewModel).ToList();

    public void Clear()
    {
        foreach (SceneObjectViewModel root in _roots)
        {
            if (_scene.SceneObjects.Contains(root))
                _scene.RemoveObject(root);
        }
        _roots.Clear();
        _nodes.Clear();
        Model = null;
        Warnings = Array.Empty<string>();
        IsBuilt = false;
        _scene.InvalidateRenderCache();
        _scene.Invalidate();
    }

    /// <summary>Normalizes the spec, rebuilds the complete stage and nodes and applies the all-OFF state at t = 0.</summary>
    public void Build(PlcModelSpec? spec)
    {
        Clear();
        PlcModelSpec normalized = PlcModelSpecNormalizer.Normalize(spec, out IReadOnlyList<string> warnings);
        Warnings = warnings;
        Model = normalized;

        BuildStage();
        ApplyStageLighting(_scene);

        float minX = float.MaxValue, minY = float.MaxValue, minZ = float.MaxValue;
        float maxX = float.MinValue, maxY = float.MinValue, maxZ = float.MinValue;
        foreach (PlcModelNode node in normalized.Nodes ?? new List<PlcModelNode>())
        {
            double[] p = node.Position ?? new[] { 0.0, 0.0, 0.0 };
            double[] s = node.Size ?? new[] { 0.5, 0.5, 0.5 };
            double[] r = node.Rotation ?? new[] { 0.0, 0.0, 0.0 };
            Quaternion<float> baseRotation = EulerDegreesToQuaternion(r);
            NodeVisual visual = BuildNode(node, p, s, baseRotation);
            _nodes.Add(visual);
            float halfX = MathF.Max((float)s[0], (float)s[2]) * 0.5f;
            float halfY = (float)s[1] * 0.5f;
            float halfZ = MathF.Max((float)s[0], (float)s[2]) * 0.5f;
            float px = (float)p[0], py = (float)p[1], pz = (float)p[2];
            minX = MathF.Min(minX, px - halfX); maxX = MathF.Max(maxX, px + halfX);
            minY = MathF.Min(minY, py - halfY); maxY = MathF.Max(maxY, py + halfY);
            minZ = MathF.Min(minZ, pz - halfZ); maxZ = MathF.Max(maxZ, pz + halfZ);
        }

        CameraPose = ComputeCameraPose(normalized.Camera, minX, minY, minZ, maxX, maxY, maxZ);
        IsBuilt = true;
        ApplyState(PlcLocalState.Empty(0));
        _scene.InvalidateRenderCache();
        _scene.Invalidate();
    }

    /// <summary>Applies a reconstructed PLC state to every bound node (visibility, emissive and rotation).</summary>
    public void ApplyState(PlcLocalState? state)
    {
        state ??= PlcLocalState.Empty(0);
        if (!IsBuilt)
            return;

        foreach (NodeVisual visual in _nodes)
        {
            PlcModelNode node = visual.Node;
            bool hasBit = node.BindBit != null;
            bool hasRegister = node.BindRegister != null;
            bool bitOn = hasBit && state.Bit(node.BindBit);
            int registerValue = hasRegister ? state.Register(node.BindRegister) : 0;
            bool on = hasRegister ? registerValue != 0 : bitOn;
            string? mode = visual.BindMode;

            bool active = mode == "visible" ? on : visual.BaseVisible;
            if (visual.AppliedActive != active)
            {
                visual.ViewModel.SceneObject.Active = active;
                visual.AppliedActive = active;
            }

            Material? material = visual.ViewModel.SceneObject.Material;
            if (material != null)
            {
                float baseEmissive = (float)(node.Emissive ?? 0.0);
                float emissive;
                string materialSuffix;
                if (mode == "emissive")
                {
                    float onIntensity = (float)(node.EmissiveWhenOn ?? Math.Max(1.8, baseEmissive));
                    emissive = on ? onIntensity : 0f;
                    materialSuffix = on ? "on" : "off";
                }
                else if (mode == null)
                {
                    emissive = baseEmissive;
                    materialSuffix = "static";
                }
                else
                {
                    emissive = baseEmissive;
                    materialSuffix = "base";
                }

                if (visual.AppliedOn != on || mode == "emissive" || mode == null)
                {
                    if (mode == "emissive")
                    {
                        // Lit lamps keep their full colour; dark lamps drop to a dimmed body colour.
                        material.Albedo = on
                            ? visual.Color
                            : new Vector4D<float>(visual.Color.X * 0.24f, visual.Color.Y * 0.24f, visual.Color.Z * 0.24f, 1f);
                    }
                    material.Emissive = new Vector3D<float>(visual.Color.X, visual.Color.Y, visual.Color.Z);
                    material.EmissiveIntensity = emissive;
                    material.Name = $"PlcNode_{node.Id}_{materialSuffix}";
                    visual.AppliedOn = on;
                }
            }

            if (mode == "spin")
            {
                double angleDegrees;
                if (hasRegister)
                    angleDegrees = registerValue * (node.SpinDegreesPerUnit ?? 36.0);
                else if (hasBit && bitOn)
                    angleDegrees = state.TimeMs / 1000.0 * (node.SpinDegreesPerUnit ?? 360.0);
                else
                    angleDegrees = 0.0;
                float radians = (float)(angleDegrees * Math.PI / 180.0);
                Quaternion<float> spin = Quaternion<float>.CreateFromAxisAngle(Vector3D<float>.UnitY, radians);
                visual.ViewModel.SceneObject.Transform.Rotation = spin * visual.BaseRotation;
            }
            else
            {
                visual.ViewModel.SceneObject.Transform.Rotation = visual.BaseRotation;
            }
        }
    }

    // ---- Industrial studio stage ---------------------------------------------------------------------------------

    private void BuildStage()
    {
        // Epoxy floor with subtle tile seams.
        var floor = new MeshBuilder();
        floor.AddBox(V(0f, FloorY - 0.03f, 0.15f), V(12.8f, 0.06f, 9.8f), 0f);
        AddPart("PLC AI studio floor", floor, Vector3D<float>.Zero, FloorColor, 0.05f, 0.55f,
            SurfaceDetail.EpoxyFloor, 0.5f, "floor");

        var seams = new MeshBuilder();
        for (int i = -4; i <= 4; i++)
        {
            float x = i * 1.5f;
            seams.AddBox(V(x, FloorY + 0.0015f, 0.15f), V(0.012f, 0.003f, 9.7f), 0f);
        }
        for (int j = -3; j <= 3; j++)
        {
            float z = j * 1.5f;
            seams.AddBox(V(0f, FloorY + 0.0015f, z), V(12.7f, 0.003f, 0.012f), 0f);
        }
        AddPart("PLC AI floor seams", seams, Vector3D<float>.Zero, new Vector4D<float>(0.22f, 0.27f, 0.33f, 1f),
            0.05f, 0.60f, SurfaceDetail.None, 1f, "floor-seams");

        // Yellow safety zone boundary around the cell.
        var safety = new MeshBuilder();
        float sx0 = -3.35f, sx1 = 3.35f, sz0 = -2.12f, sz1 = 2.28f;
        safety.AddBox(V(0f, FloorY + 0.004f, sz0), V(sx1 - sx0 + 0.08f, 0.006f, 0.075f), 0f);
        safety.AddBox(V(0f, FloorY + 0.004f, sz1), V(sx1 - sx0 + 0.08f, 0.006f, 0.075f), 0f);
        safety.AddBox(V(sx0, FloorY + 0.004f, (sz0 + sz1) * 0.5f), V(0.075f, 0.006f, sz1 - sz0), 0f);
        safety.AddBox(V(sx1, FloorY + 0.004f, (sz0 + sz1) * 0.5f), V(0.075f, 0.006f, sz1 - sz0), 0f);
        // Corner L-markers.
        foreach (float bx in new[] { sx0, sx1 })
        {
            foreach (float bz in new[] { sz0, sz1 })
                safety.AddBox(V(bx, FloorY + 0.005f, bz), V(0.24f, 0.007f, 0.24f), 0.002f);
        }
        AddPart("PLC AI floor safety markings", safety, Vector3D<float>.Zero, Yellow, 0.10f, 0.55f,
            SurfaceDetail.PaintedMetal, 1f, "floor-safety");

        BuildBackWall();
        BuildWorkbench();
        BuildBackgroundProps();
    }

    private void BuildBackWall()
    {
        const float wallZ = -2.86f;
        // Wainscot + upper panelled wall.
        var wainscot = new MeshBuilder();
        wainscot.AddBox(V(0f, FloorY + 0.60f, wallZ), V(12.4f, 1.20f, 0.12f), 0.01f);
        wainscot.AddBox(V(0f, FloorY + 0.09f, wallZ + 0.08f), V(12.4f, 0.18f, 0.08f), 0.008f);
        AddPart("PLC AI wall wainscot", wainscot, Vector3D<float>.Zero, WallLower, 0.25f, 0.55f,
            SurfaceDetail.PaintedMetal, 1.5f, "wall-wainscot");

        var panels = new MeshBuilder();
        float upperBottom = FloorY + 1.20f;
        float upperTop = 4.00f;
        panels.AddBox(V(0f, (upperBottom + upperTop) * 0.5f, wallZ - 0.02f), V(12.4f, upperTop - upperBottom, 0.12f), 0.008f);
        for (int i = -5; i <= 5; i++)
            panels.AddBox(V(i * 1.2f, (upperBottom + upperTop) * 0.5f, wallZ + 0.045f), V(0.028f, upperTop - upperBottom - 0.08f, 0.02f), 0.004f);
        panels.AddBox(V(0f, upperTop, wallZ + 0.03f), V(12.4f, 0.10f, 0.22f), 0.012f);
        panels.AddBox(V(0f, upperBottom, wallZ + 0.04f), V(12.4f, 0.075f, 0.06f), 0.008f);
        panels.AddBox(V(0f, 2.98f, wallZ + 0.038f), V(12.4f, 0.035f, 0.06f), 0.006f);
        AddPart("PLC AI wall panels", panels, Vector3D<float>.Zero, WallUpper, 0.20f, 0.52f,
            SurfaceDetail.PaintedMetal, 1.2f, "wall-panels");

        // I-beam structural columns in front of the wall, with base plates and anchor bolts.
        var columns = new MeshBuilder();
        foreach (float cx in new[] { -5.55f, -1.85f, 1.85f, 5.55f })
        {
            float h = 4.90f;
            float cy = FloorY + h * 0.5f;
            float cz = -2.70f;
            columns.AddBox(V(cx, cy, cz), V(0.11f, h, 0.22f), 0.012f);
            columns.AddBox(V(cx, cy, cz - 0.10f), V(0.30f, h, 0.04f), 0.008f);
            columns.AddBox(V(cx, cy, cz + 0.10f), V(0.30f, h, 0.04f), 0.008f);
            columns.AddBox(V(cx, FloorY + 0.025f, cz), V(0.42f, 0.05f, 0.36f), 0.008f);
            foreach (float ox in new[] { -0.15f, 0.15f })
            {
                foreach (float oz in new[] { -0.12f, 0.12f })
                    columns.AddCylinder(V(cx + ox, FloorY + 0.06f, cz + oz), 0.022f, 0.035f, 8, 0.004f);
            }
        }
        AddPart("PLC AI wall columns", columns, Vector3D<float>.Zero, DarkSteel, 0.68f, 0.40f,
            SurfaceDetail.PaintedMetal, 1f, "wall-columns");

        // Three industrial windows (frame mesh + emissive glass mesh).
        var frames = new MeshBuilder();
        var glass = new MeshBuilder();
        foreach (float wx in new[] { -3.70f, 0f, 3.70f })
        {
            float wy = 1.78f;
            float ww = 1.92f, wh = 1.22f;
            float f = 0.065f;
            float fz = wallZ + 0.085f;
            frames.AddBox(V(wx, wy + wh * 0.5f - f * 0.5f, fz), V(ww, f, 0.08f), 0.01f);
            frames.AddBox(V(wx, wy - wh * 0.5f + f * 0.5f, fz), V(ww, f, 0.10f), 0.01f);
            frames.AddBox(V(wx - ww * 0.5f + f * 0.5f, wy, fz), V(f, wh, 0.08f), 0.01f);
            frames.AddBox(V(wx + ww * 0.5f - f * 0.5f, wy, fz), V(f, wh, 0.08f), 0.01f);
            frames.AddBox(V(wx, wy, fz + 0.005f), V(0.035f, wh - 2f, 0.05f), 0.006f);
            frames.AddBox(V(wx, wy + 0.05f, fz + 0.005f), V(ww - 2f, 0.03f, 0.05f), 0.006f);
            glass.AddBox(V(wx, wy, wallZ + 0.035f), V(ww - 2f, wh - 2f, 0.025f), 0f);
        }
        AddPart("PLC AI window frames", frames, Vector3D<float>.Zero, DarkSteel, 0.65f, 0.38f,
            SurfaceDetail.PaintedMetal, 1f, "window-frames");
        AddPart("PLC AI window glass", glass, Vector3D<float>.Zero, WindowGlass, 0.15f, 0.10f,
            SurfaceDetail.WindowGlass, 1f, "window-glass", emissiveIntensity: 0.42f);

        // Wall cable tray + conduit drops + junction boxes + distribution board.
        var tray = new MeshBuilder();
        float trayY = 2.58f;
        tray.AddBox(V(0f, trayY, wallZ + 0.18f), V(11.6f, 0.025f, 0.30f), 0.006f);
        tray.AddBox(V(0f, trayY + 0.055f, wallZ + 0.04f), V(11.6f, 0.10f, 0.025f), 0.006f);
        tray.AddBox(V(0f, trayY + 0.055f, wallZ + 0.33f), V(11.6f, 0.10f, 0.025f), 0.006f);
        foreach (float bx in new[] { -5.03f, -2.37f, 2.37f, 5.03f })
            tray.AddBox(V(bx, trayY - 0.21f, wallZ + 0.12f), V(0.34f, 0.40f, 0.14f), 0.015f);
        AddPart("PLC AI wall cable tray", tray, Vector3D<float>.Zero, Steel, 0.72f, 0.36f,
            SurfaceDetail.BrushedMetal, 2f, "wall-cable-tray");

        var cables = new MeshBuilder();
        foreach (var (cy, cz, cr) in new[] { (trayY + 0.055f, wallZ + 0.12f, 0.028f), (trayY + 0.055f, wallZ + 0.20f, 0.024f), (trayY + 0.055f, wallZ + 0.27f, 0.032f) })
            cables.AddCylinder(V(0f, cy, cz), cr, 11.2f, 10, 0f, MeshBuilder.Rigid(0f, 0f, 0f, rollDeg: 90f));
        foreach (float bx in new[] { -5.03f, -2.37f, 2.37f, 5.03f })
        {
            cables.AddCylinder(V(bx, trayY - 0.54f, wallZ + 0.12f), 0.022f, 0.70f, 8, 0f);
            cables.AddCylinder(V(bx + 0.055f, trayY - 0.50f, wallZ + 0.12f), 0.018f, 0.68f, 8, 0f);
        }
        AddPart("PLC AI wall cables", cables, Vector3D<float>.Zero, Rubber, 0.05f, 0.72f,
            SurfaceDetail.Rubber, 2f, "wall-conduit");

        // Wall-mounted distribution board + safety boards.
        var board = new MeshBuilder();
        board.AddBox(V(5.03f, 1.18f, wallZ + 0.13f), V(0.62f, 0.82f, 0.12f), 0.015f);
        board.AddBox(V(5.03f, 1.18f, wallZ + 0.20f), V(0.52f, 0.70f, 0.025f), 0.008f);
        board.AddBox(V(5.03f, 1.50f, wallZ + 0.16f), V(0.18f, 0.055f, 0.03f), 0.006f);
        AddPart("PLC AI wall distribution board", board, Vector3D<float>.Zero, new Vector4D<float>(0.52f, 0.58f, 0.65f, 1f),
            0.55f, 0.42f, SurfaceDetail.PaintedMetal, 1f, "wall-board");

        var labels = new MeshBuilder();
        labels.AddBox(V(-5.03f, 1.58f, wallZ + 0.105f), V(0.36f, 0.30f, 0.025f), 0.008f);
        labels.AddBox(V(-5.03f, 0.92f, wallZ + 0.129f), V(0.26f, 0.40f, 0.07f), 0.012f);
        AddPart("PLC AI wall safety labels", labels, Vector3D<float>.Zero, new Vector4D<float>(0.90f, 0.22f, 0.20f, 1f),
            0.15f, 0.50f, SurfaceDetail.PaintedMetal, 1f, "wall-signal");
        var yellowSign = new MeshBuilder();
        yellowSign.AddBox(V(-5.03f, 1.62f, wallZ + 0.122f), V(0.30f, 0.08f, 0.012f), 0.004f);
        yellowSign.AddBox(V(-5.03f, 1.54f, wallZ + 0.122f), V(0.22f, 0.055f, 0.012f), 0.004f);
        AddPart("PLC AI wall caution label", yellowSign, Vector3D<float>.Zero, Yellow, 0.10f, 0.55f,
            SurfaceDetail.None, 1f, "wall-sign");
    }

    private void BuildWorkbench()
    {
        // Steel worktop with edge trim and an inset rubber mat (node baseline stays at Y = 0).
        var bench = new MeshBuilder();
        bench.AddBox(V(0f, -0.0375f, 0f), V(6.0f, 0.075f, 4.05f), 0.022f);
        AddPart("PLC AI workbench", bench, Vector3D<float>.Zero, BenchColor, 0.40f, 0.45f,
            SurfaceDetail.PaintedMetal, 1f, "bench");

        var trim = new MeshBuilder();
        trim.AddBox(V(0f, -0.0375f, 2.035f), V(6.04f, 0.085f, 0.035f), 0.010f);
        trim.AddBox(V(0f, -0.0375f, -2.035f), V(6.04f, 0.085f, 0.035f), 0.010f);
        trim.AddBox(V(3.015f, -0.0375f, 0f), V(0.035f, 0.085f, 4.0f), 0.010f);
        trim.AddBox(V(-3.015f, -0.0375f, 0f), V(0.035f, 0.085f, 4.0f), 0.010f);
        AddPart("PLC AI bench trim", trim, Vector3D<float>.Zero, new Vector4D<float>(0.10f, 0.13f, 0.18f, 1f),
            0.58f, 0.38f, SurfaceDetail.PaintedMetal, 1f, "bench-trim");

        var mat = new MeshBuilder();
        mat.AddBox(V(0f, 0.002f, 0f), V(5.45f, 0.005f, 3.52f), 0.0f);
        AddPart("PLC AI bench mat", mat, Vector3D<float>.Zero, new Vector4D<float>(0.10f, 0.14f, 0.17f, 1f),
            0.0f, 0.90f, SurfaceDetail.Rubber, 2f, "bench-mat");

        float legTop = -0.14f;
        float legBottom = FloorY + 0.025f;
        float legHeight = legTop - legBottom;
        float legCenterY = (legTop + legBottom) * 0.5f;

        // T-slot aluminum extrusion frame: apron, six legs, feet, lower shelf frame.
        var frame = new MeshBuilder();
        frame.AddBox(V(0f, -0.115f, 1.80f), V(5.78f, 0.095f, 0.095f), 0.015f);
        frame.AddBox(V(0f, -0.115f, -1.80f), V(5.78f, 0.095f, 0.095f), 0.015f);
        frame.AddBox(V(2.79f, -0.115f, 0f), V(0.095f, 0.095f, 3.52f), 0.015f);
        frame.AddBox(V(-2.79f, -0.115f, 0f), V(0.095f, 0.095f, 3.52f), 0.015f);
        foreach (float lx in new[] { -2.74f, 0f, 2.74f })
        {
            foreach (float lz in new[] { -1.72f, 1.72f })
            {
                frame.AddBox(V(lx, legCenterY, lz), V(0.105f, legHeight, 0.105f), 0.014f);
                frame.AddBox(V(lx, legTop + 0.01f, lz), V(0.17f, 0.035f, 0.17f), 0.008f);
                frame.AddBox(V(lx, FloorY + 0.045f, lz), V(0.135f, 0.018f, 0.135f), 0.006f);
            }
        }
        // Lower shelf frame rails + diagonal braces.
        frame.AddBox(V(0f, -0.60f, 1.68f), V(5.42f, 0.055f, 0.055f), 0.010f);
        frame.AddBox(V(0f, -0.60f, -1.68f), V(5.42f, 0.055f, 0.055f), 0.010f);
        frame.AddBox(V(2.68f, -0.60f, 0f), V(0.055f, 0.055f, 3.30f), 0.010f);
        frame.AddBox(V(-2.68f, -0.60f, 0f), V(0.055f, 0.055f, 3.30f), 0.010f);
        frame.AddBar(V(-2.72f, -0.20f, -1.72f), V(-2.72f, -0.56f, -0.90f), 0.035f, 0.035f, 0.006f);
        frame.AddBar(V(2.72f, -0.20f, 1.72f), V(2.72f, -0.56f, 0.90f), 0.035f, 0.035f, 0.006f);
        AddPart("PLC AI bench frame", frame, Vector3D<float>.Zero, Aluminum, 0.84f, 0.30f,
            SurfaceDetail.BrushedMetal, 3f, "bench-frame");

        var feet = new MeshBuilder();
        foreach (float lx in new[] { -2.74f, 0f, 2.74f })
        {
            foreach (float lz in new[] { -1.72f, 1.72f })
                feet.AddCylinder(V(lx, FloorY + 0.014f, lz), 0.075f, 0.028f, 18, 0.005f);
        }
        AddPart("PLC AI bench feet", feet, Vector3D<float>.Zero, Rubber, 0.0f, 0.88f,
            SurfaceDetail.Rubber, 2f, "bench-feet");

        // Dark T-slot groove strips on the front/rear apron.
        var grooves = new MeshBuilder();
        foreach (float gy in new[] { -0.135f, -0.095f })
        {
            grooves.AddBox(V(0f, gy, 1.851f), V(5.45f, 0.014f, 0.008f), 0.002f);
            grooves.AddBox(V(0f, gy, -1.851f), V(5.45f, 0.014f, 0.008f), 0.002f);
        }
        AddPart("PLC AI bench apron grooves", grooves, Vector3D<float>.Zero, WallTrim, 0.25f, 0.60f,
            SurfaceDetail.None, 1f, "bench-grooves");

        // Lower shelf plate + plastic storage bins + drawer unit.
        var shelf = new MeshBuilder();
        shelf.AddBox(V(0f, -0.635f, 0f), V(5.38f, 0.03f, 3.28f), 0.01f);
        AddPart("PLC AI bench lower shelf", shelf, Vector3D<float>.Zero, new Vector4D<float>(0.24f, 0.28f, 0.34f, 1f),
            0.30f, 0.55f, SurfaceDetail.PaintedMetal, 1f, "bench-shelf");

        var bins = new MeshBuilder();
        foreach (float bx in new[] { 0.55f, 1.25f, 1.95f })
        {
            bins.AddBox(V(bx, -0.485f, 0.55f), V(0.62f, 0.27f, 0.52f), 0.022f);
            bins.AddBox(V(bx, -0.465f, 0.81f), V(0.58f, 0.20f, 0.03f), 0.008f);
            bins.AddBox(V(bx, -0.345f, 0.55f), V(0.65f, 0.035f, 0.55f), 0.010f);
        }
        AddPart("PLC AI bench storage bins", bins, Vector3D<float>.Zero, new Vector4D<float>(0.15f, 0.34f, 0.54f, 1f),
            0.15f, 0.52f, SurfaceDetail.PaintedMetal, 1.5f, "bench-bins");

        var drawerBody = new MeshBuilder();
        drawerBody.AddBox(V(-1.55f, -0.365f, -0.85f), V(0.86f, 0.54f, 0.62f), 0.018f);
        AddPart("PLC AI bench drawer unit", drawerBody, Vector3D<float>.Zero, new Vector4D<float>(0.25f, 0.30f, 0.37f, 1f),
            0.38f, 0.48f, SurfaceDetail.PaintedMetal, 1f, "bench-cabinet");

        var drawers = new MeshBuilder();
        var handles = new MeshBuilder();
        for (int i = 0; i < 3; i++)
        {
            float dy = -0.21f - i * 0.155f;
            drawers.AddBox(V(-1.55f, dy, -0.532f), V(0.78f, 0.135f, 0.03f), 0.010f);
            handles.AddBox(V(-1.55f, dy + 0.02f, -0.505f), V(0.34f, 0.022f, 0.03f), 0.006f);
            handles.AddBox(V(-1.72f, dy + 0.02f, -0.515f), V(0.022f, 0.022f, 0.03f), 0.004f);
            handles.AddBox(V(-1.38f, dy + 0.02f, -0.515f), V(0.022f, 0.022f, 0.03f), 0.004f);
        }
        AddPart("PLC AI bench drawers", drawers, Vector3D<float>.Zero, new Vector4D<float>(0.34f, 0.40f, 0.48f, 1f),
            0.40f, 0.44f, SurfaceDetail.PaintedMetal, 1f, "bench-drawers");
        AddPart("PLC AI bench drawer handles", handles, Vector3D<float>.Zero, Aluminum, 0.85f, 0.28f,
            SurfaceDetail.BrushedMetal, 3f, "bench-hardware");

        // Rear under-bench cable duct with a few cables.
        var duct = new MeshBuilder();
        duct.AddBox(V(-0.2f, -0.25f, -1.82f), V(3.4f, 0.055f, 0.09f), 0.01f);
        AddPart("PLC AI bench cable duct", duct, Vector3D<float>.Zero, new Vector4D<float>(0.30f, 0.35f, 0.42f, 1f),
            0.35f, 0.50f, SurfaceDetail.PaintedMetal, 1f, "bench-duct");
    }

    private void BuildBackgroundProps()
    {
        // Wooden pallet with cartons on the right-rear floor.
        var pallet = new MeshBuilder();
        float px = 4.15f, pz = -1.55f;
        float palletTop = FloorY + 0.16f;
        for (int i = 0; i < 5; i++)
        {
            float z = pz - 0.36f + i * 0.18f;
            pallet.AddBox(V(px, FloorY + 0.135f, z), V(1.05f, 0.035f, 0.13f), 0.008f);
        }
        foreach (float ox in new[] { -0.36f, 0f, 0.36f })
        {
            pallet.AddBox(V(px + ox, FloorY + 0.075f, pz), V(0.10f, 0.09f, 0.78f), 0.010f);
            pallet.AddBox(V(px + ox, FloorY + 0.035f, pz), V(0.16f, 0.07f, 0.22f), 0.008f);
        }
        pallet.AddBox(V(px, FloorY + 0.02f, pz - 0.33f), V(1.05f, 0.035f, 0.12f), 0.008f);
        pallet.AddBox(V(px, FloorY + 0.02f, pz + 0.33f), V(1.05f, 0.035f, 0.12f), 0.008f);
        AddPart("PLC AI background pallet", pallet, Vector3D<float>.Zero, Wood, 0.05f, 0.72f,
            SurfaceDetail.Wood, 2f, "background-pallet");

        var cartons = new MeshBuilder();
        var tapes = new MeshBuilder();
        void Carton(float cx, float cy, float cz, float sx, float sy, float sz)
        {
            cartons.AddBox(V(cx, cy, cz), V(sx, sy, sz), 0.016f);
            tapes.AddBox(V(cx, cy + sy * 0.5f + 0.004f, cz), V(sx * 0.98f, 0.007f, sz * 0.15f), 0.002f);
            tapes.AddBox(V(cx, cy + sy * 0.5f + 0.004f, cz), V(sx * 0.15f, 0.007f, sz * 0.98f), 0.002f);
        }
        Carton(px - 0.26f, palletTop + 0.18f, pz - 0.14f, 0.46f, 0.34f, 0.44f);
        Carton(px + 0.25f, palletTop + 0.16f, pz + 0.06f, 0.42f, 0.30f, 0.40f);
        Carton(px - 0.02f, palletTop + 0.50f, pz - 0.02f, 0.38f, 0.27f, 0.36f);
        AddPart("PLC AI background cartons", cartons, Vector3D<float>.Zero, Cardboard, 0.0f, 0.82f,
            SurfaceDetail.Cardboard, 2.5f, "background-cartons");
        AddPart("PLC AI background carton tape", tapes, Vector3D<float>.Zero, Tape, 0.0f, 0.68f,
            SurfaceDetail.None, 2f, "background-carton-tape");

        // Yellow/black safety bollards near the front floor corners.
        var bollards = new MeshBuilder();
        var bands = new MeshBuilder();
        foreach (float bx in new[] { -3.35f, 3.35f })
        {
            float bz = 2.62f;
            bollards.AddCylinder(V(bx, FloorY + 0.30f, bz), 0.075f, 0.56f, 20, 0.012f);
            bollards.AddCylinder(V(bx, FloorY + 0.02f, bz), 0.13f, 0.035f, 20, 0.006f);
            bands.AddCylinder(V(bx, FloorY + 0.36f, bz), 0.078f, 0.075f, 20, 0.003f);
            bands.AddCylinder(V(bx, FloorY + 0.54f, bz), 0.078f, 0.060f, 20, 0.003f);
        }
        AddPart("PLC AI safety bollards", bollards, Vector3D<float>.Zero, Yellow, 0.20f, 0.48f,
            SurfaceDetail.PaintedMetal, 1.5f, "bollards");
        AddPart("PLC AI bollard bands", bands, Vector3D<float>.Zero, new Vector4D<float>(0.06f, 0.07f, 0.08f, 1f),
            0.10f, 0.55f, SurfaceDetail.PaintedMetal, 1f, "bollard-bands");
    }

    private static void ApplyStageLighting(SceneService scene)
    {
        LightingData lighting = scene.Scene.Lighting;
        lighting.Ambient.Intensity = 0.46f;
        lighting.Ambient.Color = new Vector3D<float>(0.52f, 0.58f, 0.68f);
        lighting.DirectionalLight = new DirectionalLight
        {
            Name = "PLC AI Key",
            Enabled = true,
            Direction = Vector3D.Normalize(new Vector3D<float>(0.58f, -0.62f, -0.42f)),
            Color = new Vector3D<float>(1.0f, 0.88f, 0.72f),
            Intensity = 4.2f,
            CastShadows = true,
            ShadowStrength = 0.90f
        };
        lighting.PointLights.Clear();
        lighting.SpotLights.Clear();
        lighting.PointLights.Add(new PointLight
        {
            Name = "PLC AI Cool Fill",
            Position = new Vector3D<float>(-2.4f, 2.2f, 2.4f),
            Color = new Vector3D<float>(0.72f, 0.84f, 1.0f),
            Intensity = 2.6f,
            Constant = 1f,
            Linear = 0.09f,
            Quadratic = 0.030f,
            Distance = 34f
        });
        lighting.PointLights.Add(new PointLight
        {
            Name = "PLC AI Warm Fill",
            Position = new Vector3D<float>(2.6f, 2.0f, 2.1f),
            Color = new Vector3D<float>(1.0f, 0.78f, 0.56f),
            Intensity = 2.0f,
            Constant = 1f,
            Linear = 0.09f,
            Quadratic = 0.030f,
            Distance = 34f
        });
    }

    private PlcCameraPose ComputeCameraPose(PlcModelCamera? camera, float minX, float minY, float minZ, float maxX, float maxY, float maxZ)
    {
        bool hasBounds = maxX >= minX;
        float cx = hasBounds ? (minX + maxX) * 0.5f : 0f;
        float cy = hasBounds ? (minY + maxY) * 0.5f : 0.4f;
        float cz = hasBounds ? (minZ + maxZ) * 0.5f : 0f;
        float span = hasBounds
            ? MathF.Max(MathF.Max(maxX - minX, maxY - minY), maxZ - minZ)
            : 1.5f;
        float autoDistance = Math.Clamp(span * 2.35f + 2.2f, 5.0f, 22f);
        float targetX = cx, targetY = MathF.Max(cy, 0.15f), targetZ = cz;
        if (camera?.Target is { Length: >= 3 } t)
        {
            targetX = (float)t[0];
            targetY = (float)t[1];
            targetZ = (float)t[2];
        }
        return new PlcCameraPose(
            new Vector3D<float>(targetX, targetY, targetZ),
            (float)(camera?.Distance ?? autoDistance),
            (float)(camera?.PitchDegrees ?? -20.0),
            (float)(camera?.YawDegrees ?? -145.0));
    }

    // ---- Node geometry -------------------------------------------------------------------------------------------

    private NodeVisual BuildNode(PlcModelNode node, double[] position, double[] size, Quaternion<float> baseRotation)
    {
        PlcModelSpecNormalizer.TryParseColor(node.Color, out Vector4D<float> color);
        var mesh = new MeshBuilder();
        float sx = (float)size[0], sy = (float)size[1], sz = (float)size[2];
        switch (node.Shape)
        {
            case "cylinder":
            {
                float radius = (sx + sz) * 0.25f;
                mesh.AddCylinder(Vector3D<float>.Zero, radius, sy, 28, MathF.Min(radius * 0.08f, sy * 0.08f));
                break;
            }
            case "sphere":
                mesh.AddSphere(Vector3D<float>.Zero, (sx + sy + sz) / 6f, 20, 14);
                break;
            case "cone":
            {
                float radius = (sx + sz) * 0.25f;
                float half = sy * 0.5f;
                var profile = new List<(float R, float Y)>
                {
                    (0f, -half), (radius, -half), (radius * 0.82f, half * 0.55f), (0f, half)
                };
                mesh.AddLathe(profile, 28);
                break;
            }
            case "torus":
            {
                float outer = MathF.Max(sx, sz) * 0.5f;
                float mainRadius = outer * 0.68f;
                float tubeRadius = Math.Clamp(sy * 0.5f, 0.02f, mainRadius * 0.8f);
                mesh.AddTorus(Vector3D<float>.Zero, mainRadius, tubeRadius, 28, 12);
                break;
            }
            case "prism":
            {
                float radius = (sx + sz) * 0.25f;
                mesh.AddPrismY(Vector3D<float>.Zero, node.Sides ?? 6, radius, sy);
                break;
            }
            case "tube":
            {
                float outer = (sx + sz) * 0.25f;
                mesh.AddTube(Vector3D<float>.Zero, outer, outer * 0.62f, sy, 28);
                break;
            }
            case "screen":
                BuildScreenMesh(mesh, sx, sy, sz);
                break;
            case "vent":
                BuildVentMesh(mesh, sx, sy, sz);
                break;
            case "gear":
                BuildGearMesh(mesh, sx, sy, sz, node.Sides ?? 12);
                break;
            case "hose":
                BuildHoseMesh(mesh, sx, sy, sz);
                break;
            case "frame":
                BuildFrameMesh(mesh, sx, sy, sz);
                break;
            case "pallet":
                BuildPalletMesh(mesh, sx, sy, sz);
                break;
            case "button":
                BuildButtonMesh(mesh, sx, sy, sz);
                break;
            default:
            {
                float bevel = Math.Clamp(MathF.Min(sx, MathF.Min(sy, sz)) * 0.07f, 0.002f, 0.035f);
                mesh.AddBox(Vector3D<float>.Zero, new Vector3D<float>(sx, sy, sz), bevel);
                break;
            }
        }

        float baseEmissive = (float)(node.Emissive ?? 0.0);
        var material = new Material
        {
            Name = $"PlcNode_{node.Id}_static",
            Albedo = color,
            Metallic = (float)(node.Metallic ?? 0.25),
            Roughness = (float)(node.Roughness ?? 0.55),
            Detail = MapDetail(node.Detail),
            DetailScale = 2f,
            Emissive = baseEmissive > 0f ? new Vector3D<float>(color.X, color.Y, color.Z) : Vector3D<float>.Zero,
            EmissiveIntensity = baseEmissive
        };
        var sceneObject = new SceneObject
        {
            Name = string.IsNullOrWhiteSpace(node.Name) ? node.Id ?? "node" : node.Name!,
            MeshBlueprint = mesh.Build(),
            Material = material
        };
        sceneObject.Transform.Position = new Vector3D<float>((float)position[0], (float)position[1], (float)position[2]);
        sceneObject.Transform.Rotation = baseRotation;
        sceneObject.SetCustomProperty(DynamicMarker, "1");
        sceneObject.SetCustomProperty(RoleProperty, ModelNodeRole);
        sceneObject.SetCustomProperty(NodeIdProperty, node.Id!);
        var vm = new SceneObjectViewModel(sceneObject);
        _scene.AddExisting(vm);
        _roots.Add(vm);

        string? bindMode = node.BindMode;
        if (bindMode == null)
        {
            if (node.BindRegister != null)
                bindMode = node.SpinDegreesPerUnit != null ? "spin" : "emissive";
            else if (node.BindBit != null)
            {
                if (node.SpinDegreesPerUnit != null) bindMode = "spin";
                else if (node.Visible == false) bindMode = "visible";
                else bindMode = "emissive";
            }
        }

        return new NodeVisual
        {
            Node = node,
            ViewModel = vm,
            Color = color,
            BaseRotation = baseRotation,
            BaseVisible = node.Visible ?? true,
            BindMode = bindMode
        };
    }

    // ---- Composite procedural shapes -----------------------------------------------------------------------------

    private static void BuildScreenMesh(MeshBuilder mesh, float sx, float sy, float sz)
    {
        float f = Math.Clamp(MathF.Min(sx, sy) * 0.055f, 0.008f, 0.022f);
        float depth = Math.Max(sz, 0.012f);
        float innerW = Math.Max(0.01f, sx - 2f);
        float innerH = Math.Max(0.01f, sy - 2f);
        mesh.AddBox(V(0f, sy * 0.5f - f * 0.5f, 0f), V(sx, f, depth), f * 0.25f);
        mesh.AddBox(V(0f, -sy * 0.5f + f * 0.5f, 0f), V(sx, f, depth), f * 0.25f);
        mesh.AddBox(V(-sx * 0.5f + f * 0.5f, 0f, 0f), V(f, innerH, depth), f * 0.25f);
        mesh.AddBox(V(sx * 0.5f - f * 0.5f, 0f, 0f), V(f, innerH, depth), f * 0.25f);
        mesh.AddBox(V(0f, 0f, -depth * 0.18f), V(innerW, innerH, depth * 0.55f), f * 0.15f);
        // Small touch-button strip on the lower bezel.
        for (int i = -1; i <= 1; i++)
            mesh.AddBox(V(i * sx * 0.10f, -sy * 0.5f + f * 0.5f, depth * 0.5f + 0.002f), V(f * 0.45f, f * 0.30f, 0.005f), 0.001f);
    }

    private static void BuildVentMesh(MeshBuilder mesh, float sx, float sy, float sz)
    {
        float f = Math.Clamp(MathF.Min(sx, sy) * 0.06f, 0.005f, 0.016f);
        float depth = Math.Max(sz, 0.012f);
        float innerW = Math.Max(0.01f, sx - 2f);
        float innerH = Math.Max(0.01f, sy - 2f);
        mesh.AddBox(V(0f, sy * 0.5f - f * 0.5f, 0f), V(sx, f, depth), f * 0.2f);
        mesh.AddBox(V(0f, -sy * 0.5f + f * 0.5f, 0f), V(sx, f, depth), f * 0.2f);
        mesh.AddBox(V(-sx * 0.5f + f * 0.5f, 0f, 0f), V(f, innerH, depth), f * 0.2f);
        mesh.AddBox(V(sx * 0.5f - f * 0.5f, 0f, 0f), V(f, innerH, depth), f * 0.2f);
        mesh.AddBox(V(0f, 0f, -depth * 0.22f), V(innerW, innerH, depth * 0.40f), f * 0.15f);
        int slats = Math.Clamp((int)(sy / 0.028f), 4, 10);
        float step = innerH / slats;
        float slatH = step * 0.55f;
        float slatD = depth * 0.55f;
        const float tilt = -25f * MathF.PI / 180f;
        for (int i = 0; i < slats; i++)
        {
            float y = -innerH * 0.5f + step * (i + 0.5f);
            Matrix4X4<float> xf = Matrix4X4.CreateRotationX(tilt) * Matrix4X4.CreateTranslation(0f, y, depth * 0.20f);
            mesh.AddBox(Vector3D<float>.Zero, V(innerW * 0.97f, slatH, slatD), slatH * 0.2f, xf);
        }
    }

    private static void BuildGearMesh(MeshBuilder mesh, float sx, float sy, float sz, int sides)
    {
        float r = (sx + sz) * 0.25f;
        float h = Math.Max(sy, 0.02f);
        int teeth = Math.Clamp(sides, 8, 24);
        float bevel = MathF.Min(r * 0.05f, h * 0.08f);
        mesh.AddCylinder(Vector3D<float>.Zero, r * 0.28f, h * 1.15f, 18, bevel);
        mesh.AddTube(Vector3D<float>.Zero, r * 0.86f, r * 0.64f, h, 32);
        for (int k = 0; k < 6; k++)
        {
            float angle = k * MathF.PI / 3f;
            Matrix4X4<float> xf = Matrix4X4.CreateRotationY(-angle) *
                                  Matrix4X4.CreateTranslation(MathF.Cos(angle) * r * 0.47f, 0f, MathF.Sin(angle) * r * 0.47f);
            mesh.AddBox(Vector3D<float>.Zero, V(r * 0.44f, h * 0.52f, r * 0.11f), h * 0.05f, xf);
        }
        float toothDepth = r * 0.31f;
        float toothWidth = MathF.Min(r * 0.26f, 2f * MathF.PI * r / teeth * 0.55f);
        for (int t = 0; t < teeth; t++)
        {
            float angle = 2f * MathF.PI * t / teeth;
            Matrix4X4<float> xf = Matrix4X4.CreateRotationY(-angle) *
                                  Matrix4X4.CreateTranslation(MathF.Cos(angle) * r * 0.92f, 0f, MathF.Sin(angle) * r * 0.92f);
            mesh.AddBox(Vector3D<float>.Zero, V(toothDepth, h, toothWidth), h * 0.06f, xf);
        }
    }

    private static void BuildHoseMesh(MeshBuilder mesh, float sx, float sy, float sz)
    {
        int points = 18;
        var path = new List<Vector3D<float>>(points + 1);
        for (int i = 0; i <= points; i++)
        {
            float t = i / (float)points;
            float x = -sx * 0.5f + sx * t;
            float y = sy * 0.18f - MathF.Sin(t * MathF.PI) * sy * 0.68f;
            float z = MathF.Sin(t * MathF.PI * 2f) * sz * 0.45f;
            path.Add(V(x, y, z));
        }
        float radius = Math.Clamp(sz * 0.28f, 0.007f, 0.08f);
        mesh.AddTubePath(path, radius, 10, true);
    }

    private static void BuildFrameMesh(MeshBuilder mesh, float sx, float sy, float sz)
    {
        float t = Math.Clamp(MathF.Min(sx, MathF.Min(sy, sz)) * 0.085f, 0.015f, 0.055f);
        float bevel = t * 0.22f;
        if (sy <= t * 2.2f)
        {
            // Flat rectangular frame in the XZ plane (cable tray, rack, window frame).
            float h = Math.Max(sy, 0.012f);
            mesh.AddBox(V(0f, 0f, sz * 0.5f - t * 0.5f), V(sx, h, t), bevel);
            mesh.AddBox(V(0f, 0f, -sz * 0.5f + t * 0.5f), V(sx, h, t), bevel);
            mesh.AddBox(V(-sx * 0.5f + t * 0.5f, 0f, 0f), V(t, h, Math.Max(0.01f, sz - 2f * t)), bevel);
            mesh.AddBox(V(sx * 0.5f - t * 0.5f, 0f, 0f), V(t, h, Math.Max(0.01f, sz - 2f * t)), bevel);
            return;
        }
        float inner = Math.Max(0.01f, sz - 2f * t);
        foreach (float sxs in new[] { -1f, 1f })
        {
            foreach (float szs in new[] { -1f, 1f })
                mesh.AddBox(V(sxs * (sx * 0.5f - t * 0.5f), 0f, szs * (sz * 0.5f - t * 0.5f)), V(t, sy, t), bevel);
        }
        foreach (float sys in new[] { -1f, 1f })
        {
            float y = sys * (sy * 0.5f - t * 0.5f);
            foreach (float szs in new[] { -1f, 1f })
                mesh.AddBox(V(0f, y, szs * (sz * 0.5f - t * 0.5f)), V(sx, t, t), bevel);
            foreach (float sxs in new[] { -1f, 1f })
                mesh.AddBox(V(sxs * (sx * 0.5f - t * 0.5f), y, 0f), V(t, t, inner), bevel);
        }
    }

    private static void BuildPalletMesh(MeshBuilder mesh, float sx, float sy, float sz)
    {
        float board = Math.Clamp(sy * 0.16f, 0.018f, 0.045f);
        float topY = sy * 0.5f - board * 0.5f;
        float botY = -sy * 0.5f + board * 0.5f;
        float innerH = Math.Max(0.01f, sy - 2f * board);
        int deck = 5;
        float gap = sz * 0.025f;
        float deckD = (sz - gap * (deck - 1)) / deck;
        for (int k = 0; k < deck; k++)
        {
            float z = -sz * 0.5f + deckD * 0.5f + k * (deckD + gap);
            mesh.AddBox(V(0f, topY, z), V(sx, board, deckD), board * 0.15f);
        }
        foreach (float ox in new[] { -0.34f, 0f, 0.34f })
            mesh.AddBox(V(ox * sx, 0f, 0f), V(board * 1.3f, innerH, sz * 0.96f), board * 0.12f);
        foreach (float oz in new[] { -0.36f, 0f, 0.36f })
            mesh.AddBox(V(0f, botY, oz * sz), V(sx, board, sz * 0.16f), board * 0.15f);
    }

    private static void BuildButtonMesh(MeshBuilder mesh, float sx, float sy, float sz)
    {
        float r = MathF.Max(0.01f, MathF.Min(sx, sy) * 0.5f);
        float depth = Math.Max(sz, 0.012f);
        // Base flange, protruding cap and flat bezel ring facing +Z.
        mesh.AddCylinder(Vector3D<float>.Zero, r, depth * 0.55f, 22, depth * 0.06f,
            MeshBuilder.Rigid(0f, 0f, -depth * 0.12f, pitchDeg: 90f));
        mesh.AddCylinder(Vector3D<float>.Zero, r * 0.72f, depth * 0.55f, 22, depth * 0.06f,
            MeshBuilder.Rigid(0f, 0f, depth * 0.16f, pitchDeg: 90f));
        mesh.AddTorus(Vector3D<float>.Zero, r * 0.84f, MathF.Max(0.005f, r * 0.16f), 24, 10,
            MeshBuilder.Rigid(0f, 0f, depth * 0.04f, pitchDeg: 90f));
    }

    private SceneObjectViewModel AddPart(string name, MeshBuilder builder, Vector3D<float> position, Vector4D<float> albedo,
        float metallic, float roughness, SurfaceDetail detail, float detailScale, string role, float emissiveIntensity = 0f)
    {
        var material = new Material
        {
            Name = "PlcStudio_" + role,
            Albedo = albedo,
            Metallic = metallic,
            Roughness = roughness,
            Detail = detail,
            DetailScale = detailScale,
            Emissive = emissiveIntensity > 0f ? new Vector3D<float>(albedo.X, albedo.Y, albedo.Z) : Vector3D<float>.Zero,
            EmissiveIntensity = emissiveIntensity
        };
        var sceneObject = new SceneObject
        {
            Name = name,
            MeshBlueprint = builder.Build(),
            Material = material
        };
        sceneObject.Transform.Position = position;
        sceneObject.SetCustomProperty(RoleProperty, role);
        var vm = new SceneObjectViewModel(sceneObject);
        _scene.AddExisting(vm);
        _roots.Add(vm);
        return vm;
    }

    private static Quaternion<float> EulerDegreesToQuaternion(double[] rotation)
    {
        const double d2r = Math.PI / 180.0;
        return Quaternion<float>.CreateFromYawPitchRoll(
            (float)(rotation[1] * d2r), (float)(rotation[0] * d2r), (float)(rotation[2] * d2r));
    }

    private static SurfaceDetail MapDetail(string? detail) => detail switch
    {
        "brushedmetal" => SurfaceDetail.BrushedMetal,
        "paintedmetal" => SurfaceDetail.PaintedMetal,
        "concrete" => SurfaceDetail.Concrete,
        "cardboard" => SurfaceDetail.Cardboard,
        "wood" => SurfaceDetail.Wood,
        "rubber" => SurfaceDetail.Rubber,
        "screen" => SurfaceDetail.Screen,
        "epoxyfloor" => SurfaceDetail.EpoxyFloor,
        "windowglass" => SurfaceDetail.WindowGlass,
        _ => SurfaceDetail.None
    };

    private static Vector3D<float> V(float x, float y, float z) => new(x, y, z);
}
