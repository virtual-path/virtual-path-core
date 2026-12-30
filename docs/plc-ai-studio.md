# AI PLC Simulation Studio

**Tools → AI PLC Simulation Studio** opens the `PlcAiStudioView` workspace tab (inside the main window's tab strip, next to the **Scene** tab): an AI agent that designs PLC parameter sets,
ladder-logic scenarios and procedural 3D digital-twin models from a natural-language prompt, runs them on the
built-in deterministic simulator and animates the generated 3D model from the resulting trace. Nothing is
pre-authored: there is no built-in scene catalogue, every node and every rung comes from the agent response (the
optional offline demo planner also composes a scenario and model dynamically from the prompt and chosen vendor
profile). The same parameter catalogue, simulator, AI agent and generated-model library are exposed to third-party
tools through a loopback HTTP API.

| Area | Code |
| --- | --- |
| Models | `Models/Plc/PlcStudioModels.cs` (vendor profiles, local scenario/result contracts, model spec, AI settings) |
| Vendor catalogue | `Services/Plc/PlcVendorCatalog.cs` (`PlcVendorCatalog`, `PlcProfileRegistry` — 19 built-in profiles) |
| Local simulator | `Services/Plc/PlcLocalSimulator.cs` (rungs, events, timers, counters, analog, PID, PWM, HSC) |
| Trace timeline | `Services/Plc/PlcLocalTimeline.cs` (`PlcLocalState`, `PlcLocalTimeline`) |
| AI models / providers | `Services/Plc/PlcAgentModels.cs`, `Services/Plc/PlcAiProviders.cs` (OpenAI-compatible chat completions, Anthropic Messages, offline planner) |
| AI agent | `Services/Plc/PlcAgentService.cs` (`GenerateAsync`, JSON parsing, profile registration, validation, 3D model normalization) |
| Offline planner | `Services/Plc/PlcOfflinePlanner.cs` (prompt-driven vendor/domain/timing parser; no fixed scenes) |
| Model normalization | `Services/Plc/PlcModelSpecNormalizer.cs` |
| 3D model builder | `Services/Plc/PlcModelSceneBuilder.cs` |
| Session / persistence | `Services/Plc/PlcStudioStore.cs`, `Services/Plc/PlcAssetLibrary.cs`, `Services/Plc/PlcStudioRuntime.cs` |
| Third-party HTTP API | `Services/Plc/PlcThirdPartyApiServer.cs` |
| Workspace page | `Views/PlcAiStudioView.axaml(.cs)` (`UserControl`, `IWorkspacePage`); opened as an in-app tab from **Tools → AI PLC Simulation Studio** (`AppMenu`, `MainWindow.axaml.cs`) |
| Tests | `PlcVendorCatalogTests`, `PlcLocalSimulatorTests`, `PlcAgentServiceTests`, `PlcModelSceneBuilderTests`, `PlcStudioStoreAndTimelineTests`, `PlcThirdPartyApiServerTests`, `PlcAiStudioWiringTests` |

## 1. Built-in PLC vendor profiles

Nineteen reference profiles cover the mainstream controller families; every profile exposes the same 18 canonical
parameters (scan cycle, watchdog, digital/analog I/O, analog raw full scale, work/retentive memory, timers, counters,
high-speed counters, HSC max frequency, PWM channels/max frequency, PID loops, serial/Ethernet ports) with units,
min/max/default and descriptions. Vendor-specific addresses are rendered through templates:

| Vendor | Profiles | Example addressing |
| --- | --- | --- |
| Siemens | `siemens-s7-1200`, `siemens-s7-1500` | `I0.5`, `Q1.0`, `M1.1`, `DB1.DBW2` |
| Mitsubishi Electric | `mitsubishi-fx5u`, `mitsubishi-q03udv` | `X3`, `Y8`, `D5` |
| Omron | `omron-nx102`, `omron-cj2m` | `CIO0.3`, `D5` |
| Rockwell Automation | `allen-bradley-compactlogix`, `allen-bradley-controllogix` | `I:0/3`, `O:0/8`, `N7:5` |
| Schneider Electric | `schneider-modicon-m580` | `%I0.3`, `%Q1.0`, `%MW5` |
| Delta Electronics | `delta-dvp-es3` | `X3`, `Y8`, `D5` |
| Panasonic | `panasonic-fp0r` | `X3`, `DT5` |
| Beckhoff | `beckhoff-cx5140` | `%IX0.3`, `%MW5` |
| Keyence | `keyence-kv8000` | `R0`, `MR10`, `DM5` |
| LS Electric | `ls-xgk` | `P3`, `K8`, `D5` |
| Inovance | `inovance-am400` | `X3`, `Y8`, `D5` |
| Xinje | `xinje-xd5e` | `X3`, `Y8`, `D5` |
| Fatek | `fatek-fbs` | `X3`, `Y8`, `D5` |
| Fuji Electric | `fuji-micrex-sx` | `%IX0.3`, `%MW5` |
| Generic IEC 61131-3 | `iec-generic` (fallback) | `IX0.3`, `QX1.0`, `MW5` |

Values are reference defaults for simulation and comparison; the AI agent or a third party can register a custom
profile with vendor-specific parameters and protocols for any other or more exact PLC (profiles supplied by the agent
are registered with `source = "ai"`, profiles posted to the API with `source = "third-party"`). Built-in ids are
protected and cannot be replaced.

## 2. Local deterministic simulator

`PlcLocalSimulator` is a pure function of a `PlcLocalScenario` (identical input → identical JSON):

- **Scan cycle / duration** — `scanCycleMs` (via `scenario.scanCycleMs` or `parameters.scanCycleMs`), `durationMs`
  1..600 000 ms, at most 200 000 scans and 100 000 trace events.
- **Addresses** — canonical `I0..I255` inputs, `Q0..Q255` outputs, `M0..M4095` memory bits, `D0..D1023` registers.
- **Events** — `SET_BIT`, `CLEAR_BIT`, `PULSE_BIT` (requires `durationMs`) on `I`/`M`; `WRITE_REGISTER` (integer
  0..65535) on `D`.
- **Rungs** — a rung is true when **all** `conditions` are true **and** at least one `parallel` branch is true (if
  branches exist). Conditions are bit contacts (`normallyClosed`) or register comparisons (`== != < <= > >=`).
  Outputs: `COIL`, `SET`, `RESET`, `TON` (`name`, `presetMs`), `TOF` (`name`, `presetMs`), `CTU` (`name`, `preset`,
  optional `resetAddress`).
- **Analog** — inputs scale `raw / analogRawMax` into `min..max` engineering units (outputs invert it); channel counts
  and `raw` are validated against the active profile.
- **PID** — discrete PID with first-order process + optional dead time, conditional-integration anti-windup, reports
  final PV/output, extrema, overshoot, steady error and sample count.
- **PWM / HSC** — PWM period/on/off times with max-frequency validation; high-speed counters count rising edges of an
  input bit and compare against `preset`.
- **Validation** — every schema, range, capacity (timers/counters/analog/PID/PWM/HSC), profile and address violation
  produces a readable `field: message` entry; the API returns them in `details[]` alongside a non-2xx status.

## 3. AI agent, model settings and 3D modelling

- **Providers** — `openai` (OpenAI-compatible `/chat/completions`: OpenAI, DeepSeek, Qwen/DashScope compatible,
  Moonshot, vLLM, Ollama, LM Studio, …), `anthropic` (`/v1/messages`) and `offline` (built-in demo planner, no
  network). Plain `HttpClient` + `System.Text.Json`; no additional NuGet packages.
- **Settings overlay** (top-right **Model settings** in the window) edits provider, base URL, model, temperature,
  session API key, third-party API enable/port/token, offers **Test connection** and **Save & apply**, and shows the
  live API status. Settings are stored in `%APPDATA%\VirtualPathCore\plc-studio.json` (separate from Core
  `settings.json`). The model API key is intentionally **never persisted**; it lives in memory for the session and
  can be seeded with the `VIRTUALPATH_PLC_AI_KEY` environment variable.
- **Agent protocol** — the system prompt asks for one JSON object: `{ reply, profile?, scenario, model }`. The agent
  extracts the first balanced JSON object from prose / Markdown fences, registers a new `profile` (if supplied and not
  a built-in id), fills defaults, runs `PlcLocalSimulator` validation and simulation, normalizes the 3D model and
  returns reply + warnings + result + asset. Invalid agent JSON → 422-style `PlcAgentException` with excerpt; invalid
  scenario/profile → readable `details[]`.
- **3D model** — `model.nodes[]` each specify `id`, `name`, `shape` (`box`, `cylinder`, `sphere`, `cone`, `torus`,
  `prism`, `tube`, plus composite shapes `screen` [bezel + recessed display], `vent` [framed angled louvres], `gear` [hub + rim + spokes + teeth], `hose` [sagging tube path], `frame` [open rack/tray], `pallet` [wooden pallet], `button` [bezel + cap]), `position`, `size` (thin parts down to 0.004 m supported; max 260 nodes), `rotation` (`[pitch, yaw, roll]` degrees), `color`, `metallic`, `roughness`, `emissive`, `detail` (procedural surface detail), `visible`, optional `bindBit`/`bindRegister` and `bindMode`:
  - `emissive` (bit or non-zero register toggles glow; `emissiveWhenOn` 0..6),
  - `visible` (node appears while the bit is ON / register non-zero),
  - `spin` (register: rotation = value × `spinDegreesPerUnit`; bit: continuous rotation while ON, degrees/second).
  `PlcModelSpecNormalizer` repairs invalid values (clamps, shape aliases like `cube` → `box`, `monitor` → `screen`, `louver` → `vent`, `cog` → `gear`, `cable` → `hose`, `rack` → `frame`, `skid` → `pallet`, drops invalid bindings) and
  reports warnings; `PlcModelSceneBuilder` builds every node procedurally with `MeshBuilder` (emissive-bound nodes dim to 22% albedo when OFF and restore full colour when ON) on a complete **30-part industrial stage** generated at runtime: epoxy hall floor with tile seams and yellow safety zone markings, a 12.4 m panelled factory wall with H-beam columns, framed emissive windows, cable tray/cables/junction boxes/conduit drops, distribution board and wall safety boards, a detailed T-slot workbench (edge trim, rubber mat, extrusion apron with T-slot grooves, six legs/feet, lower shelf, storage bins, three-drawer cabinet, cable duct), a background pallet with taped cartons and safety bollards. Floor is at Y = -0.90, workbench top at Y = 0. Nodes are marked `DynamicTransform` and animate visibility/emission/rotation from `PlcLocalTimeline`. The built-in offline planner (`PlcOfflineModelFactory`) composes rich assemblies dynamically: ~249 nodes / ~49k triangles for the sorting cell (cabinet, signal tower, 9-roller conveyor, detailed pusher, vision station, light curtain, cartons), ~156 nodes / ~46k triangles for the tank PID cell (tank, sight glass, piping, valves, finned pump, cabinet, beacons) and ~137 nodes / ~33k triangles for the traffic diorama (road markings, hooded signals, pedestrian signal, cabinet, car, cones). The AI prompt instructs external models to produce 60-140 nodes with the same subassembly checklist.
- **In-app tab** — the studio is a full-page workspace tab hosted by `MainWindow` together with the Scene editor and the other tool pages (Node Graph, Virtual Camera, Industrial Scene, PLC Scenario Simulation): clicking a tool menu entry opens or re-activates its tab, the tab strip switches pages without creating separate OS windows, and the × button closes the tab (returning to the Scene tab when no tool tab remains). Switching tabs preserves chat history, generated assets, parameter edits and 3D state.
- **Studio workflow** — chat panel with quick prompts and Enter/Shift+Enter input, streaming-style pending bubble,
  summary lines (vendor, scenario, model, outputs, warnings); **Parameters & run** tab selects any profile, edits
  duration and every parameter, validates against the profile range, re-runs the simulator, updates the asset and
  replays the 3D model; bottom bar provides restart / play-pause / scrub / speed; left-drag orbit, right-drag pan,
  wheel zoom.

## 4. Third-party HTTP API

The runtime starts a loopback HTTP/1.1 JSON server (`127.0.0.1`, default port `5188`, configurable) on app start when
**Enable local API** is on. It uses a managed `TcpListener` (no URL ACL/admin needed, no ASP.NET dependency), one
request per connection, 32 KB header limit, 2 MB body limit, optional token via `X-API-Key` or
`Authorization: Bearer`, CORS preflight support and per-request access to the current token. `GET /api/v1/health`
returns service, AI provider, profile count and asset count. `GET /api/v1/openapi.json` returns an OpenAPI 3.0.3
document.

| Method & path | Purpose |
| --- | --- |
| `GET /` | Service index with links to docs/health |
| `GET /api/v1/health` | Status, AI provider/model, profile count, generated asset count |
| `GET /api/v1/openapi.json` | OpenAPI document |
| `GET /api/v1/plc/vendors` | `{ count, vendors[] }` — all built-in and custom/AI profiles with parameter specs |
| `GET /api/v1/plc/vendors/{id}` | One profile (case-insensitive id) |
| `GET /api/v1/plc/vendors/{id}/parameters` | Parameter specs (key, label, unit, min, max, default, description) |
| `POST /api/v1/plc/vendors` | Register/replace a custom profile (`201`; built-in id → `409`; validation → `400 details[]`) |
| `POST /api/v1/plc/validate` | `{ valid, errors[] }` without running |
| `POST /api/v1/plc/simulate` | Run a local scenario → `PlcLocalResult` (or `400 plc_simulation_invalid` + `details[]`) |
| `POST /api/v1/ai/generate` | `{ prompt, history? }` → AI agent creates profile/scenario/model, runs simulation, stores and returns the asset |
| `GET /api/v1/plc/models` | `{ count, models[] }` summaries of generated assets in this session |
| `GET /api/v1/plc/models/{id}` | Full generated asset (prompt, reply, scenario, result, modelSpec, profile, warnings) |

Example (PowerShell / curl):

```bash
# list vendor profile ids and parameters
curl http://127.0.0.1:5188/api/v1/plc/vendors/siemens-s7-1200/parameters

# run a local scenario
curl -X POST http://127.0.0.1:5188/api/v1/plc/simulate \
  -H "Content-Type: application/json" \
  -d '{"name":"motor latch","vendorProfileId":"siemens-s7-1200","durationMs":500,"parameters":{"scanCycleMs":10},"events":[{"atMs":50,"kind":"PULSE_BIT","address":"I0","durationMs":100}],"rungs":[{"id":"r0","conditions":[{"address":"I1","normallyClosed":true}],"parallel":[[{"address":"I0"}],[{"address":"Q0"}]],"output":{"kind":"COIL","address":"Q0"}}]}'

# ask the configured AI agent (or the offline demo planner) for a complete model
curl -X POST http://127.0.0.1:5188/api/v1/ai/generate \
  -H "Content-Type: application/json" \
  -d '{"prompt":"Create a Mitsubishi FX5U tank level PID loop with setpoint 70, duration 4 s"}'

# when a token is configured, add: -H "X-API-Key: <token>" or -H "Authorization: Bearer <token>"
```

Error payloads are `{ "error": "code", "message": "...", "details": ["..."] }` (details omitted when empty) with
codes such as `unauthorized` (401 + `WWW-Authenticate: Bearer`), `plc_profile_not_found` (404),
`plc_profile_builtin` (409), `plc_profile_invalid` (400), `plc_simulation_invalid` (400), `ai_generation_failed`
(422), `ai_provider_error` (502), `method_not_allowed` (405 + `Allow`), `request_timeout` (408),
`payload_too_large` (413), `chunked_not_supported` (501), `internal_error` (500). Response dictionaries keep keys;
records are camelCase. Custom profiles registered via the API are immediately available to `/simulate`, `/ai/generate`
and the UI; assets generated through the API appear in the UI's desktop contract (`/api/v1/plc/models`) and vice
versa.

## 5. Settings model (`PlcAiSettings`)

```json
{
  "providerKind": "openai",
  "baseUrl": "https://api.openai.com/v1",
  "model": "gpt-4o-mini",
  "temperature": 0.2,
  "thirdPartyApiEnabled": true,
  "thirdPartyApiPort": 5188,
  "thirdPartyApiToken": ""
}
```

`PlcAiSettings.Normalize` fills per-provider defaults (offline → `offline://planner` / `offline-planner-v1`; Anthropic →
`https://api.anthropic.com` / `claude-3-5-haiku-latest`), clamps temperature to 0..2 and port to 1024..65535.

## 6. Tests

The feature adds 80 xUnit tests (suite **969 tests**): vendor catalogue validation/address formatting (4), local
simulator behavior and validation matrix (7), agent/provider/planner (32 incl. 20 theory cases across the 19 built-in
profiles and offline prompts plus detailed multi-part model checks), model normalizer + scene builder (21 incl. 15 shape cases, composite geometry and alias checks), store/timeline (4), third-party API server over
real loopback sockets (8), studio wiring/localization (4). Build stays at 0 warnings / 0 errors.
