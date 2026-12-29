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
/// Builds a 3D presentation for an AI-generated <see cref="PlcModelSpec"/> and animates its bound nodes from a
/// reconstructed <see cref="PlcLocalState"/>. Every node is generated procedurally from <see cref="MeshBuilder"/>
/// primitives (box, cylinder, sphere, cone, torus, prism, tube) on a studio workbench with epoxy floor and a
/// three-light rig. No scene is pre-authored: the node list comes entirely from the model spec. UI-free and
/// deterministic so tests can assert node counts, transforms, visibility and emissive state headlessly.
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

    /// <summary>Normalizes the spec, rebuilds the whole scene and applies the all-OFF state at t = 0.</summary>
    public void Build(PlcModelSpec? spec)
    {
        Clear();
        PlcModelSpec normalized = PlcModelSpecNormalizer.Normalize(spec, out IReadOnlyList<string> warnings);
        Warnings = warnings;
        Model = normalized;

        BuildStage(normalized);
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

    // ---- Stage & lighting ----------------------------------------------------------------------------------------

    private void BuildStage(PlcModelSpec model)
    {
        var floor = new MeshBuilder();
        floor.AddBox(new Vector3D<float>(0f, FloorY - 0.02f, 0f), new Vector3D<float>(11.5f, 0.04f, 8.0f), 0f);
        AddPart("PLC AI studio floor", floor, Vector3D<float>.Zero, FloorColor, 0.05f, 0.55f,
            SurfaceDetail.EpoxyFloor, 0.5f, "floor");

        var bench = new MeshBuilder();
        bench.AddBox(new Vector3D<float>(0f, -0.035f, 0f), new Vector3D<float>(5.6f, 0.07f, 3.7f), 0.016f);
        AddPart("PLC AI workbench", bench, Vector3D<float>.Zero, BenchColor, 0.35f, 0.50f,
            SurfaceDetail.PaintedMetal, 1f, "bench");

        float legTop = -0.07f;
        float legHeight = legTop - (FloorY + 0.02f);
        float legCenterY = (legTop + FloorY + 0.02f) * 0.5f;
        var frame = new MeshBuilder();
        foreach (float lx in new[] { -2.52f, 2.52f })
        {
            foreach (float lz in new[] { -1.62f, 1.62f })
            {
                frame.AddBox(new Vector3D<float>(lx, legCenterY, lz), new Vector3D<float>(0.09f, legHeight, 0.09f), 0.012f);
                frame.AddBox(new Vector3D<float>(lx, FloorY + 0.024f, lz), new Vector3D<float>(0.13f, 0.028f, 0.13f), 0.008f);
            }
        }
        AddPart("PLC AI bench frame", frame, Vector3D<float>.Zero, Aluminum, 0.82f, 0.32f,
            SurfaceDetail.BrushedMetal, 3f, "bench-frame");
    }

    private static void ApplyStageLighting(SceneService scene)
    {
        LightingData lighting = scene.Scene.Lighting;
        lighting.Ambient.Intensity = 0.42f;
        lighting.Ambient.Color = new Vector3D<float>(0.50f, 0.55f, 0.65f);
        lighting.DirectionalLight = new DirectionalLight
        {
            Name = "PLC AI Key",
            Enabled = true,
            Direction = Vector3D.Normalize(new Vector3D<float>(0.58f, -0.62f, -0.42f)),
            Color = new Vector3D<float>(1.0f, 0.88f, 0.72f),
            Intensity = 4.0f,
            CastShadows = true,
            ShadowStrength = 0.90f
        };
        lighting.PointLights.Clear();
        lighting.SpotLights.Clear();
        lighting.PointLights.Add(new PointLight
        {
            Name = "PLC AI Cool Fill",
            Position = new Vector3D<float>(-2.2f, 2.0f, 2.2f),
            Color = new Vector3D<float>(0.72f, 0.84f, 1.0f),
            Intensity = 2.4f,
            Constant = 1f,
            Linear = 0.09f,
            Quadratic = 0.032f,
            Distance = 32f
        });
        lighting.PointLights.Add(new PointLight
        {
            Name = "PLC AI Warm Fill",
            Position = new Vector3D<float>(2.4f, 1.8f, 1.9f),
            Color = new Vector3D<float>(1.0f, 0.78f, 0.56f),
            Intensity = 1.8f,
            Constant = 1f,
            Linear = 0.09f,
            Quadratic = 0.032f,
            Distance = 32f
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
        float autoDistance = Math.Clamp(span * 2.35f + 2.2f, 4.5f, 22f);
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
            default:
            {
                float bevel = Math.Clamp(MathF.Min(sx, MathF.Min(sy, sz)) * 0.06f, 0.002f, 0.03f);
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

    private SceneObjectViewModel AddPart(string name, MeshBuilder builder, Vector3D<float> position, Vector4D<float> albedo,
        float metallic, float roughness, SurfaceDetail detail, float detailScale, string role)
    {
        var material = new Material
        {
            Name = "PlcStudio_" + role,
            Albedo = albedo,
            Metallic = metallic,
            Roughness = roughness,
            Detail = detail,
            DetailScale = detailScale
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
}
