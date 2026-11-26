using System.Net.Http;
using System.Net.Http.Headers;
using AutoVeo.Models;

namespace AutoVeo.Services.Auth;

public interface IAuthService
{
    /// <summary>Returns a user-facing description of what is missing, or null when requests can be authenticated.</summary>
    string? GetConfigurationProblem();

    /// <summary>Adds the API-key header or Bearer token to an outgoing request.</summary>
    Task ApplyAsync(HttpRequestMessage request, CancellationToken ct);

    /// <summary>Interactive Google sign-in (OAuth + PKCE). Returns the signed-in e-mail if known.</summary>
    Task<string?> SignInAsync(CancellationToken ct);

    /// <summary>Forgets the OAuth refresh token and cached access token.</summary>
    void SignOut();

    /// <summary>E-mail of the OAuth account / service account if known.</summary>
    string? AccountEmail { get; }

    /// <summary>Project ID embedded in the stored service-account key, if any.</summary>
    string? ServiceAccountProjectId { get; }

    /// <summary>Drops cached tokens (call after credentials/settings change).</summary>
    void InvalidateCache();
}

/// <summary>
/// Facade over the three credential types. Access tokens are cached in memory until 60 s before expiry;
/// long-lived secrets only ever touch disk through <see cref="ISecretStore"/> (DPAPI).
/// </summary>
public sealed class AuthService : IAuthService
{
    private readonly ISettingsService _settings;
    private readonly ISecretStore _secrets;
    private readonly IFlowSessionStore _flow;
    private readonly OAuthLoopbackFlow _oauth;
    private readonly ServiceAccountTokenProvider _serviceAccount;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private TokenResponse? _cached;

    public AuthService(HttpClient http, ISettingsService settings, ISecretStore secrets, IFlowSessionStore flow)
    {
        _settings = settings;
        _secrets = secrets;
        _flow = flow;
        _oauth = new OAuthLoopbackFlow(http);
        _serviceAccount = new ServiceAccountTokenProvider(http);
    }

    public string? AccountEmail => _settings.Current.AuthMode switch
    {
        AuthMode.OAuth => _secrets.Get(SecretKeys.OAuthEmail),
        AuthMode.ServiceAccount => TryReadServiceAccountEmail(),
        _ => null,
    };

    public string? ServiceAccountProjectId =>
        _secrets.Get(SecretKeys.ServiceAccountJson) is { } json ? ServiceAccountTokenProvider.GetProjectId(json) : null;

    public string? GetConfigurationProblem()
    {
        var s = _settings.Current;
        if (string.IsNullOrWhiteSpace(s.ModelId)) return "Enter a Model ID.";

        if (s.Backend == ApiBackend.GoogleFlow)
            return _flow.HasSession ? null : "Not signed in to Google Flow. Open Settings and click \"Sign in to Google Flow\".";

        if (s.Backend == ApiBackend.GeminiApi)
            return _secrets.Has(SecretKeys.ApiKey) ? null : "No Gemini API key is configured. Open Settings and paste your key from Google AI Studio.";

        if (string.IsNullOrWhiteSpace(s.Location)) return "Enter a Vertex AI location (e.g. us-central1) in Settings.";
        if (string.IsNullOrWhiteSpace(s.ProjectId) && string.IsNullOrWhiteSpace(ServiceAccountProjectId))
            return "Enter your Google Cloud project ID in Settings.";

        return s.AuthMode switch
        {
            AuthMode.OAuth => _secrets.Has(SecretKeys.OAuthRefreshToken) ? null : "You are not signed in. Open Settings and click \"Sign in with Google\".",
            AuthMode.ServiceAccount => _secrets.Has(SecretKeys.ServiceAccountJson) ? null : "No service-account key imported. Open Settings and import the JSON key file.",
            _ => "Vertex AI requires OAuth sign-in or a service account.",
        };
    }

    public async Task ApplyAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var s = _settings.Current;
        if (s.Backend == ApiBackend.GoogleFlow)
        {
            request.Headers.Remove("Cookie");
            if (_flow.BuildCookieHeader(request.RequestUri!) is { } cookies) request.Headers.TryAddWithoutValidation("Cookie", cookies);
            return;
        }
        if (s.Backend == ApiBackend.GeminiApi)
        {
            var key = _secrets.Get(SecretKeys.ApiKey) ?? throw new VeoApiException("No Gemini API key is configured.");
            request.Headers.Remove("x-goog-api-key");
            request.Headers.Add("x-goog-api-key", key);
            return;
        }

        var token = await GetAccessTokenAsync(ct);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    public async Task<string?> SignInAsync(CancellationToken ct)
    {
        var clientId = _settings.Current.OAuthClientId.Trim();
        var clientSecret = _secrets.Get(SecretKeys.OAuthClientSecret);
        if (clientId.Length == 0 || string.IsNullOrEmpty(clientSecret))
            throw new VeoApiException("Enter the OAuth client ID and client secret first (Google Cloud Console → Credentials → Desktop app).");

        var token = await _oauth.AuthorizeAsync(clientId, clientSecret, ct);
        if (string.IsNullOrEmpty(token.RefreshToken))
            throw new VeoApiException("Google did not return a refresh token. Remove the app from https://myaccount.google.com/permissions and try again.");

        _secrets.Set(SecretKeys.OAuthRefreshToken, token.RefreshToken);
        if (token.Email != null) _secrets.Set(SecretKeys.OAuthEmail, token.Email);
        _cached = token;
        return token.Email;
    }

    public void SignOut()
    {
        _secrets.Remove(SecretKeys.OAuthRefreshToken);
        _secrets.Remove(SecretKeys.OAuthEmail);
        _flow.Clear();
        InvalidateCache();
    }

    public void InvalidateCache() => _cached = null;

    private async Task<string> GetAccessTokenAsync(CancellationToken ct)
    {
        await _tokenLock.WaitAsync(ct);
        try
        {
            if (_cached != null && _cached.ExpiresAt > DateTimeOffset.UtcNow.AddSeconds(60))
                return _cached.AccessToken;

            var s = _settings.Current;
            if (s.AuthMode == AuthMode.ServiceAccount)
            {
                var json = _secrets.Get(SecretKeys.ServiceAccountJson) ?? throw new VeoApiException("No service-account key imported.");
                _cached = await _serviceAccount.GetTokenAsync(json, ct);
            }
            else
            {
                var refresh = _secrets.Get(SecretKeys.OAuthRefreshToken) ?? throw new VeoApiException("You are not signed in.");
                var secret = _secrets.Get(SecretKeys.OAuthClientSecret) ?? "";
                try
                {
                    _cached = await _oauth.RefreshAsync(s.OAuthClientId.Trim(), secret, refresh, ct);
                }
                catch (VeoApiException)
                {
                    // Revoked/expired refresh token: force a fresh interactive sign-in.
                    _secrets.Remove(SecretKeys.OAuthRefreshToken);
                    throw;
                }
            }
            return _cached.AccessToken;
        }
        finally { _tokenLock.Release(); }
    }

    private string? TryReadServiceAccountEmail()
    {
        try
        {
            return _secrets.Get(SecretKeys.ServiceAccountJson) is { } json
                ? (string?)System.Text.Json.Nodes.JsonNode.Parse(json)?["client_email"]
                : null;
        }
        catch { return null; }
    }
}
