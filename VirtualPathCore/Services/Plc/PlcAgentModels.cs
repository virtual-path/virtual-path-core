using System;
using System.Collections.Generic;
using VirtualPathCore.Models.Plc;

namespace VirtualPathCore.Services.Plc;

/// <summary>One turn of the PLC AI chat conversation.</summary>
public sealed record PlcChatMessage(string Role, string Content);

/// <summary>JSON contract the AI agent asks the model to return (fenced or bare JSON is accepted).</summary>
public sealed class PlcAgentPayload
{
    public string? Reply { get; set; }
    public PlcVendorProfile? Profile { get; set; }
    public PlcLocalScenario? Scenario { get; set; }
    public PlcModelSpec? Model { get; set; }
}

/// <summary>Outcome of a single AI agent turn after schema parsing, profile registration, normalization and simulation.</summary>
public sealed record PlcAgentTurn(
    string Reply,
    string RawResponse,
    string ProviderKind,
    string ModelName,
    double ElapsedMs,
    PlcVendorProfile? Profile,
    bool ProfileRegistered,
    PlcLocalScenario Scenario,
    PlcLocalResult Result,
    PlcModelSpec ModelSpec,
    List<string> Warnings);

/// <summary>A generated PLC simulation asset stored in the session library (also returned by the third-party API).</summary>
public sealed record PlcGeneratedAsset(
    string Id,
    string Prompt,
    DateTimeOffset CreatedAt,
    string ProviderKind,
    string ModelName,
    double ElapsedMs,
    string Reply,
    string? RawResponse,
    PlcVendorProfile? Profile,
    bool ProfileRegistered,
    PlcLocalScenario Scenario,
    PlcLocalResult Result,
    PlcModelSpec ModelSpec,
    List<string> Warnings);

/// <summary>Compact listing entry for the generated-model library.</summary>
public sealed record PlcGeneratedAssetSummary(
    string Id,
    string Name,
    string Prompt,
    DateTimeOffset CreatedAt,
    string ProviderKind,
    string ModelName,
    string VendorProfileId,
    string Vendor,
    string Family,
    int ScenarioRungCount,
    int ModelNodeCount,
    long DurationMs,
    int ScanCount);

public sealed record PlcAiConnectionTestResult(bool Ok, string Message, double ElapsedMs);

/// <summary>Raised when the AI answer cannot be parsed or violates the PLC simulation contract.</summary>
public sealed class PlcAgentException : Exception
{
    public IReadOnlyList<string> Details { get; }

    public PlcAgentException(string message, IReadOnlyList<string>? details = null, Exception? inner = null)
        : base(message, inner)
    {
        Details = details ?? Array.Empty<string>();
    }
}

/// <summary>Raised for AI provider transport, HTTP status or response-shape failures.</summary>
public sealed class PlcAiProviderException : Exception
{
    public int? StatusCode { get; }

    public PlcAiProviderException(string message, int? statusCode = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
