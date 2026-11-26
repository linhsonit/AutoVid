using System.IO;
using System.Text.Json;
using AutoVeo.Models;

namespace AutoVeo.Services;

public interface ISettingsService
{
    AppSettings Current { get; }
    void Save();
}

/// <summary>Loads/saves <see cref="AppSettings"/> as JSON. Writes are atomic (temp file + replace).</summary>
public sealed class SettingsService : ISettingsService
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private readonly string _path;

    public SettingsService(AppPaths paths)
    {
        _path = paths.SettingsPath;
        Current = Load();
    }

    public AppSettings Current { get; private set; }

    public void Save()
    {
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(Current, Options));
        File.Move(tmp, _path, overwrite: true);
    }

    private AppSettings Load()
    {
        try
        {
            if (File.Exists(_path))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_path)) ?? new AppSettings();
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            // Corrupt settings should never prevent startup; fall back to defaults.
        }
        return new AppSettings();
    }
}
