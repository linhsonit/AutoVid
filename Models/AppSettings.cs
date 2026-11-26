namespace AutoVeo.Models;

/// <summary>Which Google endpoint family is used.</summary>
public enum ApiBackend
{
    /// <summary>generativelanguage.googleapis.com (Google AI Studio key).</summary>
    GeminiApi,
    /// <summary>{location}-aiplatform.googleapis.com (Vertex AI / Gemini Enterprise Agent Platform).</summary>
    VertexAi,
    /// <summary>Unofficial: the signed-in Google Flow web session (cookies captured in-app).</summary>
    GoogleFlow
}

/// <summary>How requests are authenticated.</summary>
public enum AuthMode
{
    ApiKey,
    OAuth,
    ServiceAccount,
    FlowSession
}

/// <summary>
/// Non-secret, user-editable settings persisted as JSON in %LocalAppData%\AutoVeo\settings.json.
/// Secrets (API key, OAuth client secret, refresh token, service-account JSON) live in the DPAPI store.
/// </summary>
public sealed class AppSettings
{
    public ApiBackend Backend { get; set; } = ApiBackend.GeminiApi;
    public AuthMode AuthMode { get; set; } = AuthMode.ApiKey;
    public string ModelId { get; set; } = KnownModels.GeminiApiDefault;

    /// <summary>Vertex AI only. If empty, the service account's project_id is used.</summary>
    public string ProjectId { get; set; } = "";
    /// <summary>Vertex AI only. Use "global" for the global endpoint.</summary>
    public string Location { get; set; } = "us-central1";

    /// <summary>OAuth 2.0 "Desktop app" client ID (the client secret is stored encrypted).</summary>
    public string OAuthClientId { get; set; } = "";

    public int PollIntervalSeconds { get; set; } = 10;
    public int TimeoutMinutes { get; set; } = 15;

    /// <summary>How many generation jobs may run at the same time; the rest wait in the queue.</summary>
    public int MaxParallelJobs { get; set; } = 3;
}

public static class KnownModels
{
    public const string GeminiApiDefault = "gemini-omni-1.2-flash";
    public const string VertexDefault = "veo-3.1-generate-001";

    public static readonly IReadOnlyList<string> All = new[]
    {
        "gemini-omni-1.2-flash",
        "veo-3.1-generate-001",
        "veo-3.1-fast-generate-001",
        "veo-3.1",
    };

    public const string FlowDefault = "veo-3.1";

    public static string DefaultFor(ApiBackend backend) => backend switch
    {
        ApiBackend.VertexAi => VertexDefault,
        ApiBackend.GoogleFlow => FlowDefault,
        _ => GeminiApiDefault,
    };

    /// <summary>Gemini Omni models use the Interactions API instead of Veo's predictLongRunning.</summary>
    public static bool IsOmni(string modelId) => modelId.Contains("omni", StringComparison.OrdinalIgnoreCase);

    public static readonly IReadOnlyList<int> OmniDurations = Enumerable.Range(3, 13).ToArray(); // 3..15 s
    public static readonly IReadOnlyList<int> VeoDurations = new[] { 4, 6, 8 };
    public static readonly IReadOnlyList<string> OmniResolutions = new[] { "360p", "720p", "1080p", "4k" };
    public static readonly IReadOnlyList<string> VeoResolutions = new[] { "720p", "1080p" };
}
