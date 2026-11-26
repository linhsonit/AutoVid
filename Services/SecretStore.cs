using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AutoVeo.Services;

public interface ISecretStore
{
    string? Get(string key);
    bool Has(string key);
    void Set(string key, string value);
    void Remove(string key);
}

/// <summary>Well-known secret keys.</summary>
public static class SecretKeys
{
    public const string ApiKey = "gemini.apiKey";
    public const string OAuthClientSecret = "oauth.clientSecret";
    public const string OAuthRefreshToken = "oauth.refreshToken";
    public const string OAuthEmail = "oauth.email";
    public const string ServiceAccountJson = "sa.json";
    public const string FlowCookies = "flow.cookies";
}

/// <summary>
/// Stores all secrets in one file encrypted with Windows DPAPI (<see cref="ProtectedData"/>, CurrentUser scope).
/// Only the same Windows user on the same machine can decrypt it.
/// </summary>
public sealed class DpapiSecretStore : ISecretStore
{
    // Extra entropy ties the blob to this app; it is not a secret.
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("AutoVeo.SecretStore.v1");

    private readonly string _path;
    private readonly object _gate = new();
    private Dictionary<string, string>? _cache;

    public DpapiSecretStore(AppPaths paths) => _path = paths.SecretsPath;

    public string? Get(string key)
    {
        lock (_gate) return Load().TryGetValue(key, out var v) ? v : null;
    }

    public bool Has(string key) => !string.IsNullOrEmpty(Get(key));

    public void Set(string key, string value)
    {
        lock (_gate)
        {
            Load()[key] = value;
            Persist();
        }
    }

    public void Remove(string key)
    {
        lock (_gate)
        {
            if (Load().Remove(key)) Persist();
        }
    }

    private Dictionary<string, string> Load()
    {
        if (_cache != null) return _cache;
        try
        {
            if (File.Exists(_path))
            {
                var plain = ProtectedData.Unprotect(File.ReadAllBytes(_path), Entropy, DataProtectionScope.CurrentUser);
                _cache = JsonSerializer.Deserialize<Dictionary<string, string>>(plain) ?? new();
                return _cache;
            }
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or IOException)
        {
            // Unreadable (different Windows user, corrupt file): start empty; user re-enters credentials.
        }
        return _cache = new Dictionary<string, string>();
    }

    private void Persist()
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(_cache);
        var cipher = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
        var tmp = _path + ".tmp";
        File.WriteAllBytes(tmp, cipher);
        File.Move(tmp, _path, overwrite: true);
    }
}
