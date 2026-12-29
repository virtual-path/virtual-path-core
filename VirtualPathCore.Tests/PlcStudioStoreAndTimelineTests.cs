using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using VirtualPathCore.Models.Plc;
using VirtualPathCore.Services.Plc;
using Xunit;

namespace VirtualPathCore.Tests;

public class PlcStudioStoreAndTimelineTests
{
    [Fact]
    public void Store_RoundTripsSettings_WithoutEverPersistingApiKey()
    {
        string folder = Path.Combine(Path.GetTempPath(), "vp-plc-store-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(folder, "nested", "plc-studio.json");
        try
        {
            var store = new PlcStudioStore(path);
            Assert.Equal(path, store.FilePath);
            PlcAiSettings defaults = store.Load();
            Assert.Equal("openai", defaults.ProviderKind);
            Assert.Equal("https://api.openai.com/v1", defaults.BaseUrl);
            Assert.Equal("gpt-4o-mini", defaults.Model);
            Assert.Equal(0.2, defaults.Temperature);
            Assert.True(defaults.ThirdPartyApiEnabled);
            Assert.Equal(5188, defaults.ThirdPartyApiPort);
            Assert.Equal("", defaults.ThirdPartyApiToken);

            var custom = new PlcAiSettings
            {
                ProviderKind = "anthropic",
                BaseUrl = "https://proxy.example.test",
                Model = "claude-test",
                Temperature = 0.7,
                ThirdPartyApiEnabled = false,
                ThirdPartyApiPort = 6123,
                ThirdPartyApiToken = "api-token-123"
            };
            store.Save(custom);
            string json = File.ReadAllText(path);
            Assert.Contains("api-token-123", json);
            Assert.DoesNotContain("apiKey", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("sk-", json);
            Assert.DoesNotContain("\"ApiKey\"", json, StringComparison.OrdinalIgnoreCase);

            PlcAiSettings loaded = new PlcStudioStore(path).Load();
            Assert.Equal("anthropic", loaded.ProviderKind);
            Assert.Equal("https://proxy.example.test", loaded.BaseUrl);
            Assert.Equal("claude-test", loaded.Model);
            Assert.Equal(0.7, loaded.Temperature);
            Assert.False(loaded.ThirdPartyApiEnabled);
            Assert.Equal(6123, loaded.ThirdPartyApiPort);
            Assert.Equal("api-token-123", loaded.ThirdPartyApiToken);

            // Corrupt file -> defaults, no throw.
            File.WriteAllText(path, "{ this is not json");
            PlcAiSettings recovered = store.Load();
            Assert.Equal("openai", recovered.ProviderKind);
            Assert.True(recovered.ThirdPartyApiEnabled);
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void AiSettingsNormalize_ClampsAndFillsProviderDefaults()
    {
        PlcAiSettings weird = PlcAiSettings.Normalize(new PlcAiSettings
        {
            ProviderKind = "unknown-vendor",
            BaseUrl = " ",
            Model = "",
            Temperature = 99,
            ThirdPartyApiPort = 80,
            ThirdPartyApiToken = "  secret  "
        });
        Assert.Equal("openai", weird.ProviderKind);
        Assert.Equal("https://api.openai.com/v1", weird.BaseUrl);
        Assert.Equal("gpt-4o-mini", weird.Model);
        Assert.Equal(2.0, weird.Temperature);
        Assert.Equal(5188, weird.ThirdPartyApiPort);
        Assert.Equal("secret", weird.ThirdPartyApiToken);

        PlcAiSettings offline = PlcAiSettings.Normalize(new PlcAiSettings { ProviderKind = "OFFLINE", BaseUrl = "", Model = "", Temperature = double.NaN });
        Assert.Equal("offline", offline.ProviderKind);
        Assert.Equal("offline://planner", offline.BaseUrl);
        Assert.Equal("offline-planner-v1", offline.Model);
        Assert.Equal(0.2, offline.Temperature);

        PlcAiSettings anthropic = PlcAiSettings.Normalize(new PlcAiSettings { ProviderKind = "Anthropic", BaseUrl = "", Model = "", Temperature = -5 });
        Assert.Equal("anthropic", anthropic.ProviderKind);
        Assert.Equal("https://api.anthropic.com", anthropic.BaseUrl);
        Assert.Equal("claude-3-5-haiku-latest", anthropic.Model);
        Assert.Equal(0.0, anthropic.Temperature);

        PlcAiSettings? nullNormalized = PlcAiSettings.Normalize(null);
        Assert.Equal("openai", nullNormalized.ProviderKind);
        PlcAiSettings clone = weird.Clone();
        clone.Model = "changed";
        Assert.Equal("gpt-4o-mini", weird.Model);
    }

    [Fact]
    public void Timeline_ReconstructsBitsAndRegisters_FromTypedAndJsonTraceValues()
    {
        var simulator = new PlcLocalSimulator(new PlcProfileRegistry());
        var scenario = new PlcLocalScenario(
            Name: "Timeline",
            VendorProfileId: "mitsubishi-fx5u",
            DurationMs: 1000,
            Parameters: new Dictionary<string, double> { ["scanCycleMs"] = 10 },
            Events: new List<PlcLocalEvent>
            {
                new(100, "PULSE_BIT", "I0", null, 100),
                new(500, "WRITE_REGISTER", "D0", 42, null)
            },
            Rungs: new List<PlcLocalRung>
            {
                new("r0", "latch", new List<PlcLocalCondition> { new("I1", true) },
                    new List<List<PlcLocalCondition>> { new() { new("I0") }, new() { new("Q0") } },
                    new PlcLocalOutput("COIL", "Q0"))
            });
        PlcLocalResult result = simulator.Run(scenario);
        var timeline = new PlcLocalTimeline(result);
        Assert.Equal(1000, timeline.DurationMs);
        Assert.Equal(new[] { "Q0" }, timeline.OutputAddresses.ToArray());
        Assert.Equal(new[] { "D0" }, timeline.RegisterAddresses.ToArray());
        Assert.True(timeline.EventCount > 0);

        PlcLocalState before = timeline.StateAt(50);
        Assert.False(before.Bit("Q0"));
        Assert.False(before.Bit("I0"));
        Assert.Equal(0, before.Register("D0"));
        Assert.Equal(50, before.TimeMs);

        PlcLocalState during = timeline.StateAt(150);
        Assert.True(during.Bit("I0"));
        Assert.True(during.Bit("Q0"));
        Assert.Equal(0, during.Register("d0")); // case-insensitive lookup

        PlcLocalState afterRelease = timeline.StateAt(260);
        Assert.False(afterRelease.Bit("I0"));
        Assert.True(afterRelease.Bit("Q0")); // seal-in latch remains on

        Assert.Equal(0, timeline.StateAt(499).Register("D0"));
        Assert.Equal(42, timeline.StateAt(500).Register("D0"));
        Assert.Equal(42, timeline.StateAt(1000).Register("D0"));
        Assert.False(timeline.StateAt(0).Bit(null));
        Assert.Equal(0, timeline.StateAt(0).Register(" "));
        Assert.Equal(0, timeline.StateAt(double.NaN).Register("D0"));

        // JSON round-trip turns typed trace values into JsonElement; replay must still work.
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        string json = JsonSerializer.Serialize(result, web);
        PlcLocalResult parsed = JsonSerializer.Deserialize<PlcLocalResult>(json, web)!;
        var parsedTimeline = new PlcLocalTimeline(parsed);
        Assert.True(parsedTimeline.StateAt(260).Bit("Q0"));
        Assert.Equal(42, parsedTimeline.StateAt(600).Register("D0"));
        Assert.False(parsedTimeline.StateAt(50).Bit("Q0"));

        var empty = new PlcLocalTimeline(null);
        Assert.Equal(0, empty.DurationMs);
        Assert.Equal(0, empty.EventCount);
        Assert.False(empty.StateAt(10).Bit("Q0"));
    }

    [Fact]
    public void TraceValue_ConvertsJsonElementsAndPrimitives()
    {
        using JsonDocument doc = JsonDocument.Parse("{\"b\":true,\"n\":7,\"d\":3.6,\"s\":\"12\"}");
        Assert.True(PlcTraceValue.TryBool(doc.RootElement.GetProperty("b"), out bool b) && b);
        Assert.True(PlcTraceValue.TryInt(doc.RootElement.GetProperty("n"), out int n) && n == 7);
        Assert.True(PlcTraceValue.TryInt(doc.RootElement.GetProperty("d"), out int rounded) && rounded == 4);
        Assert.True(PlcTraceValue.TryInt(doc.RootElement.GetProperty("s"), out int parsed) && parsed == 12);
        Assert.True(PlcTraceValue.TryBool(true, out bool direct) && direct);
        Assert.False(PlcTraceValue.TryBool("not-bool", out _));
        Assert.False(PlcTraceValue.TryInt("not-int", out _));
    }
}
