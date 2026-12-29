using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using VirtualPathCore.Models.Plc;
using VirtualPathCore.Services.Plc;
using Xunit;

namespace VirtualPathCore.Tests;

public class PlcThirdPartyApiServerTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions IndentedJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private sealed class FakeProvider : IPlcAiProvider
    {
        public Func<PlcAiSettings, string, string, IReadOnlyList<PlcChatMessage>, string> Handler { get; set; } = (_, _, _, _) => "{}";

        public Task<string> CompleteAsync(PlcAiSettings settings, string apiKey, string systemPrompt,
            IReadOnlyList<PlcChatMessage> history, CancellationToken cancellationToken = default)
            => Task.FromResult(Handler(settings, apiKey, systemPrompt, history));
    }

    private sealed class ApiFixture : IDisposable
    {
        public string Folder { get; }
        public PlcStudioRuntime Runtime { get; }
        public HttpClient Client { get; }
        public string BaseUrl { get; }

        public ApiFixture(IPlcAiProvider? provider = null, Action<PlcStudioRuntime>? configure = null, bool start = true)
        {
            Folder = Path.Combine(Path.GetTempPath(), "vp-plc-api-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Folder);
            var store = new PlcStudioStore(Path.Combine(Folder, "plc-studio.json"));
            Runtime = new PlcStudioRuntime(store, provider: provider, apiKey: "");
            configure?.Invoke(Runtime);
            if (start) Runtime.StartThirdPartyApi(0);
            BaseUrl = $"http://127.0.0.1:{Runtime.ApiStatus.Port}";
            Client = new HttpClient { BaseAddress = new Uri(BaseUrl), Timeout = TimeSpan.FromSeconds(15) };
        }

        public static ApiFixture Offline(IPlcAiProvider? provider = null, Action<PlcStudioRuntime>? configure = null, bool start = true)
        {
            return new ApiFixture(provider, runtime =>
            {
                runtime.ApplySettings(new PlcAiSettings
                {
                    ProviderKind = PlcAiSettings.ProviderOffline,
                    ThirdPartyApiEnabled = true,
                    ThirdPartyApiPort = 5188,
                    ThirdPartyApiToken = ""
                }, persist: false);
                configure?.Invoke(runtime);
            }, start);
        }

        public void Dispose()
        {
            Client.Dispose();
            Runtime.Dispose();
            try { if (Directory.Exists(Folder)) Directory.Delete(Folder, recursive: true); } catch { /* best effort */ }
        }
    }

    private static async Task<(HttpStatusCode Status, string Body, System.Net.Http.Headers.HttpResponseHeaders Headers, System.Net.Http.Headers.HttpContentHeaders ContentHeaders)> SendAsync(
        HttpClient client, HttpMethod method, string path, string? json = null, Action<HttpRequestMessage>? configure = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (json != null)
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        configure?.Invoke(request);
        using HttpResponseMessage response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, body, response.Headers, response.Content.Headers);
    }

    private static JsonDocument Parse(string body) => JsonDocument.Parse(body);

    private static PlcLocalScenario ValidHttpScenario() => new(
        Name: "HTTP test",
        VendorProfileId: "siemens-s7-1200",
        DurationMs: 300,
        Parameters: new Dictionary<string, double> { ["scanCycleMs"] = 10 },
        Events: new List<PlcLocalEvent> { new(50, "PULSE_BIT", "I0", null, 50) },
        Rungs: new List<PlcLocalRung>
        {
            new("r0", "follow", new List<PlcLocalCondition> { new("I0") }, null, new PlcLocalOutput("COIL", "Q0"))
        });

    private static PlcVendorProfile CustomHttpProfile(string id = "acme-http-plc", string family = "HTTP-1")
    {
        var builtins = PlcVendorCatalog.CreateBuiltins();
        PlcVendorProfile template = builtins.First(p => p.Id == "delta-dvp-es3");
        return template with { Id = id, Vendor = "Acme", Family = family, Description = "HTTP registered test PLC", Source = "builtin" };
    }

    [Fact]
    public async Task HealthVendorsParametersOpenApiAndRoot_AreServedAsJsonWithCors()
    {
        using ApiFixture api = ApiFixture.Offline();
        string baseUrl = api.BaseUrl;

        var root = await SendAsync(api.Client, HttpMethod.Get, "/");
        Assert.Equal(HttpStatusCode.OK, root.Status);
        Assert.Contains("openapi.json", root.Body);
        Assert.Contains("application/json", root.ContentHeaders.GetValues("Content-Type").Single());
        Assert.Equal("*", root.Headers.GetValues("Access-Control-Allow-Origin").Single());

        var health = await SendAsync(api.Client, HttpMethod.Get, "/api/v1/health");
        Assert.Equal(HttpStatusCode.OK, health.Status);
        using (JsonDocument doc = Parse(health.Body))
        {
            Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
            Assert.Equal("virtual-path-core-plc", doc.RootElement.GetProperty("service").GetString());
            Assert.True(doc.RootElement.GetProperty("profileCount").GetInt32() >= 13);
            Assert.Equal(0, doc.RootElement.GetProperty("assetCount").GetInt32());
            Assert.Equal("offline", doc.RootElement.GetProperty("ai").GetProperty("providerKind").GetString());
            Assert.False(doc.RootElement.GetProperty("ai").GetProperty("apiKeyConfigured").GetBoolean());
        }

        var vendors = await SendAsync(api.Client, HttpMethod.Get, "/api/v1/plc/vendors");
        Assert.Equal(HttpStatusCode.OK, vendors.Status);
        using (JsonDocument doc = Parse(vendors.Body))
        {
            Assert.Equal(api.Runtime.Profiles.All.Count, doc.RootElement.GetProperty("count").GetInt32());
            JsonElement s7 = doc.RootElement.GetProperty("vendors").EnumerateArray()
                .Single(v => v.GetProperty("id").GetString() == "siemens-s7-1200");
            Assert.Equal("Siemens", s7.GetProperty("vendor").GetString());
            Assert.Equal(18, s7.GetProperty("parameters").GetArrayLength());
            Assert.Contains(s7.GetProperty("protocols").EnumerateArray().Select(p => p.GetString()), p => p == "PROFINET");
        }

        var vendor = await SendAsync(api.Client, HttpMethod.Get, "/api/v1/plc/vendors/SIEMENS-S7-1200");
        Assert.Equal(HttpStatusCode.OK, vendor.Status);
        using (JsonDocument doc = Parse(vendor.Body))
        {
            Assert.Equal("siemens-s7-1200", doc.RootElement.GetProperty("id").GetString());
            Assert.Contains("S7-1200", doc.RootElement.GetProperty("family").GetString());
            Assert.Equal(18, doc.RootElement.GetProperty("parameters").GetArrayLength());
        }

        var parameters = await SendAsync(api.Client, HttpMethod.Get, "/api/v1/plc/vendors/siemens-s7-1200/parameters");
        Assert.Equal(HttpStatusCode.OK, parameters.Status);
        using (JsonDocument doc = Parse(parameters.Body))
        {
            Assert.Equal("siemens-s7-1200", doc.RootElement.GetProperty("vendorProfileId").GetString());
            Assert.Equal("Siemens", doc.RootElement.GetProperty("vendor").GetString());
            JsonElement scan = doc.RootElement.GetProperty("parameters").EnumerateArray()
                .Single(p => p.GetProperty("key").GetString() == "scanCycleMs");
            Assert.Equal(10, scan.GetProperty("default").GetDouble());
            Assert.Equal(1, scan.GetProperty("min").GetDouble());
            Assert.Equal(100, scan.GetProperty("max").GetDouble());
            Assert.Equal("ms", scan.GetProperty("unit").GetString());
        }

        var unknownVendor = await SendAsync(api.Client, HttpMethod.Get, "/api/v1/plc/vendors/does-not-exist");
        Assert.Equal(HttpStatusCode.NotFound, unknownVendor.Status);
        using (JsonDocument doc = Parse(unknownVendor.Body))
            Assert.Equal("plc_profile_not_found", doc.RootElement.GetProperty("error").GetString());
        var unknownParams = await SendAsync(api.Client, HttpMethod.Get, "/api/v1/plc/vendors/does-not-exist/parameters");
        Assert.Equal(HttpStatusCode.NotFound, unknownParams.Status);

        var openapi = await SendAsync(api.Client, HttpMethod.Get, "/api/v1/openapi.json");
        Assert.Equal(HttpStatusCode.OK, openapi.Status);
        using (JsonDocument doc = Parse(openapi.Body))
        {
            Assert.Equal("3.0.3", doc.RootElement.GetProperty("openapi").GetString());
            Assert.Equal(baseUrl, doc.RootElement.GetProperty("servers")[0].GetProperty("url").GetString());
            JsonElement paths = doc.RootElement.GetProperty("paths");
            foreach (string path in new[]
                     {
                         "/api/v1/health", "/api/v1/plc/vendors", "/api/v1/plc/vendors/{id}",
                         "/api/v1/plc/vendors/{id}/parameters", "/api/v1/plc/validate", "/api/v1/plc/simulate",
                         "/api/v1/ai/generate", "/api/v1/plc/models", "/api/v1/plc/models/{id}"
                     })
                Assert.True(paths.TryGetProperty(path, out _), "OpenAPI document is missing path " + path);
        }
    }

    [Fact]
    public async Task ValidateAndSimulate_RunScenarios_RoundTripAndReportFieldErrors()
    {
        using ApiFixture api = ApiFixture.Offline();
        string validJson = JsonSerializer.Serialize(ValidHttpScenario(), WebJson);

        var validate = await SendAsync(api.Client, HttpMethod.Post, "/api/v1/plc/validate", validJson);
        Assert.Equal(HttpStatusCode.OK, validate.Status);
        using (JsonDocument doc = Parse(validate.Body))
        {
            Assert.True(doc.RootElement.GetProperty("valid").GetBoolean());
            Assert.Equal(0, doc.RootElement.GetProperty("errors").GetArrayLength());
        }

        var simulate = await SendAsync(api.Client, HttpMethod.Post, "/api/v1/plc/simulate", validJson);
        Assert.Equal(HttpStatusCode.OK, simulate.Status);
        using (JsonDocument doc = Parse(simulate.Body))
        {
            JsonElement root = doc.RootElement;
            Assert.Equal("HTTP test", root.GetProperty("name").GetString());
            Assert.Equal(10, root.GetProperty("scanCycleMs").GetInt64());
            Assert.Equal(31, root.GetProperty("scanCount").GetInt32());
            Assert.False(root.GetProperty("outputs").GetProperty("Q0").GetBoolean());
            Assert.Equal("Q0.0", root.GetProperty("addressMap").GetProperty("Q0").GetString());
            JsonElement trace = root.GetProperty("trace");
            bool sawOn = trace.EnumerateArray().Any(e => e.GetProperty("kind").GetString() == "OUTPUT"
                && e.GetProperty("address").GetString() == "Q0" && e.GetProperty("tMs").GetInt64() == 50 && e.GetProperty("value").GetBoolean());
            bool sawOff = trace.EnumerateArray().Any(e => e.GetProperty("kind").GetString() == "OUTPUT"
                && e.GetProperty("address").GetString() == "Q0" && e.GetProperty("tMs").GetInt64() == 100 && !e.GetProperty("value").GetBoolean());
            Assert.True(sawOn && sawOff);
        }

        PlcLocalScenario invalid = ValidHttpScenario() with
        {
            Name = "",
            DurationMs = 0,
            Rungs = new List<PlcLocalRung>
            {
                new("r0", null, new List<PlcLocalCondition> { new("I0") }, null, new PlcLocalOutput("BAD_KIND", "Q0"))
            }
        };
        string invalidJson = JsonSerializer.Serialize(invalid, WebJson);
        var validateInvalid = await SendAsync(api.Client, HttpMethod.Post, "/api/v1/plc/validate", invalidJson);
        Assert.Equal(HttpStatusCode.OK, validateInvalid.Status);
        using (JsonDocument doc = Parse(validateInvalid.Body))
        {
            Assert.False(doc.RootElement.GetProperty("valid").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("errors").GetArrayLength() >= 3);
        }
        var simulateInvalid = await SendAsync(api.Client, HttpMethod.Post, "/api/v1/plc/simulate", invalidJson);
        Assert.Equal(HttpStatusCode.BadRequest, simulateInvalid.Status);
        using (JsonDocument doc = Parse(simulateInvalid.Body))
        {
            Assert.Equal("plc_simulation_invalid", doc.RootElement.GetProperty("error").GetString());
            Assert.True(doc.RootElement.GetProperty("details").GetArrayLength() >= 3);
        }

        var malformed = await SendAsync(api.Client, HttpMethod.Post, "/api/v1/plc/simulate", "{ not json");
        Assert.Equal(HttpStatusCode.BadRequest, malformed.Status);
        using (JsonDocument doc = Parse(malformed.Body))
            Assert.Equal("invalid_json", doc.RootElement.GetProperty("error").GetString());
        var noBody = await SendAsync(api.Client, HttpMethod.Post, "/api/v1/plc/simulate");
        Assert.Equal(HttpStatusCode.BadRequest, noBody.Status);

        var wrongMethod = await SendAsync(api.Client, HttpMethod.Get, "/api/v1/plc/simulate");
        Assert.Equal(HttpStatusCode.MethodNotAllowed, wrongMethod.Status);
        Assert.Equal("POST", wrongMethod.ContentHeaders.GetValues("Allow").Single());
        var wrongMethodVendors = await SendAsync(api.Client, HttpMethod.Delete, "/api/v1/plc/vendors");
        Assert.Equal(HttpStatusCode.MethodNotAllowed, wrongMethodVendors.Status);
        Assert.Contains("GET", wrongMethodVendors.ContentHeaders.GetValues("Allow"));
        Assert.Contains("POST", wrongMethodVendors.ContentHeaders.GetValues("Allow"));
        var unknown = await SendAsync(api.Client, HttpMethod.Get, "/api/v1/nope");
        Assert.Equal(HttpStatusCode.NotFound, unknown.Status);
        using (JsonDocument doc = Parse(unknown.Body))
            Assert.Equal("not_found", doc.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task RegisterVendor_CreatesCustomProfile_RejectsBuiltinAndInvalidPayloads_AndSimulationUsesFormatting()
    {
        using ApiFixture api = ApiFixture.Offline();

        string customJson = JsonSerializer.Serialize(CustomHttpProfile(), WebJson);
        var created = await SendAsync(api.Client, HttpMethod.Post, "/api/v1/plc/vendors", customJson);
        Assert.Equal(HttpStatusCode.Created, created.Status);
        using (JsonDocument doc = Parse(created.Body))
        {
            Assert.True(doc.RootElement.GetProperty("registered").GetBoolean());
            JsonElement profile = doc.RootElement.GetProperty("profile");
            Assert.Equal("acme-http-plc", profile.GetProperty("id").GetString());
            Assert.Equal("third-party", profile.GetProperty("source").GetString());
            Assert.Equal("Acme", profile.GetProperty("vendor").GetString());
        }
        var fetched = await SendAsync(api.Client, HttpMethod.Get, "/api/v1/plc/vendors/acme-http-plc");
        Assert.Equal(HttpStatusCode.OK, fetched.Status);

        var scenario = new PlcLocalScenario(
            Name: "Custom HTTP vendor",
            VendorProfileId: "acme-http-plc",
            DurationMs: 100,
            Events: new List<PlcLocalEvent> { new(0, "SET_BIT", "I0") },
            Rungs: new List<PlcLocalRung> { new("r0", null, new List<PlcLocalCondition> { new("I0") }, null, new PlcLocalOutput("COIL", "Q0")) });
        var simulate = await SendAsync(api.Client, HttpMethod.Post, "/api/v1/plc/simulate", JsonSerializer.Serialize(scenario, WebJson));
        Assert.Equal(HttpStatusCode.OK, simulate.Status);
        using (JsonDocument doc = Parse(simulate.Body))
        {
            Assert.Equal("X0", doc.RootElement.GetProperty("addressMap").GetProperty("I0").GetString());
            Assert.Equal("Y0", doc.RootElement.GetProperty("addressMap").GetProperty("Q0").GetString());
            Assert.Equal("Acme", doc.RootElement.GetProperty("vendor").GetString());
        }

        // Replacing a custom profile is allowed.
        var replaced = await SendAsync(api.Client, HttpMethod.Post, "/api/v1/plc/vendors",
            JsonSerializer.Serialize(CustomHttpProfile("acme-http-plc", "HTTP-2"), WebJson));
        Assert.Equal(HttpStatusCode.Created, replaced.Status);
        var afterReplace = await SendAsync(api.Client, HttpMethod.Get, "/api/v1/plc/vendors/acme-http-plc");
        using (JsonDocument doc = Parse(afterReplace.Body))
            Assert.Equal("HTTP-2", doc.RootElement.GetProperty("family").GetString());

        // Built-in ids are protected.
        string builtinJson = JsonSerializer.Serialize(CustomHttpProfile("siemens-s7-1200", "Fake"), WebJson);
        var conflict = await SendAsync(api.Client, HttpMethod.Post, "/api/v1/plc/vendors", builtinJson);
        Assert.Equal(HttpStatusCode.Conflict, conflict.Status);
        using (JsonDocument doc = Parse(conflict.Body))
            Assert.Equal("plc_profile_builtin", doc.RootElement.GetProperty("error").GetString());

        // Invalid profile reports per-field details.
        PlcVendorProfile invalid = CustomHttpProfile("bad id!", "Bad") with
        {
            Protocols = new List<string>(),
            Parameters = new List<PlcParameterSpec>()
        };
        var invalidResponse = await SendAsync(api.Client, HttpMethod.Post, "/api/v1/plc/vendors", JsonSerializer.Serialize(invalid, WebJson));
        Assert.Equal(HttpStatusCode.BadRequest, invalidResponse.Status);
        using (JsonDocument doc = Parse(invalidResponse.Body))
        {
            Assert.Equal("plc_profile_invalid", doc.RootElement.GetProperty("error").GetString());
            Assert.True(doc.RootElement.GetProperty("details").GetArrayLength() >= 2);
        }

        var malformed = await SendAsync(api.Client, HttpMethod.Post, "/api/v1/plc/vendors", "[]");
        Assert.Equal(HttpStatusCode.BadRequest, malformed.Status);
    }

    [Fact]
    public async Task AiGenerateOffline_CreatesAsset_WhichIsListedAndRetrievable()
    {
        using ApiFixture api = ApiFixture.Offline();

        string prompt = "Build a Siemens conveyor sorting cell with pusher cylinder and vision camera, duration 3000 ms";
        var generate = await SendAsync(api.Client, HttpMethod.Post, "/api/v1/ai/generate", JsonSerializer.Serialize(new { prompt }, WebJson));
        Assert.Equal(HttpStatusCode.OK, generate.Status);
        string assetId;
        using (JsonDocument doc = Parse(generate.Body))
        {
            JsonElement asset = doc.RootElement;
            assetId = asset.GetProperty("id").GetString()!;
            Assert.StartsWith("plc-", assetId);
            Assert.Contains("Siemens", asset.GetProperty("reply").GetString());
            Assert.Equal("offline", asset.GetProperty("providerKind").GetString());
            Assert.Equal("offline-planner-v1", asset.GetProperty("modelName").GetString());
            Assert.Equal("siemens-s7-1200", asset.GetProperty("scenario").GetProperty("vendorProfileId").GetString());
            Assert.Equal(3000, asset.GetProperty("result").GetProperty("durationMs").GetInt64());
            Assert.True(asset.GetProperty("result").GetProperty("outputs").GetProperty("Q0").GetBoolean());
            Assert.True(asset.GetProperty("modelSpec").GetProperty("nodes").GetArrayLength() >= 20);
            Assert.Equal(0, asset.GetProperty("warnings").GetArrayLength());
        }

        var list = await SendAsync(api.Client, HttpMethod.Get, "/api/v1/plc/models");
        Assert.Equal(HttpStatusCode.OK, list.Status);
        using (JsonDocument doc = Parse(list.Body))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("count").GetInt32());
            JsonElement summary = doc.RootElement.GetProperty("models")[0];
            Assert.Equal(assetId, summary.GetProperty("id").GetString());
            Assert.Equal("siemens-s7-1200", summary.GetProperty("vendorProfileId").GetString());
            Assert.Equal("Siemens", summary.GetProperty("vendor").GetString());
            Assert.True(summary.GetProperty("scenarioRungCount").GetInt32() >= 6);
            Assert.True(summary.GetProperty("modelNodeCount").GetInt32() >= 20);
            Assert.Equal(3000, summary.GetProperty("durationMs").GetInt64());
            Assert.True(summary.GetProperty("scanCount").GetInt32() > 0);
        }

        var byId = await SendAsync(api.Client, HttpMethod.Get, "/api/v1/plc/models/" + assetId);
        Assert.Equal(HttpStatusCode.OK, byId.Status);
        using (JsonDocument doc = Parse(byId.Body))
        {
            Assert.Equal(assetId, doc.RootElement.GetProperty("id").GetString());
            Assert.Equal(3000, doc.RootElement.GetProperty("scenario").GetProperty("durationMs").GetInt64());
            Assert.True(doc.RootElement.GetProperty("modelSpec").GetProperty("nodes").GetArrayLength() >= 20);
        }
        var missing = await SendAsync(api.Client, HttpMethod.Get, "/api/v1/plc/models/plc-missing");
        Assert.Equal(HttpStatusCode.NotFound, missing.Status);
        using (JsonDocument doc = Parse(missing.Body))
            Assert.Equal("plc_model_not_found", doc.RootElement.GetProperty("error").GetString());

        var health = await SendAsync(api.Client, HttpMethod.Get, "/api/v1/health");
        using (JsonDocument doc = Parse(health.Body))
            Assert.Equal(1, doc.RootElement.GetProperty("assetCount").GetInt32());

        var emptyPrompt = await SendAsync(api.Client, HttpMethod.Post, "/api/v1/ai/generate", "{\"prompt\":\"   \"}");
        Assert.Equal(HttpStatusCode.BadRequest, emptyPrompt.Status);
        using (JsonDocument doc = Parse(emptyPrompt.Body))
            Assert.Equal("invalid_request", doc.RootElement.GetProperty("error").GetString());
        var invalidJson = await SendAsync(api.Client, HttpMethod.Post, "/api/v1/ai/generate", "oops");
        Assert.Equal(HttpStatusCode.BadRequest, invalidJson.Status);
        var wrongMethod = await SendAsync(api.Client, HttpMethod.Get, "/api/v1/ai/generate");
        Assert.Equal(HttpStatusCode.MethodNotAllowed, wrongMethod.Status);
        Assert.Equal("POST", wrongMethod.ContentHeaders.GetValues("Allow").Single());
    }

    [Fact]
    public async Task AiGenerate_MapsAgentValidationErrorsTo422_AndProviderErrorsTo502()
    {
        var badJsonProvider = new FakeProvider { Handler = (_, _, _, _) => "This model cannot produce JSON." };
        using (ApiFixture api = ApiFixture.Offline(provider: badJsonProvider))
        {
            var response = await SendAsync(api.Client, HttpMethod.Post, "/api/v1/ai/generate", "{\"prompt\":\"Build a cell\"}");
            Assert.Equal((HttpStatusCode)422, response.Status);
            using JsonDocument doc = Parse(response.Body);
            Assert.Equal("ai_generation_failed", doc.RootElement.GetProperty("error").GetString());
            Assert.Contains("not valid agent JSON", doc.RootElement.GetProperty("message").GetString());
            Assert.True(doc.RootElement.GetProperty("details").GetArrayLength() >= 1);
            Assert.Equal(0, api.Runtime.Assets.Count);
        }

        var invalidScenarioProvider = new FakeProvider
        {
            Handler = (_, _, _, _) => "{\"reply\":\"x\",\"scenario\":{\"name\":\"\",\"vendorProfileId\":\"siemens-s7-1200\",\"durationMs\":100,\"rungs\":[{\"id\":\"r0\",\"conditions\":[{\"address\":\"I0\"}],\"output\":{\"kind\":\"BAD\",\"address\":\"Q0\"}}]}}"
        };
        using (ApiFixture api = ApiFixture.Offline(provider: invalidScenarioProvider))
        {
            var response = await SendAsync(api.Client, HttpMethod.Post, "/api/v1/ai/generate", "{\"prompt\":\"Build a cell\"}");
            Assert.Equal((HttpStatusCode)422, response.Status);
            using JsonDocument doc = Parse(response.Body);
            Assert.Equal("ai_generation_failed", doc.RootElement.GetProperty("error").GetString());
            Assert.Contains("scenario is invalid", doc.RootElement.GetProperty("message").GetString());
            // The agent fills the missing scenario name automatically; the invalid rung output kind remains.
            Assert.True(doc.RootElement.GetProperty("details").GetArrayLength() >= 1);
        }

        var failingProvider = new FakeProvider { Handler = (_, _, _, _) => throw new PlcAiProviderException("upstream down", 503) };
        using (ApiFixture api = ApiFixture.Offline(provider: failingProvider))
        {
            var response = await SendAsync(api.Client, HttpMethod.Post, "/api/v1/ai/generate", "{\"prompt\":\"Build a cell\"}");
            Assert.Equal(HttpStatusCode.BadGateway, response.Status);
            using JsonDocument doc = Parse(response.Body);
            Assert.Equal("ai_provider_error", doc.RootElement.GetProperty("error").GetString());
            Assert.Contains("upstream down", doc.RootElement.GetProperty("message").GetString());
        }
    }

    [Fact]
    public async Task TokenAuth_EnforcedForEveryEndpoint_AcceptsApiKeyOrBearer_AndTokenRotationAppliesLive()
    {
        using ApiFixture api = ApiFixture.Offline(configure: runtime =>
        {
            PlcAiSettings current = runtime.Settings.Clone();
            current.ThirdPartyApiToken = "top-secret";
            runtime.ApplySettings(current, persist: false);
        });

        var noToken = await SendAsync(api.Client, HttpMethod.Get, "/api/v1/health");
        Assert.Equal(HttpStatusCode.Unauthorized, noToken.Status);
        Assert.Contains("Bearer", noToken.Headers.GetValues("WWW-Authenticate").Single());
        using (JsonDocument doc = Parse(noToken.Body))
            Assert.Equal("unauthorized", doc.RootElement.GetProperty("error").GetString());

        var wrong = await SendAsync(api.Client, HttpMethod.Get, "/api/v1/health",
            configure: r => r.Headers.TryAddWithoutValidation("X-API-Key", "wrong"));
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.Status);

        var apiKey = await SendAsync(api.Client, HttpMethod.Get, "/api/v1/health",
            configure: r => r.Headers.TryAddWithoutValidation("X-API-Key", "top-secret"));
        Assert.Equal(HttpStatusCode.OK, apiKey.Status);

        var bearer = await SendAsync(api.Client, HttpMethod.Get, "/api/v1/health",
            configure: r => r.Headers.TryAddWithoutValidation("Authorization", "Bearer top-secret"));
        Assert.Equal(HttpStatusCode.OK, bearer.Status);

        // Preflight works without a token and advertises CORS headers.
        var preflight = await SendAsync(api.Client, HttpMethod.Options, "/api/v1/plc/simulate");
        Assert.Equal(HttpStatusCode.NoContent, preflight.Status);
        Assert.Equal("*", preflight.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Contains("POST", preflight.Headers.GetValues("Access-Control-Allow-Methods").Single());
        Assert.Contains("X-API-Key", preflight.Headers.GetValues("Access-Control-Allow-Headers").Single());

        // A write endpoint also requires the token.
        var unauthenticatedPost = await SendAsync(api.Client, HttpMethod.Post, "/api/v1/plc/simulate", JsonSerializer.Serialize(ValidHttpScenario(), WebJson));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticatedPost.Status);

        // Rotating the token applies live (token is read per request, no restart required).
        int portBefore = api.Runtime.ApiStatus.Port;
        PlcAiSettings rotated = api.Runtime.Settings.Clone();
        rotated.ThirdPartyApiToken = "rotated-secret";
        api.Runtime.ApplySettings(rotated, persist: false);
        Assert.Equal(portBefore, api.Runtime.ApiStatus.Port);
        Assert.True(api.Runtime.ApiStatus.Running);
        var oldToken = await SendAsync(api.Client, HttpMethod.Get, "/api/v1/health",
            configure: r => r.Headers.TryAddWithoutValidation("X-API-Key", "top-secret"));
        Assert.Equal(HttpStatusCode.Unauthorized, oldToken.Status);
        var newToken = await SendAsync(api.Client, HttpMethod.Get, "/api/v1/health",
            configure: r => r.Headers.TryAddWithoutValidation("Authorization", "Bearer rotated-secret"));
        Assert.Equal(HttpStatusCode.OK, newToken.Status);
    }

    [Fact]
    public async Task RawProtocolHandling_RejectsMalformedRequests_ChunkedBodies_AndOversizedPayloads()
    {
        using ApiFixture api = ApiFixture.Offline();
        int port = api.Runtime.ApiStatus.Port;

        string garbage = await SendRawAsync(port, "GARBAGE\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 400", garbage);
        Assert.Contains("bad_request", garbage);

        string badHeader = await SendRawAsync(port, "GET /api/v1/health HTTP/1.1\r\nHost: localhost\r\nBadHeaderWithoutColon\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 400", badHeader);

        string chunked = await SendRawAsync(port,
            "POST /api/v1/plc/validate HTTP/1.1\r\nHost: localhost\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 501", chunked);
        Assert.Contains("chunked_not_supported", chunked);

        string tooLarge = await SendRawAsync(port,
            "POST /api/v1/plc/validate HTTP/1.1\r\nHost: localhost\r\nContent-Length: 2097153\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 413", tooLarge);
        Assert.Contains("payload_too_large", tooLarge);

        string lowercaseHeaders = await SendRawAsync(port,
            "GET /api/v1/health HTTP/1.1\r\nhost: localhost\r\nconnection: close\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 200", lowercaseHeaders);
        Assert.Contains("Access-Control-Allow-Origin: *", lowercaseHeaders);

        // Concurrent requests are all served.
        Task<(HttpStatusCode Status, string Body, System.Net.Http.Headers.HttpResponseHeaders Headers, System.Net.Http.Headers.HttpContentHeaders ContentHeaders)>[] tasks =
            Enumerable.Range(0, 10).Select(_ => SendAsync(api.Client, HttpMethod.Get, "/api/v1/health")).ToArray();
        var results = await Task.WhenAll(tasks);
        Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.Status));
    }

    [Fact]
    public async Task ApiLifecycle_CapturesPortConflicts_StopsAndRestartsCleanly()
    {
        using ApiFixture api = ApiFixture.Offline(start: false);
        Assert.False(api.Runtime.ApiStatus.Running);

        var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        try
        {
            int busyPort = ((IPEndPoint)blocker.LocalEndpoint).Port;
            api.Runtime.StartThirdPartyApi(busyPort);
            Assert.False(api.Runtime.ApiStatus.Running);
            Assert.Equal(busyPort, api.Runtime.ApiStatus.Port);
            Assert.False(string.IsNullOrWhiteSpace(api.Runtime.ApiStatus.Error));
        }
        finally
        {
            blocker.Stop();
        }

        int events = 0;
        api.Runtime.ApiStatusChanged += () => events++;
        api.Runtime.StartThirdPartyApi(0);
        Assert.True(api.Runtime.ApiStatus.Running);
        Assert.Null(api.Runtime.ApiStatus.Error);
        int port = api.Runtime.ApiStatus.Port;
        Assert.True(port > 0);
        Assert.True(events >= 1);

        using (var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(5) })
        {
            var ok = await SendAsync(client, HttpMethod.Get, "/api/v1/health");
            Assert.Equal(HttpStatusCode.OK, ok.Status);
            api.Runtime.StopThirdPartyApi();
            Assert.False(api.Runtime.ApiStatus.Running);
            await Assert.ThrowsAnyAsync<Exception>(() => client.GetAsync("/api/v1/health"));
        }

        // EnsureAutoStarted respects the enabled flag.
        api.Runtime.ApplySettings(new PlcAiSettings { ProviderKind = "offline", ThirdPartyApiEnabled = false }, persist: false);
        api.Runtime.EnsureAutoStarted();
        Assert.False(api.Runtime.ApiStatus.Running);

        // Pick a currently free port so the auto-start assertion cannot collide with other services.
        int freePort;
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        freePort = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        PlcAiSettings enabled = api.Runtime.Settings.Clone();
        enabled.ThirdPartyApiEnabled = true;
        enabled.ThirdPartyApiPort = freePort;
        int beforeEvents = events;
        api.Runtime.ApplySettings(enabled, persist: false);
        Assert.True(api.Runtime.ApiStatus.Running);
        Assert.Equal(freePort, api.Runtime.ApiStatus.Port);
        Assert.True(events > beforeEvents);
    }

    private static async Task<string> SendRawAsync(int port, string request)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        client.NoDelay = true;
        using NetworkStream stream = client.GetStream();
        byte[] bytes = Encoding.ASCII.GetBytes(request);
        await stream.WriteAsync(bytes, 0, bytes.Length);
        await stream.FlushAsync();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }
}
