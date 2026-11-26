using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AutoVeo.Models;

namespace AutoVeo.Services.Auth;

public sealed record TokenResponse(string AccessToken, DateTimeOffset ExpiresAt, string? RefreshToken, string? Email);

/// <summary>
/// OAuth 2.0 for Desktop Apps: authorization-code flow + PKCE (S256) with a loopback redirect
/// (http://127.0.0.1:{random-port}/). See https://developers.google.com/identity/protocols/oauth2/native-app
/// </summary>
internal sealed class OAuthLoopbackFlow
{
    private const string AuthEndpoint = "https://accounts.google.com/o/oauth2/v2/auth";
    private const string TokenEndpoint = "https://oauth2.googleapis.com/token";
    public const string Scope = "https://www.googleapis.com/auth/cloud-platform openid email";

    private readonly HttpClient _http;

    public OAuthLoopbackFlow(HttpClient http) => _http = http;

    public async Task<TokenResponse> AuthorizeAsync(string clientId, string clientSecret, CancellationToken ct)
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(64));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = Base64Url(RandomNumberGenerator.GetBytes(24));

        var port = GetFreeLoopbackPort();
        var redirectUri = $"http://127.0.0.1:{port}/";

        using var listener = new HttpListener();
        listener.Prefixes.Add(redirectUri);
        listener.Start();

        var authUrl = $"{AuthEndpoint}?response_type=code" +
                      $"&client_id={Uri.EscapeDataString(clientId)}" +
                      $"&redirect_uri={Uri.EscapeDataString(redirectUri)}" +
                      $"&scope={Uri.EscapeDataString(Scope)}" +
                      $"&state={state}&code_challenge={challenge}&code_challenge_method=S256" +
                      "&access_type=offline&prompt=consent";
        Process.Start(new ProcessStartInfo(authUrl) { UseShellExecute = true });

        var code = await WaitForCodeAsync(listener, state, ct);
        return await PostTokenAsync(new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret,
            ["code"] = code,
            ["code_verifier"] = verifier,
            ["redirect_uri"] = redirectUri,
            ["grant_type"] = "authorization_code",
        }, ct);
    }

    public Task<TokenResponse> RefreshAsync(string clientId, string clientSecret, string refreshToken, CancellationToken ct) =>
        PostTokenAsync(new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret,
            ["refresh_token"] = refreshToken,
            ["grant_type"] = "refresh_token",
        }, ct);

    private static async Task<string> WaitForCodeAsync(HttpListener listener, string expectedState, CancellationToken ct)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        // HttpListener has no cancellable accept; closing it aborts the pending GetContextAsync.
        using var reg = linked.Token.Register(listener.Close);

        while (true)
        {
            HttpListenerContext ctx;
            try { ctx = await listener.GetContextAsync(); }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                throw new VeoApiException("Google sign-in timed out (5 minutes). Please try again.");
            }

            var query = ctx.Request.QueryString;
            var code = query["code"];
            var error = query["error"];
            if (code == null && error == null)
            {
                // Browser probes such as /favicon.ico.
                ctx.Response.StatusCode = 404;
                ctx.Response.Close();
                continue;
            }

            var ok = error == null && query["state"] == expectedState;
            var html = ok
                ? "<html><body style='font-family:Segoe UI;text-align:center;margin-top:15%'><h2>Signed in</h2><p>You can close this tab and return to Auto Veo.</p></body></html>"
                : "<html><body style='font-family:Segoe UI;text-align:center;margin-top:15%'><h2>Sign-in failed</h2><p>Return to Auto Veo and try again.</p></body></html>";
            var bytes = Encoding.UTF8.GetBytes(html);
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes, CancellationToken.None);
            ctx.Response.Close();

            if (error != null) throw new VeoApiException($"Google sign-in was not completed ({error}).");
            if (!ok) throw new VeoApiException("Google sign-in failed: state mismatch (possible CSRF).");
            return code!;
        }
    }

    private async Task<TokenResponse> PostTokenAsync(Dictionary<string, string> form, CancellationToken ct)
    {
        using var resp = await _http.PostAsync(TokenEndpoint, new FormUrlEncodedContent(form), ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        var json = JsonNode.Parse(text);
        if (!resp.IsSuccessStatusCode)
        {
            var err = (string?)json?["error"];
            var desc = (string?)json?["error_description"];
            if (err == "invalid_grant")
                throw new VeoApiException("Your Google session expired or was revoked. Please sign in again in Settings.");
            throw new VeoApiException($"Google token request failed: {desc ?? err ?? resp.ReasonPhrase}");
        }

        var expiresIn = (int?)json?["expires_in"] ?? 3600;
        return new TokenResponse(
            (string)json!["access_token"]!,
            DateTimeOffset.UtcNow.AddSeconds(expiresIn),
            (string?)json["refresh_token"],
            ExtractEmail((string?)json["id_token"]));
    }

    private static string? ExtractEmail(string? idToken)
    {
        // The id_token came straight from Google over TLS, so decoding without signature validation is fine for display only.
        var parts = idToken?.Split('.');
        if (parts is not { Length: 3 }) return null;
        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            return (string?)JsonNode.Parse(Convert.FromBase64String(payload))?["email"];
        }
        catch { return null; }
    }

    private static int GetFreeLoopbackPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    internal static string Base64Url(byte[] data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
