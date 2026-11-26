using System.IO;
namespace AutoVeo.Services;

/// <summary>Central place for every on-disk location the app uses (all under %LocalAppData%\AutoVeo).</summary>
public sealed class AppPaths
{
    public AppPaths()
    {
        Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AutoVeo");
        CacheDirectory = Path.Combine(Root, "cache");
        Directory.CreateDirectory(CacheDirectory);
    }

    public string Root { get; }
    public string CacheDirectory { get; }
    public string DatabasePath => Path.Combine(Root, "history.db");
    public string SettingsPath => Path.Combine(Root, "settings.json");
    public string SecretsPath => Path.Combine(Root, "secrets.bin");
}
