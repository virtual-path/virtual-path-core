using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using VirtualPathCore.Models.Plc;

namespace VirtualPathCore.Services.Plc;

/// <summary>Transport abstraction for the PLC AI agent. Implementations return the raw assistant text.</summary>
public interface IPlcAiProvider
{
    Task<string> CompleteAsync(PlcAiSettings settings, string apiKey, string systemPrompt,
        IReadOnlyList<PlcChatMessage> history, CancellationToken cancellationToken = default);
}

/// <summary>Routes calls to the OpenAI-compatible client, Anthropic client or the built-in offline planner.</summary>
public sealed class PlcAiProviderRouter : IPlcAiProvider
{
    private readonly PlcOpenAiCompatibleProvider _openAi;
    private readonly PlcAnthropicProvider _anthropic;

    public PlcAiProviderRouter(HttpClient? httpClient = null)
    {
        _openAi = new PlcOpenAiCompatibleProvider(httpClient);
        _anthropic = new PlcAnthropicProvider(httpClient);
    }

    public Task<string> CompleteAsync(PlcAiSettings settings, string apiKey, string systemPrompt,
        IReadOnlyList<PlcChatMessage> history, CancellationToken cancellationToken = default)
    {
        PlcAiSettings normalized = PlcAiSettings.Normalize(settings);
        return normalized.ProviderKind switch
        {
            PlcAiSettings.ProviderOffline => Task.FromResult(PlcOfflinePlanner.BuildResponseJson(LastUserPrompt(history))),
            PlcAiSettings.ProviderAnthropic => _anthropic.CompleteAsync(normalized, apiKey, systemPrompt, history, cancellationToken),
            _ => _openAi.CompleteAsync(normalized, apiKey, systemPrompt, history, cancellationToken)
        };
    }

    private static string LastUserPrompt(IReadOnlyList<PlcChatMessage> history)
        => history.LastOrDefault(m => string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase))?.Content ?? "";
}

/// <summary>
/// OpenAI-compatible <c>/chat/completions</c> client (OpenAI, DeepSeek, Qwen/DashScope compatible mode, Moonshot,
/// vLLM, Ollama, LM Studio, ...). Plain <see cref="HttpClient"/> + System.Text.Json: no extra NuGet packages.
/// </summary>
public sealed class PlcOpenAiCompatibleProvider : IPlcAiProvider
{
    private static readonly HttpClient SharedClient = new() { Timeout = TimeSpan.FromSeconds(120) };
    private readonly HttpClient _http;

    public PlcOpenAiCompatibleProvider(HttpClient? httpClient = null)
    {
        _http = httpClient ?? SharedClient;
    }

    public async Task<string> CompleteAsync(PlcAiSettings settings, string apiKey, string systemPrompt,
        IReadOnlyList<PlcChatMessage> history, CancellationToken cancellationToken = default)
    {
        string url = ResolveChatCompletionsUrl(settings.BaseUrl);
        var messages = new List<object> { new { role = "system", content = systemPrompt } };
        foreach (PlcChatMessage message in history ?? Array.Empty<PlcChatMessage>())
        {
            if (string.IsNullOrWhiteSpace(message.Content)) continue;
            string role = message.Role is "assistant" or "system" ? message.Role : "user";
            messages.Add(new { role, content = message.Content });
        }
        var payload = new
        {
            model = settings.Model,
            temperature = settings.Temperature,
            messages
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(apiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PlcAiProviderException("The AI endpoint timed out. Check the base URL and network.");
        }
        catch (HttpRequestException ex)
        {
            throw new PlcAiProviderException("Could not reach the AI endpoint: " + ex.Message, inner: ex);
        }

        using (response)
        {
            string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                int code = (int)response.StatusCode;
                string detail = ExtractErrorMessage(body) ?? Truncate(body, 300);
                throw new PlcAiProviderException($"AI endpoint returned HTTP {code}: {(string.IsNullOrWhiteSpace(detail) ? response.ReasonPhrase : detail)}", code);
            }
            return ParseChatCompletionContent(body);
        }
    }

    /// <summary>Resolves a chat-completions URL from base URL variants (<c>.../v1</c>, bare host, or full endpoint).</summary>
    public static string ResolveChatCompletionsUrl(string? baseUrl)
    {
        string trimmed = (baseUrl ?? "").Trim().TrimEnd('/');
        if (trimmed.Length == 0)
            throw new PlcAiProviderException("The AI base URL is empty.");
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new PlcAiProviderException("The AI base URL must be an absolute http(s) URL.");
        string path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            return trimmed;
        if (path.Length == 0)
            return trimmed + "/v1/chat/completions";
        return trimmed + "/chat/completions";
    }

    public static string ParseChatCompletionContent(string body)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement root = doc.RootElement;
            if (root.TryGetProperty("error", out JsonElement errorElement))
            {
                string message = ExtractErrorFromElement(errorElement) ?? "Unknown provider error.";
                throw new PlcAiProviderException("AI endpoint error: " + message);
            }
            if (!root.TryGetProperty("choices", out JsonElement choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                throw new PlcAiProviderException("AI response did not contain any choices.");
            JsonElement first = choices[0];
            if (!first.TryGetProperty("message", out JsonElement messageElement) || !messageElement.TryGetProperty("content", out JsonElement content))
                throw new PlcAiProviderException("AI response did not contain message.content.");
            return ReadContent(content);
        }
        catch (JsonException ex)
        {
            throw new PlcAiProviderException("AI endpoint returned invalid JSON: " + ex.Message, inner: ex);
        }
    }

    internal static string ReadContent(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String)
            return content.GetString() ?? "";
        if (content.ValueKind == JsonValueKind.Array)
        {
            var builder = new StringBuilder();
            foreach (JsonElement part in content.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.String)
                    builder.Append(part.GetString());
                else if (part.ValueKind == JsonValueKind.Object && part.TryGetProperty("text", out JsonElement text) && text.ValueKind == JsonValueKind.String)
                    builder.Append(text.GetString());
            }
            return builder.ToString();
        }
        throw new PlcAiProviderException("AI response message.content was neither text nor a content-part array.");
    }

    internal static string? ExtractErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out JsonElement error))
                return ExtractErrorFromElement(error);
            if (doc.RootElement.TryGetProperty("message", out JsonElement message) && message.ValueKind == JsonValueKind.String)
                return message.GetString();
        }
        catch (JsonException)
        {
            // Fall through to a plain text excerpt.
        }
        return null;
    }

    private static string? ExtractErrorFromElement(JsonElement error)
    {
        if (error.ValueKind == JsonValueKind.String) return error.GetString();
        if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out JsonElement message) && message.ValueKind == JsonValueKind.String)
            return message.GetString();
        return null;
    }

    internal static string Truncate(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        string singleLine = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return singleLine.Length <= max ? singleLine : singleLine[..max] + "...";
    }
}

/// <summary>Anthropic Messages API client (<c>/v1/messages</c>, <c>x-api-key</c> + <c>anthropic-version</c>).</summary>
public sealed class PlcAnthropicProvider : IPlcAiProvider
{
    private static readonly HttpClient SharedClient = new() { Timeout = TimeSpan.FromSeconds(120) };
    private readonly HttpClient _http;

    public PlcAnthropicProvider(HttpClient? httpClient = null)
    {
        _http = httpClient ?? SharedClient;
    }

    public async Task<string> CompleteAsync(PlcAiSettings settings, string apiKey, string systemPrompt,
        IReadOnlyList<PlcChatMessage> history, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new PlcAiProviderException("An API key is required for Anthropic.");
        string url = ResolveMessagesUrl(settings.BaseUrl);
        var messages = history
            .Where(m => !string.IsNullOrWhiteSpace(m.Content) && !string.Equals(m.Role, "system", StringComparison.OrdinalIgnoreCase))
            .Select(m => new { role = m.Role == "assistant" ? "assistant" : "user", content = m.Content })
            .ToList();
        var payload = new
        {
            model = settings.Model,
            max_tokens = 4096,
            temperature = settings.Temperature,
            system = systemPrompt,
            messages
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("x-api-key", apiKey.Trim());
        request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PlcAiProviderException("The AI endpoint timed out. Check the base URL and network.");
        }
        catch (HttpRequestException ex)
        {
            throw new PlcAiProviderException("Could not reach the AI endpoint: " + ex.Message, inner: ex);
        }

        using (response)
        {
            string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                int code = (int)response.StatusCode;
                string detail = PlcOpenAiCompatibleProvider.ExtractErrorMessage(body) ?? PlcOpenAiCompatibleProvider.Truncate(body, 300);
                throw new PlcAiProviderException($"AI endpoint returned HTTP {code}: {(string.IsNullOrWhiteSpace(detail) ? response.ReasonPhrase : detail)}", code);
            }
            return ParseMessagesContent(body);
        }
    }

    public static string ResolveMessagesUrl(string? baseUrl)
    {
        string trimmed = (baseUrl ?? "").Trim().TrimEnd('/');
        if (trimmed.Length == 0)
            throw new PlcAiProviderException("The AI base URL is empty.");
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new PlcAiProviderException("The AI base URL must be an absolute http(s) URL.");
        string path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/messages", StringComparison.OrdinalIgnoreCase))
            return trimmed;
        if (path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            return trimmed + "/messages";
        return trimmed + "/v1/messages";
    }

    public static string ParseMessagesContent(string body)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement root = doc.RootElement;
            if (!root.TryGetProperty("content", out JsonElement content) || content.ValueKind != JsonValueKind.Array)
                throw new PlcAiProviderException("Anthropic response did not contain a content array.");
            var builder = new StringBuilder();
            foreach (JsonElement part in content.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.Object
                    && part.TryGetProperty("type", out JsonElement type) && type.GetString() == "text"
                    && part.TryGetProperty("text", out JsonElement text) && text.ValueKind == JsonValueKind.String)
                    builder.Append(text.GetString());
            }
            if (builder.Length == 0)
                throw new PlcAiProviderException("Anthropic response did not contain any text content.");
            return builder.ToString();
        }
        catch (JsonException ex)
        {
            throw new PlcAiProviderException("AI endpoint returned invalid JSON: " + ex.Message, inner: ex);
        }
    }
}
