using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using VirtualPathCore.Models.Plc;

namespace VirtualPathCore.Services.Plc;

/// <summary>
/// The PLC AI Agent: sends a schema-constrained prompt to the configured provider (OpenAI-compatible, Anthropic or
/// offline planner), parses the returned JSON into a vendor profile (optional), a local PLC scenario and a
/// procedural 3D model, registers any new profile, runs the deterministic local simulator and returns a complete
/// turn. Entirely UI-free so it can be called from the chat window, the third-party HTTP API and unit tests.
/// </summary>
public sealed class PlcAgentService
{
    private static readonly JsonSerializerOptions ParseOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private static readonly Regex InvalidIdChars = new("[^a-zA-Z0-9_.-]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex IdPattern = new("^[a-zA-Z0-9][a-zA-Z0-9_.-]{0,63}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly PlcProfileRegistry _profiles;
    private readonly PlcLocalSimulator _simulator;
    private readonly IPlcAiProvider _provider;

    public PlcAgentService(PlcProfileRegistry profiles, PlcLocalSimulator simulator, IPlcAiProvider? provider = null)
    {
        _profiles = profiles ?? throw new ArgumentNullException(nameof(profiles));
        _simulator = simulator ?? throw new ArgumentNullException(nameof(simulator));
        _provider = provider ?? new PlcAiProviderRouter();
    }

    public async Task<PlcAgentTurn> GenerateAsync(string prompt, PlcAiSettings settings, string? apiKey,
        IReadOnlyList<PlcChatMessage>? history = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            throw new PlcAgentException("A prompt is required.");
        string cleanPrompt = prompt.Trim();
        PlcAiSettings normalized = PlcAiSettings.Normalize(settings);

        var messages = new List<PlcChatMessage>();
        if (history != null)
        {
            foreach (PlcChatMessage message in history.Where(m => m != null && !string.IsNullOrWhiteSpace(m.Content)).TakeLast(10))
            {
                string role = message.Role is "assistant" or "user" ? message.Role : "user";
                messages.Add(new PlcChatMessage(role, Truncate(message.Content.Trim(), 4000)));
            }
        }
        messages.Add(new PlcChatMessage("user", cleanPrompt));

        string systemPrompt = BuildSystemPrompt(_profiles.All);
        var watch = Stopwatch.StartNew();
        string raw = await _provider.CompleteAsync(normalized, apiKey ?? "", systemPrompt, messages, cancellationToken).ConfigureAwait(false);
        watch.Stop();
        if (string.IsNullOrWhiteSpace(raw))
            throw new PlcAgentException("The AI provider returned an empty response.");
        string rawForResult = raw.Length > 120_000 ? raw[..120_000] : raw;

        PlcAgentPayload payload = ParsePayload(raw);
        var warnings = new List<string>();

        if (payload.Scenario == null)
            throw new PlcAgentException("The AI response did not include a PLC scenario.",
                new[] { "Expected a JSON object with a 'scenario' property. Response excerpt: " + Excerpt(raw, 240) });

        PlcVendorProfile? effectiveProfile = null;
        bool profileRegistered = false;
        if (payload.Profile != null)
        {
            string suppliedId = (payload.Profile.Id ?? "").Trim();
            if (suppliedId.Length > 0 && _profiles.TryGet(suppliedId, out PlcVendorProfile existingBuiltin)
                && string.Equals(existingBuiltin.Source, "builtin", StringComparison.OrdinalIgnoreCase))
            {
                effectiveProfile = existingBuiltin;
                warnings.Add($"The AI supplied a copy of built-in profile '{suppliedId}'; the built-in profile was kept.");
            }
            else
            {
                string profileId = NormalizeProfileId(suppliedId, payload.Profile.Vendor, payload.Profile.Family);
                PlcVendorProfile candidate = payload.Profile with { Id = profileId };
                if (!_profiles.TryRegister(candidate, "ai", out IReadOnlyList<string> profileErrors))
                    throw new PlcAgentException("The AI-generated PLC profile is invalid.", profileErrors);
                if (_profiles.TryGet(profileId, out PlcVendorProfile registered))
                {
                    effectiveProfile = registered;
                    profileRegistered = true;
                }
            }
        }

        PlcLocalScenario scenario = payload.Scenario;
        if (string.IsNullOrWhiteSpace(scenario.VendorProfileId))
        {
            if (effectiveProfile != null)
            {
                scenario = scenario with { VendorProfileId = effectiveProfile.Id };
            }
            else
            {
                scenario = scenario with { VendorProfileId = PlcVendorCatalog.FallbackProfileId };
                warnings.Add($"No vendor profile was supplied; the scenario uses fallback '{PlcVendorCatalog.FallbackProfileId}'.");
            }
        }
        else if (effectiveProfile != null && string.Equals(effectiveProfile.Id, scenario.VendorProfileId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            scenario = scenario with { VendorProfileId = effectiveProfile.Id };
        }

        if (!_profiles.TryGet(scenario.VendorProfileId, out PlcVendorProfile scenarioProfile))
            throw new PlcAgentException($"The AI scenario references an unknown vendor profile '{scenario.VendorProfileId}'.",
                new[] { "Use one of the built-in profile ids or include a matching custom 'profile' object." });
        if (effectiveProfile == null) effectiveProfile = scenarioProfile;

        if (string.IsNullOrWhiteSpace(scenario.Name))
            scenario = scenario with { Name = DeriveScenarioName(payload.Model?.Name, cleanPrompt) };
        if (scenario.DurationMs == null)
        {
            scenario = scenario with { DurationMs = 3000 };
            warnings.Add("scenario.durationMs was missing; 3000 ms was used.");
        }

        IReadOnlyList<string> errors = _simulator.Validate(scenario);
        if (errors.Count > 0)
            throw new PlcAgentException("The AI-generated PLC scenario is invalid.", errors);
        PlcLocalResult result = _simulator.Run(scenario);

        PlcModelSpec modelSpec = PlcModelSpecNormalizer.Normalize(payload.Model, out IReadOnlyList<string> modelWarnings);
        warnings.AddRange(modelWarnings);
        if (modelSpec.Nodes == null || modelSpec.Nodes.Count == 0)
        {
            warnings.Add("The AI response did not include any 3D model nodes; only the studio stage is shown.");
            if (string.IsNullOrWhiteSpace(modelSpec.Name))
                modelSpec = modelSpec with { Name = scenario.Name + " Model" };
        }

        string reply = string.IsNullOrWhiteSpace(payload.Reply)
            ? $"Generated {scenario.Name} using {scenarioProfile.Vendor} {scenarioProfile.Family}: {result.ScanCount} scans at {result.ScanCycleMs} ms, {scenario.Rungs?.Count ?? 0} rungs and {(modelSpec.Nodes?.Count ?? 0)} model nodes."
            : payload.Reply.Trim();
        if (reply.Length > 8000) reply = reply[..8000];

        return new PlcAgentTurn(
            Reply: reply,
            RawResponse: rawForResult,
            ProviderKind: normalized.ProviderKind,
            ModelName: normalized.Model,
            ElapsedMs: watch.Elapsed.TotalMilliseconds,
            Profile: effectiveProfile,
            ProfileRegistered: profileRegistered,
            Scenario: scenario,
            Result: result,
            ModelSpec: modelSpec,
            Warnings: warnings);
    }

    public async Task<PlcAiConnectionTestResult> TestConnectionAsync(PlcAiSettings settings, string? apiKey,
        CancellationToken cancellationToken = default)
    {
        PlcAiSettings normalized = PlcAiSettings.Normalize(settings);
        var watch = Stopwatch.StartNew();
        if (normalized.ProviderKind == PlcAiSettings.ProviderOffline)
        {
            return new PlcAiConnectionTestResult(true, "Offline planner is ready (no network required).", 0);
        }
        try
        {
            const string system = "You are a connectivity test for a PLC simulation tool. Reply with the single word OK.";
            var history = new[] { new PlcChatMessage("user", "ping") };
            string text = await _provider.CompleteAsync(normalized, apiKey ?? "", system, history, cancellationToken).ConfigureAwait(false);
            watch.Stop();
            if (string.IsNullOrWhiteSpace(text))
                return new PlcAiConnectionTestResult(false, "The endpoint answered without text content.", watch.Elapsed.TotalMilliseconds);
            string preview = PlcOpenAiCompatibleProvider.Truncate(text, 80);
            return new PlcAiConnectionTestResult(true, preview.Length == 0 ? "OK" : preview, watch.Elapsed.TotalMilliseconds);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            watch.Stop();
            return new PlcAiConnectionTestResult(false, ex.Message, watch.Elapsed.TotalMilliseconds);
        }
    }

    /// <summary>Extracts and deserializes the agent JSON payload from prose / fenced Markdown.</summary>
    public static PlcAgentPayload ParsePayload(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new PlcAgentException("The AI provider returned an empty response.");
        string candidate = ExtractJsonObject(raw) ?? raw.Trim();
        try
        {
            PlcAgentPayload? payload = JsonSerializer.Deserialize<PlcAgentPayload>(candidate, ParseOptions);
            if (payload == null)
                throw new PlcAgentException("The AI response JSON was empty.");
            return payload;
        }
        catch (JsonException ex)
        {
            throw new PlcAgentException("The AI response was not valid agent JSON: " + ex.Message,
                new[] { "Response excerpt: " + Excerpt(raw, 300) }, ex);
        }
    }

    /// <summary>Finds the first balanced {...} JSON object, ignoring braces inside quoted strings.</summary>
    public static string? ExtractJsonObject(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        int start = raw.IndexOf('{');
        if (start < 0) return null;
        int depth = 0;
        bool inString = false;
        bool escaped = false;
        for (int i = start; i < raw.Length; i++)
        {
            char c = raw[i];
            if (inString)
            {
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') inString = false;
                continue;
            }
            if (c == '"') { inString = true; continue; }
            if (c == '{') depth++;
            else if (c == '}')
            {
                depth--;
                if (depth == 0)
                    return raw.Substring(start, i - start + 1);
            }
        }
        return null;
    }

    private static string NormalizeProfileId(string? suppliedId, string? vendor, string? family)
    {
        string basis = string.IsNullOrWhiteSpace(suppliedId) ? $"{vendor}-{family}" : suppliedId;
        string id = InvalidIdChars.Replace((basis ?? "").Trim(), "-").Trim('-', '.');
        if (id.Length == 0) id = "ai-plc";
        if (id.Length > 56) id = id[..56].TrimEnd('-', '.');
        if (!char.IsLetterOrDigit(id[0])) id = "ai-" + id;
        if (id.Length > 64) id = id[..64].TrimEnd('-', '.');
        if (!IdPattern.IsMatch(id)) id = "ai-plc";
        return id;
    }

    private static string DeriveScenarioName(string? modelName, string prompt)
    {
        if (!string.IsNullOrWhiteSpace(modelName))
        {
            string trimmed = modelName.Trim();
            return trimmed.Length <= 80 ? trimmed : trimmed[..80];
        }
        string single = Regex.Replace(prompt, @"\s+", " ").Trim();
        if (single.Length == 0) return "AI PLC Simulation";
        return single.Length <= 60 ? "AI: " + single : "AI: " + single[..57] + "...";
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max];

    private static string Excerpt(string text, int max)
    {
        string single = Regex.Replace(text, @"\s+", " ").Trim();
        return single.Length <= max ? single : single[..max] + "...";
    }

    /// <summary>Builds the JSON-only system prompt describing the simulator, profile and 3D model contracts.</summary>
    public static string BuildSystemPrompt(IReadOnlyList<PlcVendorProfile> profiles)
    {
        var vendorLines = new StringBuilder();
        foreach (PlcVendorProfile profile in profiles.Where(p => string.Equals(p.Source, "builtin", StringComparison.OrdinalIgnoreCase)))
        {
            vendorLines.Append("- ").Append(profile.Id).Append(": ").Append(profile.Vendor).Append(" / ").Append(profile.Family)
                .Append(" (scan ").Append(profile.Parameters.FirstOrDefault(p => p.Key == "scanCycleMs")?.Default?.ToString("0.##", CultureInfo.InvariantCulture) ?? "?")
                .Append(" ms, ").Append(profile.Protocols.Count).Append(" protocols)\n");
        }
        return $$"""
You are the Virtual Path Core PLC AI Agent. You design PLC parameter sets, ladder logic scenarios and procedural 3D digital-twin models from the user's request. Generate every scene dynamically from the request; never refer to a fixed scene library.

Return ONE JSON object (a single ```json fenced block is fine) with this exact top-level shape:
{
  "reply": "short explanation of what you generated",
  "profile": { ...only for a NEW/custom PLC vendor or model; omit when using a built-in profile... },
  "scenario": {
    "name": "scenario name",
    "description": "one sentence",
    "vendorProfileId": "built-in id or your custom profile.id",
    "durationMs": 3000,
    "parameters": { "scanCycleMs": 10 },
    "events": [ { "atMs": 100, "kind": "PULSE_BIT", "address": "I0", "durationMs": 200 } ],
    "rungs": [ { "id": "r0", "comment": "latch", "conditions": [ { "address": "I1", "normallyClosed": true } ],
                 "parallel": [ [ { "address": "I0" } ], [ { "address": "Q0" } ] ],
                 "output": { "kind": "COIL", "address": "Q0" } } ],
    "analogInputs": [ { "channel": "AI0", "raw": 12000, "min": 0, "max": 100, "unit": "%" } ],
    "analogOutputs": [ { "channel": "AO0", "value": 50, "min": 0, "max": 100, "unit": "%" } ],
    "pidLoops": [ { "name": "PID1", "kp": 1.5, "ki": 0.4, "kd": 0.1, "setpoint": 60, "initialPv": 25,
                    "processGain": 1.0, "timeConstantMs": 700, "deadTimeMs": 100, "outputMin": 0, "outputMax": 100, "sampleMs": 100 } ],
    "pwmChannels": [ { "name": "PWM1", "output": "Q7", "frequencyHz": 2000, "dutyPercent": 50 } ],
    "highSpeedCounters": [ { "name": "HSC1", "input": "I4", "preset": 3 } ]
  },
  "model": {
    "name": "3D model name",
    "description": "what the cell shows",
    "camera": { "target": [0, 0.6, 0], "distance": 7.2, "pitchDegrees": -18, "yawDegrees": -145 },
    "nodes": [
      { "id": "conveyor-frame", "name": "Conveyor frame", "shape": "box", "position": [0, 0.18, 0], "size": [3.2, 0.22, 0.95],
        "rotation": [0, 0, 0], "color": "#334155", "metallic": 0.6, "roughness": 0.4, "detail": "paintedmetal",
        "emissive": 0, "visible": true },
      { "id": "run-lamp", "name": "Run lamp", "shape": "sphere", "position": [-2, 1.45, -0.5], "size": [0.16, 0.16, 0.16],
        "color": "#22C55E", "bindBit": "Q0", "bindMode": "emissive", "emissiveWhenOn": 2.4 },
      { "id": "roller-1", "name": "Roller", "shape": "cylinder", "position": [-1, 0.35, 0], "size": [0.22, 0.9, 0.22],
        "rotation": [90, 0, 0], "color": "#94A3B8", "metallic": 0.9, "bindBit": "Q1", "bindMode": "spin", "spinDegreesPerUnit": 720 }
    ]
  }
}

RULES
1. Built-in vendor profiles (use vendorProfileId exactly; omit "profile"):
{{vendorLines}}
2. Only include "profile" when the user asks for a new/custom/non-listed PLC. A profile needs: id (lowercase letters, digits, _ . -), vendor, family, description, protocols (non-empty string array), addressing { inputBit, outputBit, memoryBit, register, timer, counter, analogInput, analogOutput } using {index}, {byte}, {bit} placeholders, and parameters [{ key, label, category, unit, min, max, default, description }]. Always include the canonical parameter keys used by built-ins (scanCycleMs, watchdogMs, digitalInputs, digitalOutputs, analogInputs, analogOutputs, analogRawMax, workMemoryKb, retentiveMemoryKb, timerCount, counterCount, highSpeedCounters, hscMaxFrequencyKhz, pwmChannels, pwmMaxFrequencyHz, pidLoops, serialPorts, ethernetPorts) plus any vendor-specific extras.
3. Logic uses canonical addresses: I0..I255 inputs, Q0..Q255 outputs, M0..M4095 memory bits, D0..D1023 holding registers. Events: SET_BIT, CLEAR_BIT, PULSE_BIT (requires durationMs) on I/M; WRITE_REGISTER (integer 0..65535 value) on D. Events need atMs within 0..durationMs.
4. A rung is TRUE when ALL "conditions" are true AND at least one "parallel" branch is true (if parallel branches are present). A condition is a bit contact (optional normallyClosed) or a register comparison (op: == != < <= > >= with value). Output kinds: COIL, SET, RESET, TON (name + presetMs), TOF (name + presetMs), CTU (name + preset + optional resetAddress). Timer/counter output address is Q or M. Do not exceed the profile capacities and keep durationMs / scanCycleMs <= 200000 scans.
5. "parameters" overrides profile defaults and must stay within each parameter's min..max. Put scan cycle in parameters.scanCycleMs (or scenario.scanCycleMs) and keep it consistent with rung timing.
6. Optional arrays may be omitted. analogInputs require raw within 0..analogRawMax; analogOutputs require value within min..max; pidLoops need kp, ki, kd, setpoint; pwmChannels need output, frequencyHz <= pwmMaxFrequencyHz, dutyPercent 0..100; highSpeedCounters need input.
7. 3D model: units are metres, Y is up, the workbench top surface is Y=0 (floor at Y=-0.90, an industrial hall wall/floor/workbench stage is added automatically behind/under your nodes). Keep the cell roughly within X[-3,3], Y[0,2.4], Z[-1.9,1.9]. Supported shapes: box, cylinder, sphere, cone, torus, prism, tube, screen (bezel + recessed display, faces +Z), vent (framed louvre grille, faces +Z), gear (hub + rim + spokes + teeth, axis Y), hose (sagging curved hose along local X, arc in Y), frame (open rectangular structural frame; flat when sy is small), pallet (procedural wooden pallet), button (round pushbutton with bezel, faces +Z). "size" is [x,y,z] bounding dimensions (for cylinder/tube it is diameter, height, diameter; for torus outer diameter, tube thickness, outer diameter; for screen/vent/button sz is the depth). Minimum dimension is 0.004 m so thin labels/bezels/panels are allowed; maximum 12 m. "rotation" is [pitch, yaw, roll] in degrees. Colors are #RRGGBB. detail is one of: none, brushedmetal, paintedmetal, concrete, cardboard, wood, rubber, screen, epoxyfloor, windowglass. COMPLETENESS: a scene of a few plain boxes is unacceptable. Build a rich multi-part machine with 60-140 nodes (maximum 260), organized into recognizable subassemblies placed precisely: cabinet body + plinth + cap + door panel + hinges + handle + HMI bezel + screen + buttons + e-stop + breaker row + vent + lamp bezels/lamps + glands; conveyor side extrusion beams with T-slot strips + cross members + legs + rubber feet + 8-10 rollers with hubs and bearing blocks + guide rails + finned motor/gearbox + sensors + cable duct; pusher cylinder with base/bracket/gussets + barrel + end caps + four tie rods/nuts + brass fittings + hoses + gland + rod + ribbed pusher plate; vision station with base/bolts + T-slot post + clamp/arm + camera housing + bezel + lens + ring light + status lamp; workpieces/cartons with tape/labels; light curtain posts, safety bollards or cone markers. Use fasteners (small cylinders), trim strips (thin boxes), flanges, handles and guards liberally. Nodes must not float: base parts at Y=0 and build upward, use Y positions relative to the workbench.
8. Binding: bindBit (I/Q/M) or bindRegister (D). bindMode: "emissive" (ON lights the node and restores its colour, OFF dims it; set emissiveWhenOn 1.5-3), "visible" (node appears while ON), "spin" (register: rotation = value * spinDegreesPerUnit; bit: continuous degrees/second while ON). Unbound nodes are static. Use bindings for operator lamps, signal tower segments, beacon lenses, vision beams/status LEDs, motor bodies and fins, conveyor rollers, pump bodies and valve handles so the model animates with the simulated outputs. Keep bound lamp lenses separate small spheres/boxes with chrome bezels rather than binding whole cabinets.
9. Reply in the language of the user's message. The "reply" must be concise plain text. Only the JSON object (optionally fenced) will be parsed, so do not add commentary after the JSON.
""";
    }
}
