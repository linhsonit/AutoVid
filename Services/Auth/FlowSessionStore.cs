using System.Text.Json;

namespace AutoVeo.Services.Auth;

/// <summary>One browser cookie captured from the embedded Google Flow sign-in.</summary>
public sealed record FlowCookie(string Name, string Value, string Domain, string Path, bool Secure, DateTimeOffset? Expires);

public interface IFlowSessionStore
{
    bool HasSession { get; }
    int CookieCount { get; }

    /// <summary>Replaces the stored session (encrypted with DPAPI via <see cref="ISecretStore"/>).</summary>
    void Save(IEnumerable<FlowCookie> cookies);
    void Clear();

    IReadOnlyList<FlowCookie> GetCookies();

    /// <summary>Builds the <c>Cookie</c> header for a request URL from the stored, non-expired cookies; null if none apply.</summary>
    string? BuildCookieHeader(Uri url);
}

public sealed class FlowSessionStore : IFlowSessionStore
{
    private readonly ISecretStore _secrets;

    public FlowSessionStore(ISecretStore secrets) => _secrets = secrets;

    public bool HasSession => CookieCount > 0;
    public int CookieCount => Load().Count;

    public void Save(IEnumerable<FlowCookie> cookies) =>
        _secrets.Set(SecretKeys.FlowCookies, JsonSerializer.Serialize(cookies.ToList()));

    public void Clear() => _secrets.Remove(SecretKeys.FlowCookies);

    public IReadOnlyList<FlowCookie> GetCookies() => Load();

    public string? BuildCookieHeader(Uri url)
    {
        var now = DateTimeOffset.UtcNow;
        var matching = Load().Where(c =>
            (c.Expires == null || c.Expires > now) &&
            (!c.Secure || url.Scheme == Uri.UriSchemeHttps) &&
            HostMatches(url.Host, c.Domain) &&
            url.AbsolutePath.StartsWith(c.Path, StringComparison.Ordinal))
            .Select(c => $"{c.Name}={c.Value}").ToList();
        return matching.Count == 0 ? null : string.Join("; ", matching);
    }

    private static bool HostMatches(string host, string cookieDomain)
    {
        var d = cookieDomain.TrimStart('.');
        return host.Equals(d, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + d, StringComparison.OrdinalIgnoreCase);
    }

    private List<FlowCookie> Load()
    {
        try
        {
            return _secrets.Get(SecretKeys.FlowCookies) is { } json
                ? JsonSerializer.Deserialize<List<FlowCookie>>(json) ?? new()
                : new();
        }
        catch (JsonException) { return new(); }
    }
}
