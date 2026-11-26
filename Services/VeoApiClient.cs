using System.IO;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using AutoVeo.Helpers;
using AutoVeo.Models;
using AutoVeo.Services.Auth;

namespace AutoVeo.Services;

public interface IVeoApiClient
{
    /// <summary>
    /// Submits a text-to-video or image-to-video job, polls the long-running operation until done,
    /// downloads the MP4 into the cache folder and returns its path.
    /// </summary>
    /// <exception cref="VeoApiException">Any API, auth, validation, safety-filter or timeout failure (user-friendly message).</exception>
    /// <exception cref="OperationCanceledException">The caller cancelled via <paramref name="ct"/>.</exception>
    Task<GenerationResult> GenerateAsync(GenerationRequest request, IProgress<GenerationProgress>? progress, CancellationToken ct);

    /// <summary>Validates the saved credentials/model with a cheap call; returns a user-facing one-line result.</summary>
    Task<string> TestConnectionAsync(CancellationToken ct);
}

/// <summary>
/// REST client for Veo on both backends:
///  • Gemini API : POST   v1beta/models/{model}:predictLongRunning        → GET v1beta/{operation.name}
///  • Vertex AI  : POST   .../publishers/google/models/{model}:predictLongRunning → POST ...:fetchPredictOperation
/// </summary>
public sealed class VeoApiClient : IVeoApiClient
{
    private const string GeminiBase = "https://generativelanguage.googleapis.com/v1beta";
    private const int MaxConsecutivePollFailures = 5;
    private const int MaxSubmitAttempts = 4;

    private readonly HttpClient _http;
    private readonly ISettingsService _settings;
    private readonly IAuthService _auth;
    private readonly AppPaths _paths;

    private readonly IFlowGenerationClient _flow;

    public VeoApiClient(HttpClient http, ISettingsService settings, IAuthService auth, AppPaths paths, IFlowGenerationClient flow)
    {
        _flow = flow;
        _http = http;
        _settings = settings;
        _auth = auth;
        _paths = paths;
    }

    public async Task<GenerationResult> GenerateAsync(GenerationRequest request, IProgress<GenerationProgress>? progress, CancellationToken ct)
    {
        var settings = _settings.Current;
        Validate(request);
        if (_auth.GetConfigurationProblem() is { } problem) throw new VeoApiException(problem);

        var clock = Stopwatch.StartNew();
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMinutes(Math.Max(1, settings.TimeoutMinutes)));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        try
        {
            if (settings.Backend == ApiBackend.GoogleFlow)
                return await _flow.GenerateAsync(request, progress, linked.Token);

            if (settings.Backend == ApiBackend.GeminiApi)
            {
                if (!KnownModels.IsOmni(request.ModelId))
                    throw new VeoApiException(
                        "Veo is no longer available on the Gemini API (Veo 3.1 Preview was shut down on Oct 22, 2026). " +
                        "Use gemini-omni-1.2-flash here, or switch to Vertex AI for veo-3.1-generate-001.");
                return await GenerateOmniAsync(request, progress, clock, linked.Token);
            }

            progress?.Report(new("Preparing request…", clock.Elapsed));
            var body = await BuildBodyAsync(request, settings, linked.Token);

            progress?.Report(new("Submitting to Google…", clock.Elapsed));
            var submit = await SubmitWithBackoffAsync($"{ModelUrl(settings)}:predictLongRunning", body, progress, clock, linked.Token);
            var operationName = (string?)submit["name"] ?? throw new VeoApiException("Google did not return an operation name.");

            var op = await PollAsync(settings, operationName, progress, clock, linked.Token);

            if (op["error"] is JsonNode err)
                throw new VeoApiException($"Generation failed: {(string?)err["message"] ?? "unknown error"} (code {(string?)err["code"]}).");

            progress?.Report(new("Downloading video…", clock.Elapsed, GenerationPhase.Polling));
            var videoPath = NewCachePath();
            await SaveVideoAsync(op, settings, videoPath, linked.Token);

            return new GenerationResult(videoPath, operationName, clock.Elapsed);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new VeoApiException(
                $"Timed out after {settings.TimeoutMinutes} minutes. Generation can take several minutes at peak times; raise the timeout in Settings or try again." +
                (settings.Backend == ApiBackend.GoogleFlow ? $"\n(Diagnostics saved to {Path.Combine(_paths.Root, "flow-debug")})" : ""));
        }
    }

    // ---------- Gemini Omni (Interactions API) ----------

    private async Task<GenerationResult> GenerateOmniAsync(GenerationRequest r, IProgress<GenerationProgress>? progress, Stopwatch clock, CancellationToken ct)
    {
        progress?.Report(new("Preparing request…", clock.Elapsed));

        JsonNode input = r.Prompt;
        if (r.ImagePath != null)
        {
            // Image first, then text, as in Google's image-to-video example.
            var (b64, mime) = await ImageHelper.EncodeAsync(r.ImagePath, ct);
            input = new JsonArray(
                new JsonObject { ["type"] = "image", ["data"] = b64, ["mime_type"] = mime },
                new JsonObject { ["type"] = "text", ["text"] = r.Prompt });
        }

        var body = new JsonObject
        {
            ["model"] = r.ModelId,
            ["input"] = input,
            ["response_format"] = new JsonObject
            {
                ["type"] = "video",
                ["aspect_ratio"] = r.AspectRatio,
                ["resolution"] = r.Resolution,
                ["duration"] = $"{r.DurationSeconds}s",
            },
            ["background"] = true,
            ["store"] = true,
        };

        progress?.Report(new("Submitting to Google…", clock.Elapsed));
        var created = await SubmitWithBackoffAsync($"{GeminiBase}/interactions", body, progress, clock, ct);
        var id = (string?)created["id"] ?? throw new VeoApiException("Google did not return an interaction id.");

        var interval = TimeSpan.FromSeconds(Math.Clamp(_settings.Current.PollIntervalSeconds, 2, 60));
        var node = created;
        var polls = 0;
        var failures = 0;
        while (IsOmniPending((string?)node["status"]))
        {
            progress?.Report(new($"Generating… (check #{polls + 1})", clock.Elapsed, GenerationPhase.Polling));
            await Task.Delay(interval, ct);
            polls++;
            try
            {
                node = await SendJsonAsync(HttpMethod.Get, $"{GeminiBase}/interactions/{id}", null, ct);
                failures = 0;
            }
            catch (VeoApiException ex) when (ex.IsTransient && ++failures < MaxConsecutivePollFailures)
            {
                progress?.Report(new($"Temporary problem, retrying… ({ex.Message})", clock.Elapsed, GenerationPhase.Polling));
            }
        }

        var status = (string?)node["status"];
        if (status != "completed") throw new VeoApiException(OmniFailureMessage(node, status));

        progress?.Report(new("Downloading video…", clock.Elapsed, GenerationPhase.Polling));
        var path = NewCachePath();
        await SaveOmniVideoAsync(node, path, ct);
        return new GenerationResult(path, id, clock.Elapsed);
    }

    private static bool IsOmniPending(string? status) => status is "in_progress" or "queued" or "requires_action" or null;

    private static string OmniFailureMessage(JsonNode node, string? status)
    {
        var err = node["errors"]?[0];
        var code = (string?)err?["code"];
        var msg = (string?)err?["message"];
        if (code == "RESOURCE_EXHAUSTED")
            return "Google reports the quota for this API key is exhausted (RESOURCE_EXHAUSTED). " +
                   "Video generation needs a key from a project with billing enabled (paid tier); check usage and limits in Google AI Studio.";
        if (code is "INVALID_ARGUMENT" or "FAILED_PRECONDITION")
            return $"Google rejected the request ({code}): {msg}";
        return $"Generation {status ?? "failed"}: {msg ?? "no details returned"}{(code != null ? $" ({code})" : "")}";
    }

    private async Task SaveOmniVideoAsync(JsonNode node, string destination, CancellationToken ct)
    {
        foreach (var step in node["steps"] as JsonArray ?? new JsonArray())
        {
            if ((string?)step?["type"] != "model_output") continue;
            foreach (var part in step["content"] as JsonArray ?? new JsonArray())
            {
                if ((string?)part?["type"] != "video") continue;
                if ((string?)part["data"] is { Length: > 0 } b64)
                {
                    await WriteAtomicAsync(destination, await Task.Run(() => Convert.FromBase64String(b64), ct), ct);
                    return;
                }
                if ((string?)part["uri"] is { Length: > 0 } uri)
                {
                    await DownloadAsync(uri, destination, ct);
                    return;
                }
            }
        }
        throw new VeoApiException("Google returned no video (it may have been blocked by safety filters). Try changing the prompt or image.");
    }

    /// <summary>Cheap authenticated call used by Settings → "Test connection". Returns a user-facing result line.</summary>
    public async Task<string> TestConnectionAsync(CancellationToken ct)
    {
        if (_auth.GetConfigurationProblem() is { } problem) return problem;
        var s = _settings.Current;
        if (s.Backend == ApiBackend.GoogleFlow) return "Flow session is saved. Generation runs through an embedded browser signed in with it.";
        try
        {
            if (s.Backend == ApiBackend.GeminiApi)
            {
                var m = await SendJsonAsync(HttpMethod.Get, $"{GeminiBase}/models/{Uri.EscapeDataString(s.ModelId.Trim())}", null, ct);
                var methods = (m["supportedGenerationMethods"] as JsonArray)?.Select(x => x?.ToString()).ToList() ?? new();
                return methods.Contains("generateContent")
                    ? $"OK — key is valid and can see {s.ModelId}."
                    : $"Key is valid, but {s.ModelId} does not support video generation here.";
            }
            await SendJsonAsync(HttpMethod.Get, $"https://{(s.Location == "global" ? "" : s.Location + "-")}aiplatform.googleapis.com/v1/projects/{(string.IsNullOrWhiteSpace(s.ProjectId) ? _auth.ServiceAccountProjectId : s.ProjectId.Trim())}/locations/{s.Location}/publishers/google/models/{Uri.EscapeDataString(s.ModelId.Trim())}", null, ct);
            return "OK — Vertex AI credentials are valid.";
        }
        catch (VeoApiException ex) { return ex.Message; }
    }

    // ---------- request building ----------

    private static void Validate(GenerationRequest r)
    {
        if (string.IsNullOrWhiteSpace(r.Prompt) && r.ImagePath == null)
            throw new VeoApiException("Enter a prompt (or choose an image).");
        if (!KnownModels.IsOmni(r.ModelId) && r.Resolution == "1080p" && r.DurationSeconds != 8)
            throw new VeoApiException("1080p is only available for 8-second Veo videos.");
        if (KnownModels.IsOmni(r.ModelId) && r.DurationSeconds is < 3 or > 15)
            throw new VeoApiException("Gemini Omni supports durations from 3 to 15 seconds.");
        if (r.ImagePath != null) ImageHelper.ValidateAndGetMime(r.ImagePath);
    }

    private static async Task<JsonObject> BuildBodyAsync(GenerationRequest r, AppSettings s, CancellationToken ct)
    {
        var instance = new JsonObject { ["prompt"] = r.Prompt };
        if (r.ImagePath != null)
        {
            // Image-to-video: the image is used as the first frame.
            var (b64, mime) = await ImageHelper.EncodeAsync(r.ImagePath, ct);
            instance["image"] = new JsonObject { ["bytesBase64Encoded"] = b64, ["mimeType"] = mime };
        }

        var parameters = new JsonObject
        {
            ["aspectRatio"] = r.AspectRatio,
            ["resolution"] = r.Resolution,
            ["durationSeconds"] = r.DurationSeconds,
        };
        if (s.Backend == ApiBackend.VertexAi)
        {
            // The Gemini API always renders audio for Veo 3.x and rejects this flag; Vertex AI accepts it.
            parameters["generateAudio"] = r.GenerateAudio;
            parameters["sampleCount"] = 1;
        }

        return new JsonObject { ["instances"] = new JsonArray(instance), ["parameters"] = parameters };
    }

    private string ModelUrl(AppSettings s)
    {
        var model = Uri.EscapeDataString(s.ModelId.Trim());
        if (s.Backend == ApiBackend.GeminiApi) return $"{GeminiBase}/models/{model}";

        var project = string.IsNullOrWhiteSpace(s.ProjectId) ? _auth.ServiceAccountProjectId : s.ProjectId.Trim();
        var loc = s.Location.Trim();
        var host = loc.Equals("global", StringComparison.OrdinalIgnoreCase) ? "aiplatform.googleapis.com" : $"{loc}-aiplatform.googleapis.com";
        return $"https://{host}/v1/projects/{project}/locations/{loc}/publishers/google/models/{model}";
    }

    // ---------- polling ----------

    private async Task<JsonNode> PollAsync(AppSettings s, string operationName, IProgress<GenerationProgress>? progress, Stopwatch clock, CancellationToken ct)
    {
        var interval = TimeSpan.FromSeconds(Math.Clamp(s.PollIntervalSeconds, 2, 60));
        var polls = 0;
        var failures = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new($"Generating… (check #{polls + 1})", clock.Elapsed, GenerationPhase.Polling));
            await Task.Delay(interval, ct);
            polls++;

            JsonNode op;
            try
            {
                op = s.Backend == ApiBackend.GeminiApi
                    ? await SendJsonAsync(HttpMethod.Get, $"{GeminiBase}/{operationName}", null, ct)
                    : await SendJsonAsync(HttpMethod.Post, $"{ModelUrl(s)}:fetchPredictOperation",
                        new JsonObject { ["operationName"] = operationName }, ct);
                failures = 0;
            }
            catch (VeoApiException ex) when (ex.IsTransient && ++failures < MaxConsecutivePollFailures)
            {
                // Rate limit / 5xx / network blip while polling: the job is still running server-side, so just retry.
                progress?.Report(new($"Temporary problem, retrying… ({ex.Message})", clock.Elapsed, GenerationPhase.Polling));
                continue;
            }

            if ((bool?)op["done"] == true) return op;
        }
    }

    // ---------- result handling ----------

    private async Task SaveVideoAsync(JsonNode op, AppSettings s, string destination, CancellationToken ct)
    {
        var response = op["response"];

        if (s.Backend == ApiBackend.GeminiApi)
        {
            var gen = response?["generateVideoResponse"];
            var uri = (string?)gen?["generatedSamples"]?[0]?["video"]?["uri"];
            if (uri == null) throw new VeoApiException(FilterMessage(gen?["raiMediaFilteredReasons"]));
            if (!uri.Contains("alt=media", StringComparison.OrdinalIgnoreCase))
                uri += (uri.Contains('?') ? "&" : "?") + "alt=media";
            await DownloadAsync(uri, destination, ct);
            return;
        }

        var video = response?["videos"]?[0];
        if (video == null) throw new VeoApiException(FilterMessage(response?["raiMediaFilteredReasons"]));

        if ((string?)video["bytesBase64Encoded"] is { Length: > 0 } b64)
        {
            await WriteAtomicAsync(destination, await Task.Run(() => Convert.FromBase64String(b64), ct), ct);
        }
        else if ((string?)video["gcsUri"] is { } gcs && gcs.StartsWith("gs://", StringComparison.Ordinal))
        {
            await DownloadAsync("https://storage.googleapis.com/" + gcs[5..], destination, ct);
        }
        else throw new VeoApiException("The response contained no video data.");
    }

    private static string FilterMessage(JsonNode? reasons)
    {
        var text = reasons is JsonArray arr
            ? string.Join(" ", arr.Select(x => x?.ToString()).Where(x => !string.IsNullOrWhiteSpace(x)))
            : "";
        return text.Length > 0
            ? $"The video was blocked by Google's safety filters: {text}"
            : "Google returned no video (it may have been blocked by safety filters). Try changing the prompt or image.";
    }

    private string NewCachePath() =>
        Path.Combine(_paths.CacheDirectory, $"{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..8]}.mp4");

    private static async Task WriteAtomicAsync(string path, byte[] data, CancellationToken ct)
    {
        var tmp = path + ".part";
        try
        {
            await File.WriteAllBytesAsync(tmp, data, ct);
            File.Move(tmp, path, overwrite: true);
        }
        catch { TryDelete(tmp); throw; }
    }

    private async Task DownloadAsync(string url, string destination, CancellationToken ct)
    {
        var tmp = destination + ".part";
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            await _auth.ApplyAsync(req, ct);
            using var resp = await SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
                throw ToException(resp.StatusCode, await resp.Content.ReadAsStringAsync(ct), resp.Headers.RetryAfter?.Delta);

            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                await src.CopyToAsync(dst, ct);
            File.Move(tmp, destination, overwrite: true);
        }
        catch { TryDelete(tmp); throw; }
    }

    // ---------- HTTP plumbing ----------

    /// <summary>
    /// Submits a new job, retrying transient failures (429 / 5xx / network) with exponential backoff + jitter.
    /// Only the submit is retried: a failed submit created no job, whereas re-running a whole generation could duplicate one.
    /// </summary>
    private async Task<JsonNode> SubmitWithBackoffAsync(string url, JsonNode body, IProgress<GenerationProgress>? progress, Stopwatch clock, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await SendJsonAsync(HttpMethod.Post, url, body, ct);
            }
            catch (VeoApiException ex) when (ex.IsTransient && attempt < MaxSubmitAttempts)
            {
                var delay = TimeSpan.FromSeconds(Math.Pow(2, attempt)) + TimeSpan.FromMilliseconds(Random.Shared.Next(0, 1000));
                progress?.Report(new($"Busy (attempt {attempt}/{MaxSubmitAttempts}), retrying in {delay.TotalSeconds:0}s…", clock.Elapsed));
                await Task.Delay(delay, ct);
            }
        }
    }

    private async Task<JsonNode> SendJsonAsync(HttpMethod method, string url, JsonNode? body, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, url);
        if (body != null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        await _auth.ApplyAsync(req, ct);

        using var resp = await SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw ToException(resp.StatusCode, text, resp.Headers.RetryAfter?.Delta);

        try { return JsonNode.Parse(text) ?? throw new VeoApiException("Google returned an empty response."); }
        catch (System.Text.Json.JsonException ex) { throw new VeoApiException("Google returned an unreadable response.", inner: ex); }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, HttpCompletionOption option, CancellationToken ct)
    {
        try { return await _http.SendAsync(req, option, ct); }
        catch (HttpRequestException ex)
        {
            throw new VeoApiException($"Network error: {ex.Message}. Check your internet connection.", isTransient: true, inner: ex);
        }
        catch (IOException ex)
        {
            throw new VeoApiException($"Network error: {ex.Message}", isTransient: true, inner: ex);
        }
    }

    private static VeoApiException ToException(HttpStatusCode status, string body, TimeSpan? retryAfter)
    {
        string? serverMessage = null;
        try { serverMessage = (string?)JsonNode.Parse(body)?["error"]?["message"]; } catch { /* body wasn't JSON */ }
        var detail = string.IsNullOrWhiteSpace(serverMessage) ? "" : $"\n\nGoogle says: {serverMessage}";

        return status switch
        {
            HttpStatusCode.BadRequest => new($"Google rejected the request (400). Check the prompt, image and parameters.{detail}"),
            HttpStatusCode.Unauthorized => new($"Authentication failed (401). Check your API key or sign in again in Settings.{detail}"),
            HttpStatusCode.Forbidden => new($"Permission denied (403). Make sure the API is enabled, billing is active and your account has access to this model/project.{detail}"),
            HttpStatusCode.NotFound => new($"Model, project or location not found (404). Check the Model ID, project and location in Settings.{detail}"),
            HttpStatusCode.TooManyRequests => new(
                $"Rate limit or quota exceeded (429).{(retryAfter is { } t ? $" Retry in about {Math.Ceiling(t.TotalSeconds)} s." : " Wait a minute and try again.")}{detail}",
                isTransient: true),
            >= HttpStatusCode.InternalServerError => new($"Google's service is temporarily unavailable ({(int)status}). Try again shortly.{detail}", isTransient: true),
            _ => new($"Unexpected response from Google ({(int)status} {status}).{detail}"),
        };
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* best effort */ }
    }
}
