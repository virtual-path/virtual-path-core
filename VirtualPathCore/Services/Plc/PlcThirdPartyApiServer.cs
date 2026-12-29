using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using VirtualPathCore.Models.Plc;

namespace VirtualPathCore.Services.Plc;

/// <summary>
/// Minimal loopback HTTP/1.1 JSON server (<see cref="TcpListener"/>, no URL ACL / admin rights required) exposing
/// the PLC vendor parameter catalogue, local scenario simulator, AI agent and generated model library to
/// third-party tools. One request per connection (<c>Connection: close</c>), JSON bodies up to 2 MB, optional API
/// token via <c>X-API-Key</c> or <c>Authorization: Bearer</c>. Documented by <c>GET /api/v1/openapi.json</c>.
/// </summary>
public sealed class PlcThirdPartyApiServer : IDisposable
{
    public const int DefaultMaxBodyBytes = 2 * 1024 * 1024;
    private const int MaxHeaderBytes = 32 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly PlcStudioRuntime _runtime;
    private readonly int _requestedPort;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private int _port;
    private bool _disposed;

    public PlcThirdPartyApiServer(PlcStudioRuntime runtime, int port)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _requestedPort = port;
    }

    /// <summary>Actual bound port (useful when constructed with port 0 for an ephemeral test listener).</summary>
    public int Port => _port;

    public void Start()
    {
        if (_listener != null) throw new InvalidOperationException("The PLC third-party API server is already running.");
        var listener = new TcpListener(IPAddress.Loopback, _requestedPort);
        listener.Start(64);
        _listener = listener;
        _port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _cts = new CancellationTokenSource();
        CancellationToken token = _cts.Token;
        _acceptTask = Task.Run(() => AcceptLoopAsync(listener, token), CancellationToken.None);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts?.Cancel(); } catch { /* already disposed */ }
        try { _listener?.Stop(); } catch { /* already stopped */ }
        try { _acceptTask?.Wait(TimeSpan.FromMilliseconds(1000)); } catch { /* cancellation observed */ }
        _listener = null;
        _cts?.Dispose();
        _cts = null;
        _acceptTask = null;
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) when (ct.IsCancellationRequested) { break; }
            catch (SocketException) { continue; }
            _ = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken serverToken)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                NetworkStream stream = client.GetStream();
                HttpRequest? request;
                using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(serverToken))
                {
                    readCts.CancelAfter(TimeSpan.FromSeconds(20));
                    try
                    {
                        request = await ReadRequestAsync(stream, readCts.Token).ConfigureAwait(false);
                    }
                    catch (HttpProtocolException ex)
                    {
                        await WriteResponseAsync(stream, Error(ex.Status, ex.Code, ex.Message), serverToken).ConfigureAwait(false);
                        return;
                    }
                    catch (OperationCanceledException) when (!serverToken.IsCancellationRequested)
                    {
                        await WriteResponseAsync(stream, Error(408, "request_timeout", "The request was not fully received in time."), serverToken).ConfigureAwait(false);
                        return;
                    }
                }
                if (request == null) return;
                HttpResponseData response;
                try
                {
                    response = await DispatchAsync(request, serverToken).ConfigureAwait(false);
                }
                catch (HttpProtocolException ex)
                {
                    response = Error(ex.Status, ex.Code, ex.Message);
                }
                catch (OperationCanceledException) when (serverToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    response = Error(500, "internal_error", ex.Message);
                }
                await WriteResponseAsync(stream, response, serverToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { /* server stopping or client gone */ }
            catch (IOException) { /* client disconnected */ }
            catch (SocketException) { /* client disconnected */ }
            catch (ObjectDisposedException) { /* server stopping */ }
        }
    }

    // ---- HTTP transport ------------------------------------------------------------------------------------------

    private sealed class HttpRequest
    {
        public string Method { get; init; } = "GET";
        public string Path { get; init; } = "/";
        public string Query { get; init; } = "";
        public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public byte[] Body { get; init; } = Array.Empty<byte>();
    }

    private sealed class HttpResponseData
    {
        public int Status { get; init; }
        public byte[] Body { get; init; } = Array.Empty<byte>();
        public string? Allow { get; init; }
    }

    private sealed class HttpProtocolException : Exception
    {
        public int Status { get; }
        public string Code { get; }

        public HttpProtocolException(int status, string code, string message) : base(message)
        {
            Status = status;
            Code = code;
        }
    }

    private sealed class PlcGenerateRequest
    {
        public string? Prompt { get; set; }
        public List<PlcChatMessage>? History { get; set; }
    }

    private static async Task<HttpRequest?> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var headerBuffer = new MemoryStream();
        byte[] chunk = new byte[4096];
        int headerEnd = -1;
        int delimiterLength = 4;
        while (headerEnd < 0)
        {
            if (headerBuffer.Length > MaxHeaderBytes)
                throw new HttpProtocolException(431, "headers_too_large", "HTTP request headers exceed 32 KB.");
            int read = await stream.ReadAsync(chunk.AsMemory(0, chunk.Length), ct).ConfigureAwait(false);
            if (read == 0)
            {
                if (headerBuffer.Length == 0) return null;
                throw new HttpProtocolException(400, "bad_request", "The HTTP headers ended unexpectedly.");
            }
            headerBuffer.Write(chunk, 0, read);
            byte[] snapshot = headerBuffer.ToArray();
            headerEnd = FindHeaderEnd(snapshot, out delimiterLength);
        }

        byte[] all = headerBuffer.ToArray();
        string headerText = Encoding.ASCII.GetString(all, 0, headerEnd);
        byte[] leftover = all.AsSpan(headerEnd + delimiterLength).ToArray();
        string[] lines = headerText.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
        if (lines.Length == 0)
            throw new HttpProtocolException(400, "bad_request", "Missing HTTP request line.");
        string[] requestLine = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (requestLine.Length < 3 || !requestLine[2].StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase))
            throw new HttpProtocolException(400, "bad_request", "Malformed HTTP request line.");
        string method = requestLine[0].ToUpperInvariant();
        if (!method.All(c => c is >= 'A' and <= 'Z'))
            throw new HttpProtocolException(400, "bad_request", "Malformed HTTP method.");
        string target = requestLine[1];
        if (!target.StartsWith('/'))
        {
            if (Uri.TryCreate(target, UriKind.Absolute, out Uri? absolute) && (absolute.Scheme == Uri.UriSchemeHttp || absolute.Scheme == Uri.UriSchemeHttps))
                target = absolute.PathAndQuery;
            else
                throw new HttpProtocolException(400, "bad_request", "The request target must be an absolute path.");
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            string line = lines[i];
            if (line.Length == 0) continue;
            int colon = line.IndexOf(':');
            if (colon <= 0)
                throw new HttpProtocolException(400, "bad_request", "Malformed HTTP header line.");
            string name = line[..colon].Trim();
            string value = line[(colon + 1)..].Trim();
            if (headers.TryGetValue(name, out string? existing))
                headers[name] = existing + ", " + value;
            else
                headers[name] = value;
        }
        if (headers.TryGetValue("Transfer-Encoding", out string? transfer) && transfer.Contains("chunked", StringComparison.OrdinalIgnoreCase))
            throw new HttpProtocolException(501, "chunked_not_supported", "Chunked request bodies are not supported; send Content-Length.");

        int contentLength = 0;
        if (headers.TryGetValue("Content-Length", out string? lengthText))
        {
            if (!int.TryParse(lengthText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out contentLength) || contentLength < 0)
                throw new HttpProtocolException(400, "bad_request", "Invalid Content-Length header.");
            if (contentLength > DefaultMaxBodyBytes)
                throw new HttpProtocolException(413, "payload_too_large", $"Request body exceeds {DefaultMaxBodyBytes} bytes.");
        }

        byte[] body = new byte[contentLength];
        int copied = Math.Min(leftover.Length, contentLength);
        if (copied > 0) Array.Copy(leftover, 0, body, 0, copied);
        while (copied < contentLength)
        {
            int read = await stream.ReadAsync(body.AsMemory(copied, contentLength - copied), ct).ConfigureAwait(false);
            if (read == 0)
                throw new HttpProtocolException(400, "bad_request", "The request body ended before Content-Length bytes were received.");
            copied += read;
        }

        int q = target.IndexOf('?');
        string path = q >= 0 ? target[..q] : target;
        string query = q >= 0 ? target[(q + 1)..] : "";
        if (path.Length > 1) path = path.TrimEnd('/');
        return new HttpRequest
        {
            Method = method,
            Path = path,
            Query = query,
            Headers = headers,
            Body = body
        };
    }

    private static int FindHeaderEnd(byte[] data, out int delimiterLength)
    {
        for (int i = 0; i + 3 < data.Length; i++)
        {
            if (data[i] == 13 && data[i + 1] == 10 && data[i + 2] == 13 && data[i + 3] == 10)
            {
                delimiterLength = 4;
                return i;
            }
        }
        for (int i = 0; i + 1 < data.Length; i++)
        {
            if (data[i] == 10 && data[i + 1] == 10)
            {
                delimiterLength = 2;
                return i;
            }
        }
        delimiterLength = 0;
        return -1;
    }

    private static async Task WriteResponseAsync(NetworkStream stream, HttpResponseData response, CancellationToken ct)
    {
        string reason = ReasonPhrase(response.Status);
        var header = new StringBuilder();
        header.Append("HTTP/1.1 ").Append(response.Status).Append(' ').Append(reason).Append("\r\n");
        header.Append("Content-Type: application/json; charset=utf-8\r\n");
        header.Append("Content-Length: ").Append(response.Body.Length).Append("\r\n");
        header.Append("Connection: close\r\n");
        header.Append("Cache-Control: no-store\r\n");
        header.Append("Access-Control-Allow-Origin: *\r\n");
        header.Append("Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n");
        header.Append("Access-Control-Allow-Headers: Content-Type, X-API-Key, Authorization\r\n");
        if (response.Status == 204)
            header.Append("Access-Control-Max-Age: 600\r\n");
        if (response.Status == 401)
            header.Append("WWW-Authenticate: Bearer realm=\"VirtualPathCore PLC API\"\r\n");
        if (!string.IsNullOrWhiteSpace(response.Allow))
            header.Append("Allow: ").Append(response.Allow).Append("\r\n");
        header.Append("\r\n");
        byte[] headerBytes = Encoding.ASCII.GetBytes(header.ToString());
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
        if (response.Body.Length > 0)
            await stream.WriteAsync(response.Body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static string ReasonPhrase(int status) => status switch
    {
        200 => "OK",
        201 => "Created",
        204 => "No Content",
        400 => "Bad Request",
        401 => "Unauthorized",
        404 => "Not Found",
        405 => "Method Not Allowed",
        408 => "Request Timeout",
        409 => "Conflict",
        413 => "Payload Too Large",
        415 => "Unsupported Media Type",
        422 => "Unprocessable Entity",
        431 => "Request Header Fields Too Large",
        500 => "Internal Server Error",
        501 => "Not Implemented",
        502 => "Bad Gateway",
        _ => "Response"
    };

    // ---- Routing -------------------------------------------------------------------------------------------------

    private async Task<HttpResponseData> DispatchAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.Method == "OPTIONS")
            return new HttpResponseData { Status = 204 };

        if (!IsAuthorized(request))
            return Error(401, "unauthorized", "Provide the configured API token via X-API-Key or Authorization: Bearer.");

        string[] segments = request.Path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.UnescapeDataString).ToArray();

        if (request.Path == "/" && request.Method == "GET")
        {
            return Json(200, new
            {
                service = "virtual-path-core-plc",
                version = "1.0.0",
                description = "PLC simulation parameters, local simulator, AI agent and generated model library.",
                documentation = "/api/v1/openapi.json",
                health = "/api/v1/health"
            });
        }

        if (segments.Length >= 2 && segments[0].Equals("api", StringComparison.OrdinalIgnoreCase)
            && segments[1].Equals("v1", StringComparison.OrdinalIgnoreCase))
        {
            if (segments.Length == 3 && segments[2].Equals("health", StringComparison.OrdinalIgnoreCase))
                return request.Method == "GET" ? Health() : MethodNotAllowed("GET");
            if (segments.Length == 3 && segments[2].Equals("openapi.json", StringComparison.OrdinalIgnoreCase))
                return request.Method == "GET" ? Json(200, BuildOpenApiDocument()) : MethodNotAllowed("GET");

            if (segments.Length == 4 && segments[2].Equals("plc", StringComparison.OrdinalIgnoreCase))
            {
                string resource = segments[3].ToLowerInvariant();
                if (resource == "vendors")
                {
                    if (request.Method == "GET") return ListVendors();
                    if (request.Method == "POST") return RegisterVendor(request);
                    return MethodNotAllowed("GET, POST");
                }
                if (resource == "validate")
                    return request.Method == "POST" ? ValidateScenario(request) : MethodNotAllowed("POST");
                if (resource == "simulate")
                    return request.Method == "POST" ? Simulate(request) : MethodNotAllowed("POST");
                if (resource == "models")
                    return request.Method == "GET" ? ListModels() : MethodNotAllowed("GET");
            }
            if (segments.Length == 5 && segments[2].Equals("plc", StringComparison.OrdinalIgnoreCase))
            {
                if (segments[3].Equals("vendors", StringComparison.OrdinalIgnoreCase))
                    return request.Method == "GET" ? GetVendor(segments[4]) : MethodNotAllowed("GET");
                if (segments[3].Equals("models", StringComparison.OrdinalIgnoreCase))
                    return request.Method == "GET" ? GetModel(segments[4]) : MethodNotAllowed("GET");
            }
            if (segments.Length == 6 && segments[2].Equals("plc", StringComparison.OrdinalIgnoreCase)
                && segments[3].Equals("vendors", StringComparison.OrdinalIgnoreCase)
                && segments[5].Equals("parameters", StringComparison.OrdinalIgnoreCase))
                return request.Method == "GET" ? GetVendorParameters(segments[4]) : MethodNotAllowed("GET");

            if (segments.Length == 4 && segments[2].Equals("ai", StringComparison.OrdinalIgnoreCase)
                && segments[3].Equals("generate", StringComparison.OrdinalIgnoreCase))
                return request.Method == "POST" ? await GenerateAsync(request, ct).ConfigureAwait(false) : MethodNotAllowed("POST");
        }

        return Error(404, "not_found", $"No API endpoint matches {request.Method} {request.Path}. See /api/v1/openapi.json.");
    }

    private bool IsAuthorized(HttpRequest request)
    {
        string token = (_runtime.Settings.ThirdPartyApiToken ?? "").Trim();
        if (token.Length == 0) return true;
        string? presented = null;
        if (request.Headers.TryGetValue("X-API-Key", out string? apiKey) && !string.IsNullOrWhiteSpace(apiKey))
            presented = apiKey.Trim();
        else if (request.Headers.TryGetValue("Authorization", out string? authorization)
                 && authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            presented = authorization[7..].Trim();
        if (string.IsNullOrEmpty(presented)) return false;
        byte[] expected = Encoding.UTF8.GetBytes(token);
        byte[] actual = Encoding.UTF8.GetBytes(presented);
        return expected.Length == actual.Length && CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    // ---- Endpoint handlers ---------------------------------------------------------------------------------------

    private HttpResponseData Health()
    {
        PlcAiSettings settings = _runtime.Settings;
        bool keyConfigured = !string.IsNullOrWhiteSpace(_runtime.ApiKey);
        return Json(200, new
        {
            status = "ok",
            service = "virtual-path-core-plc",
            version = "1.0.0",
            timeUtc = DateTimeOffset.UtcNow,
            profileCount = _runtime.Profiles.All.Count,
            assetCount = _runtime.Assets.Count,
            ai = new
            {
                providerKind = settings.ProviderKind,
                model = settings.Model,
                apiKeyConfigured = keyConfigured
            }
        });
    }

    private HttpResponseData ListVendors()
    {
        IReadOnlyList<PlcVendorProfile> vendors = _runtime.Profiles.All;
        return Json(200, new { count = vendors.Count, vendors });
    }

    private HttpResponseData GetVendor(string id)
    {
        if (!_runtime.Profiles.TryGet(id, out PlcVendorProfile profile))
            return Error(404, "plc_profile_not_found", $"Unknown PLC vendor profile '{id}'.");
        return Json(200, profile);
    }

    private HttpResponseData GetVendorParameters(string id)
    {
        if (!_runtime.Profiles.TryGet(id, out PlcVendorProfile profile))
            return Error(404, "plc_profile_not_found", $"Unknown PLC vendor profile '{id}'.");
        return Json(200, new
        {
            vendorProfileId = profile.Id,
            vendor = profile.Vendor,
            family = profile.Family,
            source = profile.Source,
            parameters = profile.Parameters
        });
    }

    private HttpResponseData RegisterVendor(HttpRequest request)
    {
        PlcVendorProfile profile = ParseBody<PlcVendorProfile>(request);
        string id = (profile.Id ?? "").Trim();
        if (id.Length > 0 && _runtime.Profiles.TryGet(id, out PlcVendorProfile existing)
            && string.Equals(existing.Source, "builtin", StringComparison.OrdinalIgnoreCase))
            return Error(409, "plc_profile_builtin", $"Profile id '{id}' is a built-in profile and cannot be replaced.");
        if (!_runtime.Profiles.TryRegister(profile, "third-party", out IReadOnlyList<string> errors))
            return Error(400, "plc_profile_invalid", "The PLC vendor profile is invalid.", errors);
        _runtime.Profiles.TryGet(profile.Id, out PlcVendorProfile registered);
        return Json(201, new { registered = true, profile = registered });
    }

    private HttpResponseData ValidateScenario(HttpRequest request)
    {
        PlcLocalScenario scenario = ParseBody<PlcLocalScenario>(request);
        IReadOnlyList<string> errors = _runtime.Simulator.Validate(scenario);
        return Json(200, new { valid = errors.Count == 0, errors });
    }

    private HttpResponseData Simulate(HttpRequest request)
    {
        PlcLocalScenario scenario = ParseBody<PlcLocalScenario>(request);
        IReadOnlyList<string> errors = _runtime.Simulator.Validate(scenario);
        if (errors.Count > 0)
            return Error(400, "plc_simulation_invalid", "PLC simulation validation failed.", errors);
        PlcLocalResult result = _runtime.Simulator.Run(scenario);
        return Json(200, result);
    }

    private HttpResponseData ListModels()
    {
        IReadOnlyList<PlcGeneratedAssetSummary> models = _runtime.Assets.ListSummaries();
        return Json(200, new { count = models.Count, models });
    }

    private HttpResponseData GetModel(string id)
    {
        if (!_runtime.Assets.TryGet(id, out PlcGeneratedAsset asset))
            return Error(404, "plc_model_not_found", $"Unknown generated PLC model '{id}'.");
        return Json(200, asset);
    }

    private async Task<HttpResponseData> GenerateAsync(HttpRequest request, CancellationToken ct)
    {
        PlcGenerateRequest body = ParseBody<PlcGenerateRequest>(request);
        if (string.IsNullOrWhiteSpace(body.Prompt))
            return Error(400, "invalid_request", "The 'prompt' field is required.");
        try
        {
            PlcGeneratedAsset asset = await _runtime.GenerateAsync(body.Prompt.Trim(), body.History, ct).ConfigureAwait(false);
            return Json(200, asset);
        }
        catch (PlcAgentException ex)
        {
            return Error(422, "ai_generation_failed", ex.Message, ex.Details);
        }
        catch (PlcAiProviderException ex)
        {
            return Error(502, "ai_provider_error", ex.Message);
        }
    }

    private object BuildOpenApiDocument()
    {
        static Dictionary<string, object> Responses(string okDescription) => new()
        {
            ["200"] = new { description = okDescription },
            ["400"] = new { description = "Invalid request or scenario validation errors" },
            ["401"] = new { description = "API token required or invalid" }
        };
        var paths = new Dictionary<string, object>
        {
            ["/api/v1/health"] = new
            {
                get = new { summary = "Service and AI provider status", responses = new Dictionary<string, object> { ["200"] = new { description = "OK" } } }
            },
            ["/api/v1/plc/vendors"] = new
            {
                get = new { summary = "List built-in and custom/AI PLC vendor profiles with parameter definitions", responses = Responses("Vendor profile list") },
                post = new
                {
                    summary = "Register or replace a custom PLC vendor profile",
                    requestBody = new { required = true, content = new Dictionary<string, object> { ["application/json"] = new { schema = new { type = "object", @ref = "#/components/schemas/PlcVendorProfile" } } } },
                    responses = new Dictionary<string, object> { ["201"] = new { description = "Registered" }, ["400"] = new { description = "Invalid profile" }, ["409"] = new { description = "Built-in profile id is reserved" } }
                }
            },
            ["/api/v1/plc/vendors/{id}"] = new
            {
                get = new { summary = "Get one PLC vendor profile", parameters = new[] { new { name = "id", @in = "path", required = true, schema = new { type = "string" } } }, responses = Responses("Vendor profile") }
            },
            ["/api/v1/plc/vendors/{id}/parameters"] = new
            {
                get = new { summary = "Get parameter definitions (key, unit, min, max, default) for a profile", parameters = new[] { new { name = "id", @in = "path", required = true, schema = new { type = "string" } } }, responses = Responses("Parameter definitions") }
            },
            ["/api/v1/plc/validate"] = new
            {
                post = new
                {
                    summary = "Validate a local PLC scenario without running it",
                    requestBody = new { required = true, content = new Dictionary<string, object> { ["application/json"] = new { schema = new { type = "object", @ref = "#/components/schemas/PlcLocalScenario" } } } },
                    responses = Responses("Validation result")
                }
            },
            ["/api/v1/plc/simulate"] = new
            {
                post = new
                {
                    summary = "Run a local PLC scenario (logic, timers, counters, analog, PID, PWM, HSC) and return trace + results",
                    requestBody = new { required = true, content = new Dictionary<string, object> { ["application/json"] = new { schema = new { type = "object", @ref = "#/components/schemas/PlcLocalScenario" } } } },
                    responses = Responses("Simulation result")
                }
            },
            ["/api/v1/ai/generate"] = new
            {
                post = new
                {
                    summary = "Ask the configured AI agent to generate PLC profile/scenario/model and run the simulation",
                    requestBody = new
                    {
                        required = true,
                        content = new Dictionary<string, object>
                        {
                            ["application/json"] = new
                            {
                                schema = new
                                {
                                    type = "object",
                                    required = new[] { "prompt" },
                                    properties = new
                                    {
                                        prompt = new { type = "string" },
                                        history = new { type = "array", items = new { type = "object", properties = new { role = new { type = "string" }, content = new { type = "string" } } } }
                                    }
                                }
                            }
                        }
                    },
                    responses = new Dictionary<string, object> { ["200"] = new { description = "Generated asset" }, ["422"] = new { description = "AI output failed schema/simulation validation" }, ["502"] = new { description = "AI provider error" } }
                }
            },
            ["/api/v1/plc/models"] = new
            {
                get = new { summary = "List generated PLC models in this session", responses = new Dictionary<string, object> { ["200"] = new { description = "Generated model summaries" } } }
            },
            ["/api/v1/plc/models/{id}"] = new
            {
                get = new { summary = "Get a generated PLC asset (scenario, result, model, profile)", parameters = new[] { new { name = "id", @in = "path", required = true, schema = new { type = "string" } } }, responses = new Dictionary<string, object> { ["200"] = new { description = "Generated PLC asset" }, ["404"] = new { description = "Unknown asset id" } } }
            }
        };
        return new
        {
            openapi = "3.0.3",
            info = new
            {
                title = "Virtual Path Core PLC AI Simulation API",
                version = "1.0.0",
                description = "Third-party access to PLC vendor parameter profiles, the deterministic local PLC simulator, the AI agent and AI-generated 3D model definitions. Responses are JSON (camelCase)."
            },
            servers = new[] { new { url = $"http://127.0.0.1:{Port}" } },
            components = new
            {
                securitySchemes = new
                {
                    ApiKeyHeader = new { type = "apiKey", @in = "header", name = "X-API-Key" },
                    BearerAuth = new { type = "http", scheme = "bearer" }
                },
                schemas = new
                {
                    PlcVendorProfile = new { type = "object" },
                    PlcLocalScenario = new { type = "object" }
                }
            },
            paths
        };
    }

    // ---- JSON / response helpers ---------------------------------------------------------------------------------

    private static T ParseBody<T>(HttpRequest request) where T : class
    {
        if (request.Body.Length == 0)
            throw new HttpProtocolException(400, "invalid_json", "A JSON request body is required.");
        try
        {
            T? value = JsonSerializer.Deserialize<T>(request.Body, JsonOptions);
            return value ?? throw new HttpProtocolException(400, "invalid_json", "The JSON request body must not be null.");
        }
        catch (JsonException ex)
        {
            throw new HttpProtocolException(400, "invalid_json", "The request body is not valid JSON for this endpoint: " + ex.Message);
        }
    }

    private static HttpResponseData Json(int status, object payload)
        => new() { Status = status, Body = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions) };

    private static HttpResponseData Error(int status, string code, string message, IReadOnlyList<string>? details = null)
        => Json(status, details is { Count: > 0 }
            ? new { error = code, message, details }
            : (object)new { error = code, message });

    private static HttpResponseData MethodNotAllowed(string allow)
        => new()
        {
            Status = 405,
            Allow = allow,
            Body = JsonSerializer.SerializeToUtf8Bytes(new { error = "method_not_allowed", message = "Use " + allow + " for this endpoint." }, JsonOptions)
        };
}
