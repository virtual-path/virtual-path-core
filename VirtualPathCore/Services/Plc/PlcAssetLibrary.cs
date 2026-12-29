using System;
using System.Collections.Generic;
using System.Linq;
using VirtualPathCore.Models.Plc;

namespace VirtualPathCore.Services.Plc;

/// <summary>Thread-safe in-memory library of AI-generated PLC simulation assets for the current session.</summary>
public sealed class PlcAssetLibrary
{
    public const int MaxAssets = 100;

    private readonly object _sync = new();
    private readonly List<PlcGeneratedAsset> _assets = new();

    public event Action? Changed;

    public PlcGeneratedAsset Add(PlcAgentTurn turn, string prompt)
    {
        ArgumentNullException.ThrowIfNull(turn);
        var asset = new PlcGeneratedAsset(
            Id: "plc-" + Guid.NewGuid().ToString("N")[..12],
            Prompt: (prompt ?? "").Trim(),
            CreatedAt: DateTimeOffset.UtcNow,
            ProviderKind: turn.ProviderKind,
            ModelName: turn.ModelName,
            ElapsedMs: turn.ElapsedMs,
            Reply: turn.Reply,
            RawResponse: turn.RawResponse,
            Profile: turn.Profile,
            ProfileRegistered: turn.ProfileRegistered,
            Scenario: turn.Scenario,
            Result: turn.Result,
            ModelSpec: turn.ModelSpec,
            Warnings: turn.Warnings.ToList());
        lock (_sync)
        {
            _assets.Insert(0, asset);
            if (_assets.Count > MaxAssets)
                _assets.RemoveRange(MaxAssets, _assets.Count - MaxAssets);
        }
        Changed?.Invoke();
        return asset;
    }

    /// <summary>Replaces a stored asset (for example after the user edits parameters and re-runs it).</summary>
    public bool Update(PlcGeneratedAsset asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        lock (_sync)
        {
            int index = _assets.FindIndex(a => string.Equals(a.Id, asset.Id, StringComparison.OrdinalIgnoreCase));
            if (index < 0) return false;
            _assets[index] = asset;
        }
        Changed?.Invoke();
        return true;
    }

    public bool TryGet(string? id, out PlcGeneratedAsset asset)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            string key = id.Trim();
            lock (_sync)
            {
                PlcGeneratedAsset? found = _assets.FirstOrDefault(a => string.Equals(a.Id, key, StringComparison.OrdinalIgnoreCase));
                if (found != null)
                {
                    asset = found;
                    return true;
                }
            }
        }
        asset = null!;
        return false;
    }

    public IReadOnlyList<PlcGeneratedAsset> All
    {
        get
        {
            lock (_sync) return _assets.ToList();
        }
    }

    public int Count
    {
        get
        {
            lock (_sync) return _assets.Count;
        }
    }

    public IReadOnlyList<PlcGeneratedAssetSummary> ListSummaries()
    {
        lock (_sync)
        {
            return _assets.Select(Summarize).ToList();
        }
    }

    public static PlcGeneratedAssetSummary Summarize(PlcGeneratedAsset asset)
    {
        PlcVendorProfile? profile = asset.Profile;
        return new PlcGeneratedAssetSummary(
            Id: asset.Id,
            Name: string.IsNullOrWhiteSpace(asset.Scenario?.Name) ? asset.ModelSpec?.Name ?? "PLC Simulation" : asset.Scenario!.Name!,
            Prompt: asset.Prompt,
            CreatedAt: asset.CreatedAt,
            ProviderKind: asset.ProviderKind,
            ModelName: asset.ModelName,
            VendorProfileId: asset.Scenario?.VendorProfileId ?? asset.Result?.VendorProfileId ?? "",
            Vendor: profile?.Vendor ?? asset.Result?.Vendor ?? "",
            Family: profile?.Family ?? asset.Result?.Family ?? "",
            ScenarioRungCount: asset.Scenario?.Rungs?.Count ?? 0,
            ModelNodeCount: asset.ModelSpec?.Nodes?.Count ?? 0,
            DurationMs: asset.Result?.DurationMs ?? asset.Scenario?.DurationMs ?? 0,
            ScanCount: asset.Result?.ScanCount ?? 0);
    }

    public void Clear()
    {
        lock (_sync) _assets.Clear();
        Changed?.Invoke();
    }
}
