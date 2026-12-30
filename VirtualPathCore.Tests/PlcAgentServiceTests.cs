using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using VirtualPathCore.Models.Plc;
using VirtualPathCore.Services;
using VirtualPathCore.Services.Plc;
using Xunit;

namespace VirtualPathCore.Tests;

public class PlcAgentServiceTests
{
    private sealed class FakeProvider : IPlcAiProvider
    {
        public Func<PlcAiSettings, string, string, IReadOnlyList<PlcChatMessage>, string> Handler { get; set; } = (_, _, _, _) => "{}";
        public int Calls { get; private set; }
        public string? LastSystemPrompt { get; private set; }
        public IReadOnlyList<PlcChatMessage>? LastHistory { get; private set; }
        public PlcAiSettings? LastSettings { get; private set; }
        public string? LastApiKey { get; private set; }

        public Task<string> CompleteAsync(PlcAiSettings settings, string apiKey, string systemPrompt,
            IReadOnlyList<PlcChatMessage> history, CancellationToken cancellationToken = default)
        {
            Calls++;
            LastSettings = settings;
            LastApiKey = apiKey;
            LastSystemPrompt = systemPrompt;
            LastHistory = history;
            return Task.FromResult(Handler(settings, apiKey, systemPrompt, history));
        }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, string?, HttpResponseMessage> Responder { get; set; } = (_, _) => new HttpResponseMessage(HttpStatusCode.OK);
        public Func<HttpRequestMessage, string?, Exception>? Thrower { get; set; }
        public int Calls { get; private set; }
        public HttpRequestMessage? LastRequest { get; private set; }
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            LastRequest = request;
            LastBody = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : null;
            if (Thrower != null) throw Thrower(request, LastBody);
            return Responder(request, LastBody);
        }
    }

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private static PlcVendorProfile CustomProfile(string id = "acme-ax1") => new(
        Id: id,
        Vendor: "Acme",
        Family: "AX-1",
        Description: "Custom test PLC",
        Protocols: new List<string> { "Modbus TCP", "Modbus RTU" },
        Addressing: new PlcAddressScheme("X{index}", "Y{index}", "M{index}", "D{index}", "T{index}", "C{index}", "AI{index}", "AO{index}"),
        Parameters: new List<PlcParameterSpec>
        {
            new("scanCycleMs", "Scan cycle", "Scan", "ms", 1, 100, 10, "Main scan period"),
            new("analogRawMax", "Analog raw max", "Analog IO", "counts", 100, 65535, 10000, "Analog full scale")
        });

    private static PlcLocalScenario CustomScenario(string? vendorId = "acme-ax1") => new(
        Name: "AX-1 Valve Test",
        Description: "Custom scenario",
        VendorProfileId: vendorId,
        DurationMs: 500,
        Parameters: new Dictionary<string, double> { ["scanCycleMs"] = 20 },
        Events: new List<PlcLocalEvent> { new(0, "SET_BIT", "I0") },
        Rungs: new List<PlcLocalRung>
        {
            new("r0", "Follow input", new List<PlcLocalCondition> { new("I0") }, null, new PlcLocalOutput("COIL", "Q0"))
        });

    private static PlcModelSpec SimpleModel() => new(
        "Valve Skid",
        "Generated model",
        new List<PlcModelNode>
        {
            new("frame", "Frame", "box", new[] { 0.0, 0.2, 0.0 }, new[] { 1.0, 0.2, 0.6 }, null, "#334155"),
            new("lamp", "Run Lamp", "sphere", new[] { -0.4, 1.2, 0.0 }, new[] { 0.16, 0.16, 0.16 }, null, "#22C55E",
                BindBit: "Q0", BindMode: "emissive", EmissiveWhenOn: 2.2)
        },
        new PlcModelCamera(new[] { 0.0, 0.6, 0.0 }, 6.5, -20, -145));

    private static (PlcProfileRegistry Registry, PlcLocalSimulator Simulator, FakeProvider Provider, PlcAgentService Agent) CreateAgent()
    {
        var registry = new PlcProfileRegistry();
        var simulator = new PlcLocalSimulator(registry);
        var provider = new FakeProvider();
        return (registry, simulator, provider, new PlcAgentService(registry, simulator, provider));
    }

    private static PlcAiSettings OpenAiSettings() => new()
    {
        ProviderKind = PlcAiSettings.ProviderOpenAi,
        BaseUrl = "https://api.example.test/v1",
        Model = "test-model",
        Temperature = 0.1,
        ThirdPartyApiEnabled = false
    };

    [Fact]
    public async Task GenerateAsync_ParsesFencedJson_RegistersProfile_RunsSimulator_AndNormalizesModel()
    {
        var (registry, _, provider, agent) = CreateAgent();
        var payload = new PlcAgentPayload { Reply = "Created a valve test cell.", Profile = CustomProfile(), Scenario = CustomScenario(), Model = SimpleModel() };
        string json = JsonSerializer.Serialize(payload, WebJson);
        provider.Handler = (_, _, _, _) => "Here is your simulation:\n```json\n" + json + "\n```\nEnjoy!";
        var history = new List<PlcChatMessage> { new("user", "earlier question"), new("assistant", "earlier answer") };

        PlcAgentTurn turn = await agent.GenerateAsync("Build an AX-1 valve test", OpenAiSettings(), "sk-secret", history);

        Assert.Equal(1, provider.Calls);
        Assert.Equal("sk-secret", provider.LastApiKey);
        Assert.Equal("test-model", provider.LastSettings!.Model);
        Assert.Equal(0.1, provider.LastSettings.Temperature);
        Assert.Contains("Built-in vendor profiles", provider.LastSystemPrompt);
        Assert.Contains("siemens-s7-1200", provider.LastSystemPrompt);
        Assert.Contains("Return ONE JSON object", provider.LastSystemPrompt);
        Assert.Equal(3, provider.LastHistory!.Count);
        Assert.Equal("Build an AX-1 valve test", provider.LastHistory[^1].Content);
        Assert.Equal("user", provider.LastHistory[^1].Role);
        Assert.Equal("earlier answer", provider.LastHistory[1].Content);

        Assert.Equal("openai", turn.ProviderKind);
        Assert.Equal("test-model", turn.ModelName);
        Assert.Equal("Created a valve test cell.", turn.Reply);
        Assert.Contains("```json", turn.RawResponse);
        Assert.True(turn.ProfileRegistered);
        Assert.Equal("acme-ax1", turn.Profile!.Id);
        Assert.Equal("Custom test PLC", turn.Profile.Description);
        Assert.True(registry.TryGet("acme-ax1", out PlcVendorProfile registered));
        Assert.Equal("ai", registered.Source);
        Assert.Equal(2, registered.Protocols.Count);

        Assert.Equal("acme-ax1", turn.Scenario.VendorProfileId);
        Assert.Equal(20, turn.Result.ScanCycleMs);
        Assert.Equal(500, turn.Result.DurationMs);
        Assert.Equal(26, turn.Result.ScanCount);
        Assert.True(turn.Result.Outputs["Q0"]);
        Assert.Equal("Y0", turn.Result.AddressMap["Q0"]);
        Assert.Equal("X0", turn.Result.AddressMap["I0"]);

        Assert.Equal("Valve Skid", turn.ModelSpec.Name);
        Assert.Equal(2, turn.ModelSpec.Nodes!.Count);
        Assert.Equal("#22C55E", turn.ModelSpec.Nodes[1].Color);
        Assert.Empty(turn.Warnings);
    }

    [Fact]
    public async Task GenerateAsync_AcceptsPartialScenarioAndModelJson_WithDefaults()
    {
        var (_, _, provider, agent) = CreateAgent();
        provider.Handler = (_, _, _, _) => """
            {
              "reply": "Partial OK",
              "scenario": {
                "name": "Partial Scenario",
                "vendorProfileId": "iec-generic",
                "durationMs": 200,
                "events": [ { "atMs": 10, "kind": "SET_BIT", "address": "I0" } ],
                "rungs": [ { "id": "r0", "conditions": [ { "address": "I0" } ], "output": { "kind": "COIL", "address": "Q0" } } ]
              },
              "model": {
                "nodes": [
                  { "id": "lamp", "shape": "sphere", "position": [-2, 1.4, -0.5], "size": [0.2, 0.2, 0.2], "color": "#22C55E", "bindBit": "Q0" }
                ]
              }
            }
            """;

        PlcAgentTurn turn = await agent.GenerateAsync("Partial please", OpenAiSettings(), null);

        Assert.Equal("Partial OK", turn.Reply);
        Assert.True(turn.Result.Outputs["Q0"]);
        Assert.Equal("iec-generic", turn.Scenario.VendorProfileId);
        Assert.Single(turn.ModelSpec.Nodes!);
        Assert.Equal("lamp", turn.ModelSpec.Nodes![0].Id);
        Assert.Equal("#22C55E", turn.ModelSpec.Nodes[0].Color);
        Assert.Equal("AI Generated Cell", turn.ModelSpec.Name);
        Assert.Empty(turn.Warnings);
    }

    [Fact]
    public async Task GenerateAsync_MissingProfileId_IsSanitized_AndScenarioGetsFallbackProfile()
    {
        var (registry, _, provider, agent) = CreateAgent();
        PlcVendorProfile weird = CustomProfile("My Custom PLC!") with { Vendor = "Acme", Family = "AX-2" };
        var payload = new PlcAgentPayload
        {
            Reply = "Custom",
            Profile = weird,
            Scenario = CustomScenario(vendorId: null) with { Name = null, DurationMs = null },
            Model = SimpleModel() with { Name = "AX-2 Cell" }
        };
        provider.Handler = (_, _, _, _) => JsonSerializer.Serialize(payload, WebJson);

        PlcAgentTurn turn = await agent.GenerateAsync("Build a custom PLC", OpenAiSettings(), "sk");

        Assert.True(turn.ProfileRegistered);
        Assert.Equal("My-Custom-PLC", turn.Profile!.Id);
        Assert.True(registry.TryGet("My-Custom-PLC", out _));
        Assert.Equal("My-Custom-PLC", turn.Scenario.VendorProfileId);
        Assert.Equal("AX-2 Cell", turn.Scenario.Name);
        Assert.Equal(3000, turn.Scenario.DurationMs);
        Assert.Equal(3000, turn.Result.DurationMs);
        Assert.Contains(turn.Warnings, w => w.Contains("durationMs was missing"));
    }

    [Fact]
    public async Task GenerateAsync_BuiltinProfileCopyIsIgnored_AndMissingVendorUsesFallback()
    {
        var (registry, _, provider, agent) = CreateAgent();
        registry.TryGet("siemens-s7-1200", out PlcVendorProfile builtin);
        PlcVendorProfile copy = builtin with { Vendor = "Copycat", Family = "Fake" };
        var payload = new PlcAgentPayload
        {
            Reply = "Builtin copy",
            Profile = copy,
            Scenario = CustomScenario(vendorId: "siemens-s7-1200") with { Name = "S7 test", DurationMs = 200 },
            Model = SimpleModel()
        };
        provider.Handler = (_, _, _, _) => JsonSerializer.Serialize(payload, WebJson);

        PlcAgentTurn turn = await agent.GenerateAsync("Build an S7 cell", OpenAiSettings(), "sk");

        Assert.False(turn.ProfileRegistered);
        Assert.Equal("Siemens", turn.Profile!.Vendor);
        Assert.Equal("Siemens", registry.GetOrDefault("siemens-s7-1200").Vendor);
        Assert.Contains(turn.Warnings, w => w.Contains("built-in profile"));
        Assert.Equal("Q0.0", turn.Result.AddressMap["Q0"]);

        // No vendor at all -> iec-generic fallback with a warning.
        registry.TryGet("iec-generic", out PlcVendorProfile iec);
        var fallbackPayload = new PlcAgentPayload
        {
            Reply = "Fallback",
            Scenario = CustomScenario(vendorId: null) with { Name = "No vendor", DurationMs = 200 },
            Model = SimpleModel()
        };
        provider.Handler = (_, _, _, _) => JsonSerializer.Serialize(fallbackPayload, WebJson);
        PlcAgentTurn fallback = await agent.GenerateAsync("Build something", OpenAiSettings(), "sk");
        Assert.Equal("iec-generic", fallback.Scenario.VendorProfileId);
        Assert.Equal("QX0.0", fallback.Result.AddressMap["Q0"]);
        Assert.Contains(fallback.Warnings, w => w.Contains("fallback"));
        Assert.Equal("iec-generic", fallback.Profile!.Id);
    }

    [Fact]
    public async Task GenerateAsync_InvalidResponses_ThrowFriendlyAgentExceptions()
    {
        var (registry, _, provider, agent) = CreateAgent();

        provider.Handler = (_, _, _, _) => "I cannot help with that.";
        PlcAgentException notJson = await Assert.ThrowsAsync<PlcAgentException>(() => agent.GenerateAsync("hi", OpenAiSettings(), "sk"));
        Assert.Contains("not valid agent JSON", notJson.Message);
        Assert.NotEmpty(notJson.Details);

        provider.Handler = (_, _, _, _) => "   ";
        PlcAgentException empty = await Assert.ThrowsAsync<PlcAgentException>(() => agent.GenerateAsync("hi", OpenAiSettings(), "sk"));
        Assert.Contains("empty response", empty.Message);

        provider.Handler = (_, _, _, _) => "{\"reply\":\"no scenario\",\"model\":{\"nodes\":[]}}";
        PlcAgentException noScenario = await Assert.ThrowsAsync<PlcAgentException>(() => agent.GenerateAsync("hi", OpenAiSettings(), "sk"));
        Assert.Contains("did not include a PLC scenario", noScenario.Message);

        // Scenario violates the simulator contract.
        var badScenario = new PlcAgentPayload
        {
            Reply = "bad",
            Scenario = CustomScenario("iec-generic") with
            {
                Rungs = new List<PlcLocalRung>
                {
                    new("r0", "bad output", new List<PlcLocalCondition> { new("I0") }, null, new PlcLocalOutput("MAGIC", "Q0"))
                }
            }
        };
        provider.Handler = (_, _, _, _) => JsonSerializer.Serialize(badScenario, WebJson);
        PlcAgentException invalidScenario = await Assert.ThrowsAsync<PlcAgentException>(() => agent.GenerateAsync("hi", OpenAiSettings(), "sk"));
        Assert.Contains("scenario is invalid", invalidScenario.Message);
        Assert.Contains(invalidScenario.Details, d => d.Contains("kind"));

        // Unknown vendor reference without a matching generated profile.
        var unknownVendor = new PlcAgentPayload { Reply = "x", Scenario = CustomScenario("vendor-that-does-not-exist") };
        provider.Handler = (_, _, _, _) => JsonSerializer.Serialize(unknownVendor, WebJson);
        PlcAgentException unknown = await Assert.ThrowsAsync<PlcAgentException>(() => agent.GenerateAsync("hi", OpenAiSettings(), "sk"));
        Assert.Contains("unknown vendor profile", unknown.Message);

        // Invalid generated profile (duplicate parameter keys).
        PlcVendorProfile invalidProfile = CustomProfile("bad-profile") with
        {
            Parameters = new List<PlcParameterSpec>
            {
                new("scanCycleMs", "Scan", "Scan", "ms", 1, 100, 10),
                new("scanCycleMs", "Scan again", "Scan", "ms", 1, 100, 10)
            }
        };
        var badProfilePayload = new PlcAgentPayload { Reply = "x", Profile = invalidProfile, Scenario = CustomScenario("bad-profile") };
        provider.Handler = (_, _, _, _) => JsonSerializer.Serialize(badProfilePayload, WebJson);
        PlcAgentException badProfile = await Assert.ThrowsAsync<PlcAgentException>(() => agent.GenerateAsync("hi", OpenAiSettings(), "sk"));
        Assert.Contains("profile is invalid", badProfile.Message);
        Assert.Contains(badProfile.Details, d => d.Contains("duplicate parameter key"));
        Assert.False(registry.TryGet("bad-profile", out _));

        await Assert.ThrowsAsync<PlcAgentException>(() => agent.GenerateAsync("   ", OpenAiSettings(), "sk"));
        Assert.Equal(6, provider.Calls); // blank prompt is rejected before the provider is called
    }

    [Fact]
    public void ExtractJsonObject_HandlesFencesProseAndBracesInsideStrings()
    {
        string text = "prefix {\"reply\":\"use {braces} and \\\"quotes\\\"\",\"scenario\":{\"name\":\"x\"}} suffix {ignored}";
        string? extracted = PlcAgentService.ExtractJsonObject(text);
        Assert.Equal("{\"reply\":\"use {braces} and \\\"quotes\\\"\",\"scenario\":{\"name\":\"x\"}}", extracted);
        PlcAgentPayload payload = PlcAgentService.ParsePayload(text);
        Assert.Equal("use {braces} and \"quotes\"", payload.Reply);
        Assert.Equal("x", payload.Scenario!.Name);
        Assert.Null(PlcAgentService.ExtractJsonObject("no json"));
        Assert.Null(PlcAgentService.ExtractJsonObject(null));
    }

    [Fact]
    public async Task OfflinePlanner_GeneratesValidConveyor_ProcessAndTrafficScenarios()
    {
        var registry = new PlcProfileRegistry();
        var agent = new PlcAgentService(registry, new PlcLocalSimulator(registry));
        var offline = new PlcAiSettings { ProviderKind = PlcAiSettings.ProviderOffline, ThirdPartyApiEnabled = false };

        PlcAgentTurn conveyor = await agent.GenerateAsync(
            "Create a Siemens S7-1200 conveyor sorting cell with a pusher cylinder and vision camera, scan 20 ms, duration 3000 ms",
            offline, null);
        Assert.Equal("siemens-s7-1200", conveyor.Scenario.VendorProfileId);
        Assert.Equal(20, conveyor.Result.ScanCycleMs);
        Assert.Equal(3000, conveyor.Result.DurationMs);
        Assert.True(conveyor.Result.Outputs["Q0"]);
        Assert.True(conveyor.Result.Outputs["Q1"]);
        Assert.True(conveyor.Result.Outputs["Q5"]);
        Assert.True(conveyor.Result.Outputs["Q6"]);
        Assert.False(conveyor.Result.Outputs["Q2"]);
        Assert.Single(conveyor.Result.Counters, c => c.Name == "C_Parts" && c.Count == 3 && c.Done);
        Assert.Single(conveyor.Result.HighSpeedCounters, h => h.Count == 3 && h.Reached);
        Assert.Single(conveyor.Result.AnalogInputs);
        // CPU 1214C has no on-board analog outputs; the planner respects the profile capacity (0).
        Assert.Empty(conveyor.Result.AnalogOutputs);
        Assert.Single(conveyor.Result.PwmChannels);
        Assert.True(conveyor.ModelSpec.Nodes!.Count >= 220);
        Assert.True(conveyor.ModelSpec.Nodes.Count(n => n.BindBit != null || n.BindRegister != null) >= 20);
        Assert.Empty(conveyor.Warnings);
        Assert.Contains("SIMATIC S7-1200", conveyor.Reply);

        PlcAgentTurn process = await agent.GenerateAsync(
            "用三菱 FX5U 做一个液位 PID 水箱控制，设定值 70，时长 4 秒", offline, null);
        Assert.Equal("mitsubishi-fx5u", process.Scenario.VendorProfileId);
        Assert.Equal(4000, process.Result.DurationMs);
        Assert.True(process.Result.Outputs["Q0"]);
        Assert.True(process.Result.Outputs["Q2"]);
        Assert.False(process.Result.Outputs["Q3"]);
        PlcPidResult pid = Assert.Single(process.Result.PidLoops);
        Assert.Equal("PID_Level", pid.Name);
        Assert.Equal(70, process.Scenario.PidLoops![0].Setpoint);
        Assert.InRange(pid.FinalPv, 45.0, 95.0);
        Assert.InRange(pid.SteadyError, -25.0, 25.0);
        Assert.Single(process.Result.PwmChannels);
        Assert.True(process.ModelSpec.Nodes!.Count >= 140);
        Assert.Contains("已为", process.Reply);

        PlcAgentTurn traffic = await agent.GenerateAsync(
            "Traffic light controller on Omron NX102, duration 3000 ms", offline, null);
        Assert.Equal("omron-nx102", traffic.Scenario.VendorProfileId);
        Assert.Equal(3000, traffic.Result.DurationMs);
        Assert.True(traffic.Result.Outputs.ContainsKey("Q1"));
        Assert.True(traffic.Result.Outputs.ContainsKey("Q2"));
        Assert.True(traffic.Result.Outputs.ContainsKey("Q3"));
        Assert.Contains(traffic.Result.Trace, e => e.Kind == "OUTPUT" && e.Address == "Q1" && (bool)e.Value!);
        Assert.Contains(traffic.Result.Trace, e => e.Kind == "OUTPUT" && e.Address == "Q2" && (bool)e.Value!);
        Assert.Contains(traffic.Result.Trace, e => e.Kind == "OUTPUT" && e.Address == "Q3" && (bool)e.Value!);
        var first = new[] { "Q1", "Q2", "Q3" }.Select(a => traffic.Result.Trace.First(e => e.Kind == "OUTPUT" && e.Address == a && (bool)e.Value!).TMs).ToArray();
        Assert.True(first[0] < first[1] && first[1] < first[2], $"Expected red -> green -> amber order, got {string.Join(",", first)}");
        Assert.True(traffic.ModelSpec.Nodes!.Count >= 120);
        Assert.Empty(traffic.Warnings);
    }

    [Fact]
    public async Task OfflinePlanner_BuildsDetailedMultiPartModels_WithRichProceduralGeometry()
    {
        var registry = new PlcProfileRegistry();
        var agent = new PlcAgentService(registry, new PlcLocalSimulator(registry));
        var offline = new PlcAiSettings { ProviderKind = PlcAiSettings.ProviderOffline, ThirdPartyApiEnabled = false };

        PlcAgentTurn conveyor = await agent.GenerateAsync(
            "Siemens S7-1200 conveyor sorting cell with pusher cylinder and vision camera, duration 3000 ms", offline, null);
        Assert.Empty(conveyor.Warnings);
        Assert.True(conveyor.ModelSpec.Nodes!.Count >= 220, $"Conveyor nodes: {conveyor.ModelSpec.Nodes.Count}");
        Assert.Equal(conveyor.ModelSpec.Nodes.Count, conveyor.ModelSpec.Nodes.Select(n => n.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.True(conveyor.ModelSpec.Nodes.Count(n => n.BindBit != null || n.BindRegister != null) >= 20);
        var conveyorShapes = conveyor.ModelSpec.Nodes.Select(n => n.Shape).ToHashSet();
        foreach (string shape in new[] { "box", "cylinder", "sphere", "torus", "screen", "vent", "hose", "button" })
            Assert.Contains(shape, conveyorShapes);
        // Fine mechanical detail must survive normalization (no clamping warnings, tiny fasteners/labels preserved).
        Assert.Contains(conveyor.ModelSpec.Nodes, n => n.Size!.Any(v => v < 0.02));

        PlcAgentTurn process = await agent.GenerateAsync(
            "用三菱 FX5U 做一个液位 PID 水箱控制，设定值 70，时长 4 秒", offline, null);
        Assert.Empty(process.Warnings);
        Assert.True(process.ModelSpec.Nodes!.Count >= 140, $"Process nodes: {process.ModelSpec.Nodes.Count}");
        Assert.Contains("screen", process.ModelSpec.Nodes.Select(n => n.Shape));
        Assert.Contains("vent", process.ModelSpec.Nodes.Select(n => n.Shape));
        Assert.Contains("hose", process.ModelSpec.Nodes.Select(n => n.Shape));
        Assert.Contains(process.ModelSpec.Nodes, n => n.BindRegister == "D0" && n.BindMode == "spin");

        PlcAgentTurn traffic = await agent.GenerateAsync(
            "Traffic light controller on Omron NX102, duration 3000 ms", offline, null);
        Assert.Empty(traffic.Warnings);
        Assert.True(traffic.ModelSpec.Nodes!.Count >= 120, $"Traffic nodes: {traffic.ModelSpec.Nodes.Count}");
        var trafficShapes = traffic.ModelSpec.Nodes.Select(n => n.Shape).ToHashSet();
        foreach (string shape in new[] { "screen", "vent", "frame", "button", "cone", "torus", "sphere" })
            Assert.Contains(shape, trafficShapes);

        // Build each generated model into the full industrial stage and verify real geometric density.
        foreach ((PlcAgentTurn turn, int minNodes, int minTriangles) in new[]
                 {
                     (conveyor, 220, 45000), (process, 140, 40000), (traffic, 120, 30000)
                 })
        {
            var scene = new SceneService();
            var builder = new PlcModelSceneBuilder(scene);
            builder.Build(turn.ModelSpec);
            Assert.Equal(turn.ModelSpec.Nodes!.Count, builder.NodeCount);
            Assert.True(builder.NodeCount >= minNodes, $"{turn.ModelSpec.Name}: node count {builder.NodeCount} < {minNodes}");
            Assert.True(builder.StageObjectCount >= 25, $"{turn.ModelSpec.Name}: stage parts {builder.StageObjectCount}");
            Assert.True(builder.TotalTriangleCount >= minTriangles, $"{turn.ModelSpec.Name}: triangles {builder.TotalTriangleCount} < {minTriangles}");
            Assert.NotNull(builder.FindObjectByRole("wall-panels"));
            Assert.NotNull(builder.FindObjectByRole("window-glass"));
            Assert.NotNull(builder.FindObjectByRole("floor-safety"));
            Assert.NotNull(builder.FindObjectByRole("bench-mat"));
            Assert.Equal(builder.TotalObjectCount, scene.SceneObjects.Count);
        }
    }

    [Theory]
    [InlineData("Create a conveyor sorting cell", "iec-generic")]
    [InlineData("Create a conveyor sorting cell for Siemens S7-1200", "siemens-s7-1200")]
    [InlineData("Create a conveyor sorting cell for Siemens S7-1500", "siemens-s7-1500")]
    [InlineData("Create a conveyor sorting cell for Mitsubishi FX5U", "mitsubishi-fx5u")]
    [InlineData("Create a conveyor sorting cell for Mitsubishi Q03UDV", "mitsubishi-q03udv")]
    [InlineData("Create a conveyor sorting cell for Omron NX102", "omron-nx102")]
    [InlineData("Create a conveyor sorting cell for Omron CJ2M", "omron-cj2m")]
    [InlineData("Create a conveyor sorting cell for Allen-Bradley CompactLogix", "allen-bradley-compactlogix")]
    [InlineData("Create a conveyor sorting cell for Allen-Bradley ControlLogix", "allen-bradley-controllogix")]
    [InlineData("Create a conveyor sorting cell for Schneider M580", "schneider-modicon-m580")]
    [InlineData("Create a conveyor sorting cell for Delta DVP", "delta-dvp-es3")]
    [InlineData("Create a conveyor sorting cell for Panasonic FP0R", "panasonic-fp0r")]
    [InlineData("Create a conveyor sorting cell for Beckhoff CX5140", "beckhoff-cx5140")]
    [InlineData("Create a conveyor sorting cell for Keyence KV-8000", "keyence-kv8000")]
    [InlineData("Create a conveyor sorting cell for LS Electric XGK", "ls-xgk")]
    [InlineData("Create a conveyor sorting cell for Inovance AM400", "inovance-am400")]
    [InlineData("Create a conveyor sorting cell for Xinje XD5E", "xinje-xd5e")]
    [InlineData("Create a conveyor sorting cell for Fatek FBs-24MC", "fatek-fbs")]
    [InlineData("Create a conveyor sorting cell for Fuji Electric MICREX-SX", "fuji-micrex-sx")]
    public async Task OfflinePlanner_WorksForEveryBuiltinProfile(string prompt, string expectedProfileId)
    {
        var registry = new PlcProfileRegistry();
        var agent = new PlcAgentService(registry, new PlcLocalSimulator(registry));
        var offline = new PlcAiSettings { ProviderKind = PlcAiSettings.ProviderOffline, ThirdPartyApiEnabled = false };

        PlcAgentTurn turn = await agent.GenerateAsync(prompt, offline, null);

        Assert.Equal(expectedProfileId, turn.Scenario.VendorProfileId);
        Assert.Empty(turn.Warnings);
        Assert.True(turn.Result.Outputs["Q0"]);
        Assert.True(turn.ModelSpec.Nodes!.Count >= 220);
    }

    [Fact]
    public async Task TestConnection_ReportsSuccessFailureAndOfflineReadiness()
    {
        var registry = new PlcProfileRegistry();
        var provider = new FakeProvider { Handler = (_, _, _, _) => "OK" };
        var agent = new PlcAgentService(registry, new PlcLocalSimulator(registry), provider);
        PlcAiConnectionTestResult ok = await agent.TestConnectionAsync(OpenAiSettings(), "sk");
        Assert.True(ok.Ok);
        Assert.Contains("OK", ok.Message);
        Assert.True(ok.ElapsedMs >= 0);

        provider.Handler = (_, _, _, _) => throw new PlcAiProviderException("endpoint refused", 503);
        PlcAiConnectionTestResult failed = await agent.TestConnectionAsync(OpenAiSettings(), "sk");
        Assert.False(failed.Ok);
        Assert.Contains("endpoint refused", failed.Message);

        int before = provider.Calls;
        PlcAiConnectionTestResult offline = await agent.TestConnectionAsync(new PlcAiSettings { ProviderKind = PlcAiSettings.ProviderOffline }, null);
        Assert.True(offline.Ok);
        Assert.Contains("Offline", offline.Message);
        Assert.Equal(before, provider.Calls);
    }

    [Fact]
    public async Task OpenAiCompatibleProvider_SendsChatCompletionsRequest_AndParsesStringOrPartContent()
    {
        var handler = new StubHandler
        {
            Responder = (_, _) => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"hello from model\"}}]}", Encoding.UTF8, "application/json")
            }
        };
        var provider = new PlcOpenAiCompatibleProvider(new HttpClient(handler));
        var settings = new PlcAiSettings { ProviderKind = "openai", BaseUrl = "https://api.example.test/v1/", Model = "demo-model", Temperature = 0.3 };
        var history = new List<PlcChatMessage> { new("system", "ignored?"), new("user", "first"), new("assistant", "answer"), new("user", "latest") };

        string text = await provider.CompleteAsync(settings, "sk-123", "SYSTEM PROMPT", history);

        Assert.Equal("hello from model", text);
        Assert.Equal("https://api.example.test/v1/chat/completions", handler.LastRequest!.RequestUri!.ToString());
        Assert.Equal("Bearer", handler.LastRequest.Headers.Authorization!.Scheme);
        Assert.Equal("sk-123", handler.LastRequest.Headers.Authorization.Parameter);
        using JsonDocument body = JsonDocument.Parse(handler.LastBody!);
        Assert.Equal("demo-model", body.RootElement.GetProperty("model").GetString());
        Assert.Equal(0.3, body.RootElement.GetProperty("temperature").GetDouble(), 6);
        JsonElement messages = body.RootElement.GetProperty("messages");
        Assert.Equal(5, messages.GetArrayLength());
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal("SYSTEM PROMPT", messages[0].GetProperty("content").GetString());
        Assert.Equal("latest", messages[4].GetProperty("content").GetString());

        handler.Responder = (_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"choices\":[{\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"A\"},{\"type\":\"text\",\"text\":\"B\"}]}}]}", Encoding.UTF8, "application/json")
        };
        Assert.Equal("AB", await provider.CompleteAsync(settings, "", "s", new[] { new PlcChatMessage("user", "x") }));
        Assert.Null(handler.LastRequest!.Headers.Authorization); // empty key -> no Authorization header (local endpoints)
    }

    [Fact]
    public async Task OpenAiCompatibleProvider_ReportsHttpAndPayloadErrors_AndResolvesUrls()
    {
        var handler = new StubHandler
        {
            Responder = (_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("{\"error\":{\"message\":\"bad key\"}}", Encoding.UTF8, "application/json")
            }
        };
        var provider = new PlcOpenAiCompatibleProvider(new HttpClient(handler));
        var settings = new PlcAiSettings { BaseUrl = "https://api.example.test/v1", Model = "m" };
        var history = new[] { new PlcChatMessage("user", "hi") };

        PlcAiProviderException unauthorized = await Assert.ThrowsAsync<PlcAiProviderException>(() => provider.CompleteAsync(settings, "sk", "s", history));
        Assert.Equal(401, unauthorized.StatusCode);
        Assert.Contains("bad key", unauthorized.Message);

        handler.Responder = (_, _) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("not json", Encoding.UTF8, "application/json") };
        PlcAiProviderException badJson = await Assert.ThrowsAsync<PlcAiProviderException>(() => provider.CompleteAsync(settings, "sk", "s", history));
        Assert.Contains("invalid JSON", badJson.Message);

        handler.Responder = (_, _) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"choices\":[]}", Encoding.UTF8, "application/json") };
        PlcAiProviderException noChoices = await Assert.ThrowsAsync<PlcAiProviderException>(() => provider.CompleteAsync(settings, "sk", "s", history));
        Assert.Contains("choices", noChoices.Message);

        handler.Thrower = (_, _) => new HttpRequestException("connection refused");
        PlcAiProviderException network = await Assert.ThrowsAsync<PlcAiProviderException>(() => provider.CompleteAsync(settings, "sk", "s", history));
        Assert.Contains("Could not reach", network.Message);

        Assert.Equal("https://api.openai.com/v1/chat/completions", PlcOpenAiCompatibleProvider.ResolveChatCompletionsUrl("https://api.openai.com/v1"));
        Assert.Equal("https://api.deepseek.com/v1/chat/completions", PlcOpenAiCompatibleProvider.ResolveChatCompletionsUrl("https://api.deepseek.com"));
        Assert.Equal("http://localhost:11434/v1/chat/completions", PlcOpenAiCompatibleProvider.ResolveChatCompletionsUrl("http://localhost:11434/v1/"));
        Assert.Equal("https://x.test/custom/chat/completions", PlcOpenAiCompatibleProvider.ResolveChatCompletionsUrl("https://x.test/custom/chat/completions"));
        Assert.Throws<PlcAiProviderException>(() => PlcOpenAiCompatibleProvider.ResolveChatCompletionsUrl("ftp://x.test/v1"));
        Assert.Throws<PlcAiProviderException>(() => PlcOpenAiCompatibleProvider.ResolveChatCompletionsUrl(""));
    }

    [Fact]
    public async Task AnthropicProvider_SendsMessagesRequest_WithRequiredHeaders_AndParsesTextParts()
    {
        var handler = new StubHandler
        {
            Responder = (_, _) => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"content\":[{\"type\":\"text\",\"text\":\"Hello\"},{\"type\":\"text\",\"text\":\"!\"}]}", Encoding.UTF8, "application/json")
            }
        };
        var provider = new PlcAnthropicProvider(new HttpClient(handler));
        var settings = new PlcAiSettings { ProviderKind = "anthropic", BaseUrl = "https://api.anthropic.com", Model = "claude-test", Temperature = 0.2 };
        var history = new[] { new PlcChatMessage("user", "first"), new PlcChatMessage("assistant", "reply"), new PlcChatMessage("user", "latest") };

        string text = await provider.CompleteAsync(settings, "anthropic-key", "SYSTEM", history);

        Assert.Equal("Hello!", text);
        Assert.Equal("https://api.anthropic.com/v1/messages", handler.LastRequest!.RequestUri!.ToString());
        Assert.Equal("anthropic-key", handler.LastRequest.Headers.GetValues("x-api-key").Single());
        Assert.Equal("2023-06-01", handler.LastRequest.Headers.GetValues("anthropic-version").Single());
        using JsonDocument body = JsonDocument.Parse(handler.LastBody!);
        Assert.Equal("claude-test", body.RootElement.GetProperty("model").GetString());
        Assert.Equal("SYSTEM", body.RootElement.GetProperty("system").GetString());
        Assert.Equal(3, body.RootElement.GetProperty("messages").GetArrayLength());

        await Assert.ThrowsAsync<PlcAiProviderException>(() => provider.CompleteAsync(settings, "", "s", history));
        handler.Responder = (_, _) => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("{\"error\":{\"message\":\"bad request\"}}", Encoding.UTF8, "application/json")
        };
        PlcAiProviderException bad = await Assert.ThrowsAsync<PlcAiProviderException>(() => provider.CompleteAsync(settings, "key", "s", history));
        Assert.Equal(400, bad.StatusCode);
        Assert.Contains("bad request", bad.Message);

        Assert.Equal("https://api.anthropic.com/v1/messages", PlcAnthropicProvider.ResolveMessagesUrl("https://api.anthropic.com"));
        Assert.Equal("https://api.anthropic.com/v1/messages", PlcAnthropicProvider.ResolveMessagesUrl("https://api.anthropic.com/v1"));
        Assert.Equal("https://proxy.test/messages", PlcAnthropicProvider.ResolveMessagesUrl("https://proxy.test/messages"));
        Assert.Throws<PlcAiProviderException>(() => PlcAnthropicProvider.ResolveMessagesUrl("not a url"));
    }

    [Fact]
    public async Task ProviderRouter_OfflinePlannerDoesNotTouchHttp()
    {
        var handler = new StubHandler { Thrower = (_, _) => throw new InvalidOperationException("offline must not call network") };
        var router = new PlcAiProviderRouter(new HttpClient(handler));
        var settings = new PlcAiSettings { ProviderKind = PlcAiSettings.ProviderOffline };
        string json = await router.CompleteAsync(settings, "", "system", new[] { new PlcChatMessage("user", "Create a traffic light for Omron NX102") });
        Assert.Equal(0, handler.Calls);
        PlcAgentPayload payload = PlcAgentService.ParsePayload(json);
        Assert.NotNull(payload.Scenario);
        Assert.NotNull(payload.Model);
        Assert.Equal("omron-nx102", payload.Scenario!.VendorProfileId);
    }
}
