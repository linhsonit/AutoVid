using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoVeo.Models;

namespace AutoVeo.Services.Auth;

/// <summary>Exchanges a service-account key (JSON file contents) for an access token via a signed JWT (RFC 7523).</summary>
internal sealed class ServiceAccountTokenProvider
{
    private readonly HttpClient _http;

    public ServiceAccountTokenProvider(HttpClient http) => _http = http;

    public static string? GetProjectId(string serviceAccountJson)
    {
        try { return (string?)JsonNode.Parse(serviceAccountJson)?["project_id"]; }
        catch (JsonException) { return null; }
    }

    /// <summary>Validates the key file shape and returns a human-readable error, or null if valid.</summary>
    public static string? Validate(string json)
    {
        try
        {
            var n = JsonNode.Parse(json);
            if ((string?)n?["type"] != "service_account") return "This is not a service-account key file (\"type\" must be \"service_account\").";
            if (string.IsNullOrEmpty((string?)n["client_email"]) || string.IsNullOrEmpty((string?)n["private_key"]))
                return "The key file is missing client_email or private_key.";
            return null;
        }
        catch (JsonException) { return "The file is not valid JSON."; }
    }

    public async Task<TokenResponse> GetTokenAsync(string serviceAccountJson, CancellationToken ct)
    {
        var key = JsonNode.Parse(serviceAccountJson)!;
        var email = (string)key["client_email"]!;
        var tokenUri = (string?)key["token_uri"] ?? "https://oauth2.googleapis.com/token";

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var header = OAuthLoopbackFlow.Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", typ = "JWT" }));
        var claims = OAuthLoopbackFlow.Base64Url(JsonSerializer.SerializeToUtf8Bytes(new
        {
            iss = email,
            scope = "https://www.googleapis.com/auth/cloud-platform",
            aud = tokenUri,
            iat = now,
            exp = now + 3600,
        }));

        using var rsa = RSA.Create();
        rsa.ImportFromPem((string)key["private_key"]!);
        var signature = rsa.SignData(Encoding.ASCII.GetBytes($"{header}.{claims}"), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var assertion = $"{header}.{claims}.{OAuthLoopbackFlow.Base64Url(signature)}";

        using var resp = await _http.PostAsync(tokenUri, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
            ["assertion"] = assertion,
        }), ct);
        var json = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct));
        if (!resp.IsSuccessStatusCode)
            throw new VeoApiException($"Service-account authentication failed: {(string?)json?["error_description"] ?? (string?)json?["error"] ?? resp.ReasonPhrase}");

        return new TokenResponse(
            (string)json!["access_token"]!,
            DateTimeOffset.UtcNow.AddSeconds((int?)json["expires_in"] ?? 3600),
            null, email);
    }
}
