using System.Collections.Generic;
using System.Linq;
using VirtualPathCore.Models.Plc;
using VirtualPathCore.Services.Plc;
using Xunit;

namespace VirtualPathCore.Tests;

public class PlcVendorCatalogTests
{
    private static readonly string[] ExpectedCanonicalKeys =
    {
        "scanCycleMs", "watchdogMs", "digitalInputs", "digitalOutputs", "analogInputs", "analogOutputs",
        "analogRawMax", "workMemoryKb", "retentiveMemoryKb", "timerCount", "counterCount", "highSpeedCounters",
        "hscMaxFrequencyKhz", "pwmChannels", "pwmMaxFrequencyHz", "pidLoops", "serialPorts", "ethernetPorts"
    };

    [Fact]
    public void Builtins_CoverMainstreamVendors_AndAllValidate()
    {
        var registry = new PlcProfileRegistry();
        IReadOnlyList<PlcVendorProfile> profiles = registry.All;

        Assert.True(profiles.Count >= 19, $"Expected at least 19 built-in profiles, found {profiles.Count}");
        foreach (string expected in new[]
                 {
                     "siemens-s7-1200", "siemens-s7-1500", "mitsubishi-fx5u", "mitsubishi-q03udv", "omron-nx102",
                     "omron-cj2m", "allen-bradley-compactlogix", "allen-bradley-controllogix", "schneider-modicon-m580",
                     "delta-dvp-es3", "panasonic-fp0r", "beckhoff-cx5140", "keyence-kv8000", "ls-xgk",
                     "inovance-am400", "xinje-xd5e", "fatek-fbs", "fuji-micrex-sx", "iec-generic"
                 })
        {
            Assert.True(registry.TryGet(expected, out PlcVendorProfile profile), "Missing built-in profile " + expected);
            Assert.Equal("builtin", profile.Source);
            Assert.True(profile.Protocols.Count > 0);
            Assert.NotEmpty(profile.Addressing.InputBit);
            List<string> errors = PlcProfileRegistry.Validate(profile);
            Assert.True(errors.Count == 0, $"{expected} validation failed: {string.Join("; ", errors)}");
            var keys = profile.Parameters.Select(p => p.Key).ToHashSet();
            foreach (string key in ExpectedCanonicalKeys)
                Assert.True(keys.Contains(key), $"{expected} is missing canonical parameter '{key}'");
            Assert.Equal(18, profile.Parameters.Count);
            foreach (PlcParameterSpec spec in profile.Parameters)
            {
                Assert.False(string.IsNullOrWhiteSpace(spec.Label));
                Assert.NotNull(spec.Default);
                Assert.True(spec.Min <= spec.Max);
                Assert.InRange(spec.Default!.Value, spec.Min!.Value, spec.Max!.Value);
            }
        }

        Assert.Equal(19, profiles.Count(p => p.Source == "builtin"));
        Assert.Equal("iec-generic", registry.GetOrDefault("does-not-exist").Id);
        Assert.Equal("iec-generic", registry.GetOrDefault(null).Id);
        Assert.False(registry.TryGet("", out _));
    }

    [Fact]
    public void AddressSchemes_RenderVendorSpecificAddresses()
    {
        var registry = new PlcProfileRegistry();
        registry.TryGet("siemens-s7-1200", out PlcVendorProfile s7);
        var input = new PlcLogicalAddress(PlcLogicalArea.Input, 5);
        var output = new PlcLogicalAddress(PlcLogicalArea.Output, 8);
        var memory = new PlcLogicalAddress(PlcLogicalArea.Memory, 9);
        var register = new PlcLogicalAddress(PlcLogicalArea.Register, 2);
        Assert.Equal("I0.5", input.Format(s7));
        Assert.Equal("Q1.0", output.Format(s7));
        Assert.Equal("M1.1", memory.Format(s7));
        Assert.Equal("DB1.DBW2", register.Format(s7));
        Assert.Equal("I5", input.Canonical);
        Assert.Equal("D2", register.Canonical);
        Assert.Equal("IW4", s7.Addressing.FormatAnalogInput(4));
        Assert.Equal("QW2", s7.Addressing.FormatAnalogOutput(2));
    }

    [Fact]
    public void AddressSchemes_MitsubishiSchneiderAndIecFormats()
    {
        var registry = new PlcProfileRegistry();
        registry.TryGet("mitsubishi-fx5u", out PlcVendorProfile fx);
        registry.TryGet("schneider-modicon-m580", out PlcVendorProfile m580);
        registry.TryGet("iec-generic", out PlcVendorProfile iec);
        var x3 = new PlcLogicalAddress(PlcLogicalArea.Input, 3);
        var d5 = new PlcLogicalAddress(PlcLogicalArea.Register, 5);
        Assert.Equal("X3", x3.Format(fx));
        Assert.Equal("D5", d5.Format(fx));
        Assert.Equal("%I0.3", x3.Format(m580));
        Assert.Equal("%MW5", d5.Format(m580));
        Assert.Equal("IX0.3", x3.Format(iec));
        Assert.Equal("MW5", d5.Format(iec));
        Assert.Equal("I3", x3.Format(null));
        Assert.Equal("D5", d5.Format(null));
    }

    [Fact]
    public void Registry_RegistersCustomProfiles_RejectsBuiltinReplacementAndInvalidProfiles()
    {
        var registry = new PlcProfileRegistry();
        registry.TryGet("delta-dvp-es3", out PlcVendorProfile template);
        PlcVendorProfile custom = template with
        {
            Id = "acme-custom-1",
            Vendor = "Acme",
            Family = "Custom 1",
            Description = "Custom test controller",
            Source = "builtin"
        };

        int changes = 0;
        registry.Changed += () => changes++;
        Assert.True(registry.TryRegister(custom, "third-party", out IReadOnlyList<string> errors), string.Join("; ", errors));
        Assert.Empty(errors);
        Assert.Equal(1, changes);
        Assert.True(registry.TryGet("acme-custom-1", out PlcVendorProfile stored));
        Assert.Equal("third-party", stored.Source);
        Assert.Contains(registry.All, p => p.Id == "acme-custom-1");
        Assert.Equal(19, registry.All.Count(p => string.Equals(p.Source, "builtin", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(1, registry.All.Count(p => string.Equals(p.Id, "acme-custom-1", StringComparison.OrdinalIgnoreCase)));

        // Replacing the custom profile is allowed; replacing a built-in id is not.
        PlcVendorProfile updated = custom with { Family = "Custom 2" };
        Assert.True(registry.TryRegister(updated, "ai", out _));
        Assert.Equal("Custom 2", registry.GetOrDefault("acme-custom-1").Family);
        Assert.False(registry.TryRegister(template, "custom", out errors));
        Assert.Contains(errors, e => e.Contains("built-in"));
        Assert.Equal("Delta Electronics", registry.GetOrDefault("delta-dvp-es3").Vendor);

        // Invalid profiles accumulate readable errors.
        Assert.False(registry.TryRegister(null, "custom", out errors));
        Assert.NotEmpty(errors);
        Assert.False(registry.TryRegister(custom with { Id = "bad id!" }, "custom", out errors));
        Assert.Contains(errors, e => e.Contains("profile.id"));
        Assert.False(registry.TryRegister(custom with { Protocols = new List<string>() }, "custom", out errors));
        Assert.Contains(errors, e => e.Contains("profile.protocols"));
        Assert.False(registry.TryRegister(custom with { Parameters = new List<PlcParameterSpec>() }, "custom", out errors));
        Assert.Contains(errors, e => e.Contains("profile.parameters"));
        Assert.False(registry.TryRegister(custom with
        {
            Parameters = new List<PlcParameterSpec>
            {
                new("a", "A", "Cat", Default: 50, Min: 0, Max: 10),
                new("a", "Duplicate", "Cat"),
                new("1bad", "Bad key", "Cat")
            }
        }, "custom", out errors));
        Assert.Contains(errors, e => e.Contains("default must be within min..max"));
        Assert.Contains(errors, e => e.Contains("duplicate parameter key"));
        Assert.Contains(errors, e => e.Contains("must match"));
    }
}
