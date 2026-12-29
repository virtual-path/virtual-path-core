using System;
using System.IO;
using System.Text.Json;
using VirtualPathCore.Models.Plc;

namespace VirtualPathCore.Services.Plc;

/// <summary>
/// Persists <see cref="PlcAiSettings"/> in <c>%APPDATA%\VirtualPathCore\plc-studio.json</c> (a dedicated file next
/// to, never inside, the normal Core settings.json). The model API key is deliberately not part of
/// <see cref="PlcAiSettings"/> and therefore never written to disk; supply it per session or via the
/// <see cref="PlcAiSettings.ApiKeyEnvironmentVariable"/> environment variable.
/// </summary>
public sealed class PlcStudioStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _filePath;

    public static string DefaultFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VirtualPathCore", "plc-studio.json");

    public PlcStudioStore(string? filePath = null)
    {
        _filePath = string.IsNullOrWhiteSpace(filePath) ? DefaultFilePath : filePath!;
    }

    public string FilePath => _filePath;

    public PlcAiSettings Load()
    {
        try
        {
            if (File.Exists(_filePath))
            {
                string json = File.ReadAllText(_filePath);
                PlcAiSettings? loaded = JsonSerializer.Deserialize<PlcAiSettings>(json, JsonOptions);
                return PlcAiSettings.Normalize(loaded);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[PlcStudioStore] load failed: {ex.Message}");
        }
        return PlcAiSettings.Normalize(new PlcAiSettings());
    }

    public void Save(PlcAiSettings settings)
    {
        try
        {
            string? folder = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrWhiteSpace(folder))
                Directory.CreateDirectory(folder);
            PlcAiSettings normalized = PlcAiSettings.Normalize(settings);
            File.WriteAllText(_filePath, JsonSerializer.Serialize(normalized, JsonOptions));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[PlcStudioStore] save failed: {ex.Message}");
        }
    }
}
