using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Silk.NET.Maths;
using VirtualPathCore.Models.Plc;
using VirtualPathCore.Services;
using VirtualPathCore.Services.Plc;
using Xunit;

namespace VirtualPathCore.Tests;

public class PlcModelSceneBuilderTests
{
    private static PlcModelNode Node(string? id, string shape, double[]? position = null, double[]? size = null,
        string? color = "#7C8794", string? bindBit = null, string? bindRegister = null, string? bindMode = null,
        double? spin = null, double? emissiveWhenOn = null, bool? visible = true, double[]? rotation = null,
        double? emissive = null) => new(
        Id: id, Name: id, Shape: shape, Position: position ?? new[] { 0.0, 0.5, 0.0 }, Size: size ?? new[] { 0.4, 0.4, 0.4 },
        Rotation: rotation ?? new[] { 0.0, 0.0, 0.0 }, Color: color, Metallic: 0.4, Roughness: 0.5, Emissive: emissive,
        Detail: "paintedmetal", Visible: visible, BindBit: bindBit, BindRegister: bindRegister,
        SpinDegreesPerUnit: spin, EmissiveWhenOn: emissiveWhenOn, Sides: 6, BindMode: bindMode);

    [Fact]
    public void Normalize_RepairsInvalidNodesAndReportsWarnings()
    {
        var spec = new PlcModelSpec("  Test Model  ", "desc", new List<PlcModelNode>
        {
            null!,
            Node("lamp", "sphere", color: "not-a-color", bindBit: "Q999", bindMode: "blink"),
            Node("dup", "cube", position: new[] { 500.0, 0.5, 0.0 }, size: new[] { 0.0, -2.0, 100.0 }, rotation: new double[] { double.NaN, 0, 0 }),
            Node("dup", "unknown-shape"),
            Node("prism", "pyramid", bindRegister: "D2000"),
            Node("bad-mode", "box", bindMode: "spin"),
            new PlcModelNode()
        });

        PlcModelSpec normalized = PlcModelSpecNormalizer.Normalize(spec, out IReadOnlyList<string> warnings);

        Assert.Equal("Test Model", normalized.Name);
        Assert.Equal(6, normalized.Nodes!.Count); // the null entry is skipped
        Assert.Contains(warnings, w => w.Contains("null node skipped"));
        Assert.Contains(warnings, w => w.Contains("unsupported shape"));
        Assert.Contains(warnings, w => w.Contains("clamped"));
        Assert.Contains(warnings, w => w.Contains("duplicate node ids"));
        Assert.Contains(warnings, w => w.Contains("bit index out of range"));
        Assert.Contains(warnings, w => w.Contains("unsupported bind mode"));
        Assert.Contains(warnings, w => w.Contains("invalid register address"));
        Assert.Contains(warnings, w => w.Contains("no bindBit or bindRegister"));

        PlcModelNode lamp = normalized.Nodes[0];
        Assert.Equal("lamp", lamp.Id);
        Assert.Equal("sphere", lamp.Shape);
        Assert.Equal(PlcModelSpecNormalizer.DefaultColorHex, lamp.Color);
        Assert.Null(lamp.BindBit); // Q999 out of range
        Assert.Null(lamp.BindMode); // invalid mode repaired

        PlcModelNode dup1 = normalized.Nodes[1];
        Assert.Equal("dup", dup1.Id);
        Assert.Equal("box", dup1.Shape); // cube alias
        Assert.Equal(25.0, dup1.Position![0]);
        Assert.Equal(0.5, dup1.Position[1]);
        Assert.Equal(0.5, dup1.Size![0]); // zero size falls back to the shape default
        Assert.Equal(0.004, dup1.Size[1]);
        Assert.Equal(12.0, dup1.Size[2]);
        Assert.All(dup1.Position!, p => Assert.False(double.IsNaN(p)));
        Assert.Equal(0.0, dup1.Rotation![0]); // NaN -> default 0

        PlcModelNode dup2 = normalized.Nodes[2];
        Assert.Equal("dup-2", dup2.Id);
        Assert.Equal("box", dup2.Shape);
        Assert.Equal("cone", normalized.Nodes[3].Shape); // pyramid alias
        Assert.Null(normalized.Nodes[3].BindRegister);
        Assert.Equal("prism", normalized.Nodes[3].Name);
        Assert.Equal("node-7", normalized.Nodes[5].Id); // empty node gets index-derived id
        Assert.Null(normalized.Camera);
    }

    [Fact]
    public void Normalize_MapsDetailedShapeAliases()
    {
        var spec = new PlcModelSpec("Aliases", null, new List<PlcModelNode>
        {
            Node("a", "monitor"), Node("b", "louver"), Node("c", "cog"),
            Node("d", "cable"), Node("e", "rack"), Node("f", "skid"), Node("g", "hmi")
        }, null);
        PlcModelSpec normalized = PlcModelSpecNormalizer.Normalize(spec, out IReadOnlyList<string> warnings);
        Assert.Empty(warnings);
        Assert.Equal(new[] { "screen", "vent", "gear", "hose", "frame", "pallet", "screen" },
            normalized.Nodes!.Select(n => n.Shape).ToArray());
        foreach (string shape in new[] { "screen", "vent", "gear", "hose", "frame", "pallet", "button" })
            Assert.Contains(shape, PlcModelSpecNormalizer.SupportedShapes);
    }

    [Fact]
    public void Normalize_HandlesNullAndTruncatesExcessiveNodes()
    {
        PlcModelSpec empty = PlcModelSpecNormalizer.Normalize(null, out IReadOnlyList<string> warnings);
        Assert.Equal("Empty Stage", empty.Name);
        Assert.Empty(empty.Nodes!);
        Assert.Empty(warnings);

        var many = new PlcModelSpec("Many", null, Enumerable.Range(0, 320)
            .Select(i => Node($"n{i}", "box", position: new[] { (double)(i % 10), 0.2, 0.0 })).ToList(), null);
        PlcModelSpec normalized = PlcModelSpecNormalizer.Normalize(many, out warnings);
        Assert.Equal(260, PlcModelSpecNormalizer.MaxNodes);
        Assert.Equal(PlcModelSpecNormalizer.MaxNodes, normalized.Nodes!.Count);
        Assert.Contains(warnings, w => w.Contains("only the first 260"));
    }

    [Theory]
    [InlineData("box")]
    [InlineData("cylinder")]
    [InlineData("sphere")]
    [InlineData("cone")]
    [InlineData("torus")]
    [InlineData("prism")]
    [InlineData("tube")]
    [InlineData("screen")]
    [InlineData("vent")]
    [InlineData("gear")]
    [InlineData("hose")]
    [InlineData("frame")]
    [InlineData("pallet")]
    [InlineData("button")]
    public void Build_CreatesStageAndEverySupportedShape(string shape)
    {
        var scene = new SceneService();
        var builder = new PlcModelSceneBuilder(scene);
        var spec = new PlcModelSpec("Shape test", null, new List<PlcModelNode>
        {
            Node("part", shape, position: new[] { 0.0, 0.5, 0.0 }, size: new[] { 0.6, 0.8, 0.5 }, color: "#3B82F6")
        });
        builder.Build(spec);
        Assert.True(builder.IsBuilt);
        Assert.Equal(1, builder.NodeCount);
        Assert.Equal(builder.TotalObjectCount, scene.SceneObjects.Count);
        Assert.True(builder.StageObjectCount >= 20, $"Expected a detailed industrial stage, found {builder.StageObjectCount} parts.");
        Assert.Equal(builder.StageObjectCount + 1, builder.TotalObjectCount);
        Assert.True(builder.TotalTriangleCount > 8000);
    }

    [Fact]
    public void Build_GeneratesUniqueIdsFromDuplicates_AndStageIsEmptyForNullModel()
    {
        var scene = new SceneService();
        var builder = new PlcModelSceneBuilder(scene);
        builder.Build(new PlcModelSpec("Dupes", null, new List<PlcModelNode>
        {
            Node("node", "box"), Node("node", "sphere"), Node(null, "cylinder", position: new[] { 1.0, 0.5, 0.0 })
        }, null));
        Assert.Equal(3, builder.NodeCount);
        Assert.NotNull(builder.FindNode("node"));
        Assert.NotNull(builder.FindNode("node-2"));
        Assert.NotNull(builder.FindNode("node-3"));
        Assert.Equal(3, builder.NodeObjects.Select(n => n.SceneObject.GetCustomProperty<string>(PlcModelSceneBuilder.NodeIdProperty)).Distinct().Count());
        Assert.True(builder.TotalTriangleCount > 100);
        Assert.NotNull(builder.FindObjectByRole("floor"));
        Assert.NotNull(builder.FindObjectByRole("floor-seams"));
        Assert.NotNull(builder.FindObjectByRole("floor-safety"));
        Assert.NotNull(builder.FindObjectByRole("bench"));
        Assert.NotNull(builder.FindObjectByRole("bench-frame"));
        Assert.NotNull(builder.FindObjectByRole("bench-mat"));
        Assert.NotNull(builder.FindObjectByRole("wall-panels"));
        Assert.NotNull(builder.FindObjectByRole("window-glass"));
        Assert.NotNull(builder.FindObjectByRole("wall-columns"));
        Assert.NotNull(builder.FindObjectByRole("background-pallet"));
        Assert.NotNull(builder.FindObjectByRole("bollards"));
        Assert.True(builder.CameraPose.Distance >= 4.5f);
        foreach (var vm in builder.NodeObjects)
            Assert.Equal("1", vm.SceneObject.GetCustomProperty<string>(PlcModelSceneBuilder.DynamicMarker));

        builder.Build(new PlcModelSpec("Empty", null, new List<PlcModelNode>(), null));
        Assert.Equal(0, builder.NodeCount);
        Assert.Equal(builder.StageObjectCount, builder.TotalObjectCount);
        Assert.True(builder.StageObjectCount >= 20);
        Assert.True(builder.TotalTriangleCount > 5000);
    }

    [Fact]
    public void ApplyState_AnimatesEmissiveVisibleSpinNodes_AndLeavesStaticNodesUntouched()
    {
        var scene = new SceneService();
        var builder = new PlcModelSceneBuilder(scene);
        var model = new PlcModelSpec("Animated", null, new List<PlcModelNode>
        {
            Node("lamp", "sphere", position: new[] { -1.0, 1.2, 0.0 }, color: "#22C55E", bindBit: "Q0", bindMode: "emissive", emissiveWhenOn: 2.5),
            Node("door", "box", position: new[] { 0.0, 0.5, 0.0 }, bindBit: "Q1", bindMode: "visible"),
            Node("roller", "cylinder", position: new[] { 1.0, 0.4, 0.0 }, bindRegister: "D0", bindMode: "spin", spin: 90),
            Node("fan", "box", position: new[] { 2.0, 0.8, 0.0 }, bindBit: "Q2", bindMode: "spin", spin: 360),
            Node("hidden-static", "box", position: new[] { -2.0, 0.2, 0.0 }, visible: false),
            Node("reg-lamp", "sphere", position: new[] { 2.0, 0.4, 0.0 }, color: "#F59E0B", bindRegister: "D1", emissiveWhenOn: 1.7)
        }, null);

        builder.Build(model);
        Assert.Equal(6, builder.NodeCount);
        Assert.Equal(5, builder.BoundNodeCount); // every node except hidden-static is bound

        var lamp = builder.FindNode("lamp")!;
        var door = builder.FindNode("door")!;
        var roller = builder.FindNode("roller")!;
        var fan = builder.FindNode("fan")!;
        var hidden = builder.FindNode("hidden-static")!;
        var regLamp = builder.FindNode("reg-lamp")!;

        // Initial all-off state (also verifies inference: reg-lamp without bindMode defaults to emissive).
        Assert.True(lamp.SceneObject.Active);
        Assert.Equal(0f, lamp.SceneObject.Material!.EmissiveIntensity);
        Assert.EndsWith("_off", lamp.SceneObject.Material.Name);
        Assert.True(lamp.SceneObject.Material.Albedo.Y < 0.25f); // off lamps drop to a dim body colour
        Assert.False(door.SceneObject.Active);
        Assert.False(hidden.SceneObject.Active);
        Assert.Equal(Quaternion<float>.Identity, roller.SceneObject.Transform.Rotation);
        Assert.Equal(0f, regLamp.SceneObject.Material!.EmissiveIntensity);

        var state = new PlcLocalState(500, new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
        {
            ["Q0"] = true, ["Q1"] = true, ["Q2"] = true
        }, new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["D0"] = 1, ["D1"] = 5 });
        builder.ApplyState(state);

        Assert.True(lamp.SceneObject.Active);
        Assert.Equal(2.5f, lamp.SceneObject.Material!.EmissiveIntensity);
        Assert.EndsWith("_on", lamp.SceneObject.Material.Name);
        Assert.Equal(0.133f, lamp.SceneObject.Material.Albedo.X, 2);
        Assert.Equal(0.773f, lamp.SceneObject.Material.Albedo.Y, 2);
        Assert.True(door.SceneObject.Active);
        Assert.False(hidden.SceneObject.Active);
        Assert.True(regLamp.SceneObject.Material!.EmissiveIntensity > 1.6f); // inferred emissive for register binding
        Assert.True(regLamp.SceneObject.Material.EmissiveIntensity > 0f);
        Assert.True(lamp.SceneObject.Material.Albedo.Y > 0.7f);
        Assert.True(regLamp.SceneObject.Material.Albedo.Y > 0.5f); // amber #F59E0B restored to full colour when on

        // Register spin: 1 * 90 degrees around Y -> X axis rotates to approximately +/-Z.
        Vector3D<float> rollerX = Vector3D.Transform(Vector3D<float>.UnitX, roller.SceneObject.Transform.Rotation);
        Assert.InRange(MathF.Abs(rollerX.Z), 0.99f, 1.01f);
        Assert.InRange(MathF.Abs(rollerX.X), 0f, 0.01f);
        // Bit spin: 0.5 s * 360 deg/s = 180 degrees around Y -> X becomes -X.
        Vector3D<float> fanX = Vector3D.Transform(Vector3D<float>.UnitX, fan.SceneObject.Transform.Rotation);
        Assert.InRange(fanX.X, -1.01f, -0.99f);

        // Turning everything off restores off-material and hides the bound-visible door.
        builder.ApplyState(new PlcLocalState(1000, new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
        {
            ["Q0"] = false, ["Q1"] = false, ["Q2"] = false
        }, new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)));
        Assert.Equal(0f, lamp.SceneObject.Material!.EmissiveIntensity);
        Assert.EndsWith("_off", lamp.SceneObject.Material.Name);
        Assert.False(door.SceneObject.Active);
        Assert.Equal(Quaternion<float>.Identity, roller.SceneObject.Transform.Rotation);
        Assert.Equal(Quaternion<float>.Identity, fan.SceneObject.Transform.Rotation);
    }

    [Fact]
    public void CompositeDetailedShapes_GenerateRicherGeometryThanPlainBoxes()
    {
        var plainScene = new SceneService();
        var plainBuilder = new PlcModelSceneBuilder(plainScene);
        plainBuilder.Build(new PlcModelSpec("Plain", null, new List<PlcModelNode>
        {
            Node("plain", "box", position: new[] { 0.0, 0.5, 0.0 }, size: new[] { 0.5, 0.4, 0.3 })
        }, null));
        int plainTriangles = plainBuilder.FindNode("plain")!.SceneObject.MeshBlueprint!.Indices.Length / 3;

        var detailedScene = new SceneService();
        var detailedBuilder = new PlcModelSceneBuilder(detailedScene);
        detailedBuilder.Build(new PlcModelSpec("Detailed", null, new List<PlcModelNode>
        {
            Node("screen", "screen", position: new[] { -2.0, 1.0, 0.0 }, size: new[] { 0.5, 0.36, 0.04 }),
            Node("vent", "vent", position: new[] { -1.4, 1.0, 0.0 }, size: new[] { 0.42, 0.22, 0.03 }),
            Node("gear", "gear", position: new[] { -0.8, 1.0, 0.0 }, size: new[] { 0.4, 0.08, 0.4 }),
            Node("hose", "hose", position: new[] { -0.2, 1.0, 0.0 }, size: new[] { 0.6, 0.26, 0.05 }),
            Node("frame", "frame", position: new[] { 0.5, 1.0, 0.0 }, size: new[] { 0.6, 0.5, 0.4 }),
            Node("pallet", "pallet", position: new[] { 1.2, 1.0, 0.0 }, size: new[] { 0.9, 0.14, 0.7 }),
            Node("button", "button", position: new[] { 1.9, 1.0, 0.0 }, size: new[] { 0.12, 0.12, 0.05 })
        }, null));

        int total = 0;
        foreach (string id in new[] { "screen", "vent", "gear", "hose", "frame", "pallet", "button" })
        {
            var mesh = detailedBuilder.FindNode(id)!.SceneObject.MeshBlueprint!;
            int triangles = mesh.Indices.Length / 3;
            Assert.True(triangles > plainTriangles, $"{id} should generate more geometry than a plain box ({triangles} vs {plainTriangles}).");
            total += triangles;
        }
        Assert.True(total > plainTriangles * 10);
        Assert.Equal(7, detailedBuilder.NodeCount);
        Assert.True(detailedBuilder.TotalTriangleCount > total + 5000);
    }

    [Fact]
    public void Build_RespectsExplicitCamera_AndClearRemovesEveryObject()
    {
        var scene = new SceneService();
        var builder = new PlcModelSceneBuilder(scene);
        builder.Build(new PlcModelSpec("Cam", null, new List<PlcModelNode> { Node("node", "box") },
            new PlcModelCamera(new[] { 1.0, 0.5, 2.0 }, 9.5, -30, -60)));
        Assert.Equal(9.5f, builder.CameraPose.Distance);
        Assert.Equal(-30f, builder.CameraPose.PitchDegrees);
        Assert.Equal(-60f, builder.CameraPose.YawDegrees);
        Assert.Equal(1.0f, builder.CameraPose.Target.X);
        Assert.Equal(2.0f, builder.CameraPose.Target.Z);

        int before = scene.SceneObjects.Count;
        Assert.True(before > 0);
        builder.Clear();
        Assert.False(builder.IsBuilt);
        Assert.Equal(0, builder.NodeCount);
        Assert.Empty(scene.SceneObjects);
    }
}
