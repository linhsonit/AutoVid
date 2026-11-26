using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Web.WebView2.Core;

namespace AutoVeo.Services;

/// <summary>
/// Watches the Flow page's own network traffic and console. Flow's web app polls Google's backend for the state of each
/// generation (statuses such as MEDIA_GENERATION_STATUS_ACTIVE / _SUCCESSFUL / _FAILED with the video URL), which is a
/// far more reliable completion signal than Flow's DOM. Only host + path are recorded, never query strings or bodies.
/// </summary>
internal sealed partial class FlowNetworkMonitor : IDisposable
{
    private const int MaxEntries = 3000;
    private const int MaxBodyChars = 4 * 1024 * 1024;

    private static readonly string[] UrlKeys = { "fifeUrl", "videoUri", "videoUrl", "downloadUrl", "servingBaseUri", "uri", "url" };
    private static readonly string[] ErrorKeys = { "message", "errorMessage", "failureReason", "reason", "detail", "error" };

    private readonly CoreWebView2 _core;
    private readonly Action<string> _log;
    private readonly List<string> _network = new(), _console = new();
    private readonly List<(CoreWebView2DevToolsProtocolEventReceiver Receiver, EventHandler<CoreWebView2DevToolsProtocolEventReceivedEventArgs> Handler)> _cdp = new();

    public FlowNetworkMonitor(CoreWebView2 core, Action<string> log)
    {
        _core = core;
        _log = log;
        _core.WebResourceResponseReceived += OnResponse;
        Subscribe("Runtime.consoleAPICalled", OnConsole);
        Subscribe("Runtime.exceptionThrown", json => AddConsole("exception", (string?)JsonNode.Parse(json)?["exceptionDetails"]?["exception"]?["description"] ?? json));
        Subscribe("Log.entryAdded", json =>
        {
            var entry = JsonNode.Parse(json)?["entry"];
            AddConsole((string?)entry?["level"] ?? "log", $"{(string?)entry?["text"]} {(string?)entry?["url"]}".Trim());
        });
    }

    /// <summary>Generation state seen since the last <see cref="Reset"/>.</summary>
    public string? VideoUrl { get; private set; }
    public string? Failure { get; private set; }
    public string? LastStatus { get; private set; }
    public bool GenerationRequested { get; private set; }

    /// <summary>URL of a video the page streamed since the last <see cref="Reset"/>; a fallback when the DOM exposes none.</summary>
    public string? MediaUrl { get; private set; }

    public async Task EnableAsync()
    {
        foreach (var method in new[] { "Runtime.enable", "Log.enable" })
            try { await _core.CallDevToolsProtocolMethodAsync(method, "{}").WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (Exception ex) { _log($"Could not enable {method}: {ex.Message}"); }
    }

    /// <summary>Forgets earlier generation state, so only responses for the job about to be submitted count.</summary>
    public void Reset()
    {
        VideoUrl = Failure = LastStatus = MediaUrl = null;
        GenerationRequested = false;
    }

    public string NetworkLog() { lock (_network) return string.Join(Environment.NewLine, _network); }
    public string ConsoleLog() { lock (_console) return string.Join(Environment.NewLine, _console); }

    public void Dispose()
    {
        _core.WebResourceResponseReceived -= OnResponse;
        foreach (var (receiver, handler) in _cdp) receiver.DevToolsProtocolEventReceived -= handler;
        _cdp.Clear();
    }

    private void Subscribe(string eventName, Action<string> onEvent)
    {
        EventHandler<CoreWebView2DevToolsProtocolEventReceivedEventArgs> handler = (_, e) =>
        {
            try { onEvent(e.ParameterObjectAsJson); }
            catch (Exception ex) { AddConsole("monitor", $"Could not read {eventName}: {ex.Message}"); }
        };
        var receiver = _core.GetDevToolsProtocolEventReceiver(eventName);
        receiver.DevToolsProtocolEventReceived += handler;
        _cdp.Add((receiver, handler));
    }

    private void OnConsole(string json)
    {
        var p = JsonNode.Parse(json);
        var args = p?["args"]?.AsArray().Select(a => (string?)a?["value"]?.ToString() ?? (string?)a?["description"] ?? "") ?? Enumerable.Empty<string>();
        AddConsole((string?)p?["type"] ?? "log", string.Join(" ", args));
    }

    private void AddConsole(string level, string text)
    {
        lock (_console)
        {
            _console.Add($"{DateTime.Now:HH:mm:ss.fff} [{level}] {Truncate(text, 2000)}");
            if (_console.Count > MaxEntries) _console.RemoveAt(0);
        }
    }

    private void AddNetwork(string line)
    {
        lock (_network)
        {
            _network.Add($"{DateTime.Now:HH:mm:ss.fff} {line}");
            if (_network.Count > MaxEntries) _network.RemoveAt(0);
        }
    }

    private async void OnResponse(object? sender, CoreWebView2WebResourceResponseReceivedEventArgs e)
    {
        string where = "";
        try
        {
            if (!Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var uri) || !uri.Scheme.StartsWith("http")) return;
            var type = e.Response.Headers.Contains("content-type") ? e.Response.Headers.GetHeader("content-type") : "";
            if (IsStaticAsset(uri, type)) return;

            var status = e.Response.StatusCode;
            where = uri.Host + uri.AbsolutePath;
            AddNetwork($"{e.Request.Method} {status} {where} [{type}]");

            // Flow's own player streaming a video (the promo banner on gstatic.com is not ours).
            if (type.StartsWith("video/", StringComparison.OrdinalIgnoreCase) && !uri.Host.EndsWith("gstatic.com"))
                MediaUrl ??= e.Request.Uri;

            var isGenerationCall = VideoCallRegex().IsMatch(uri.AbsolutePath);
            if (isGenerationCall && e.Request.Method == "POST" && GenerateCallRegex().IsMatch(uri.AbsolutePath))
            {
                GenerationRequested = true;
                _log($"Network: generation request sent ({e.Request.Method} {status} {where}).");
            }

            var isApi = (uri.Host.EndsWith("googleapis.com") || uri.Host.EndsWith("labs.google") || uri.Host.EndsWith("google.com"))
                && !uri.AbsolutePath.EndsWith("/channel") && !uri.Host.EndsWith("gstatic.com") && !uri.Host.StartsWith("play.");
            if (!isApi || !(type.Contains("json") || type.StartsWith("text/"))) return;

            using var stream = await e.Response.GetContentAsync();
            if (stream == null) return;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var buffer = new char[MaxBodyChars];
            var body = new string(buffer, 0, await reader.ReadBlockAsync(buffer, 0, buffer.Length));

            if (status >= 400 && isGenerationCall)
            {
                var detail = ErrorText(TryParse(body)) ?? Truncate(body, 300);
                _log($"Network: {where} returned HTTP {status}: {detail}");
                if (status < 500 && GenerateCallRegex().IsMatch(uri.AbsolutePath))
                    Failure ??= $"Flow's server rejected the generation (HTTP {status}): {detail}";
                return;
            }

            if (body.Contains("MEDIA_GENERATION_STATUS_", StringComparison.Ordinal) && TryParse(body) is { } json)
                Analyze(json, where);
        }
        catch (Exception ex)
        {
            AddNetwork($"(could not inspect {where}: {ex.Message})");
        }
    }

    private void Analyze(JsonNode node, string where)
    {
        switch (node)
        {
            case JsonArray arr:
                foreach (var item in arr) if (item != null) Analyze(item, where);
                break;
            case JsonObject obj:
                if (obj["status"] is JsonValue v && v.TryGetValue<string>(out var status) && status.StartsWith("MEDIA_GENERATION_STATUS_"))
                    OnGenerationStatus(obj, status, where);
                foreach (var (_, child) in obj) if (child != null) Analyze(child, where);
                break;
            // batchexecute wraps each RPC result as a JSON document inside a string.
            case JsonValue text when text.TryGetValue<string>(out var embedded)
                && embedded.Contains("MEDIA_GENERATION_STATUS_", StringComparison.Ordinal) && TryParse(embedded) is { } inner:
                Analyze(inner, where);
                break;
        }
    }

    private void OnGenerationStatus(JsonObject obj, string status, string where)
    {
        var shortStatus = status["MEDIA_GENERATION_STATUS_".Length..];
        if (shortStatus != LastStatus) _log($"Network: Flow generation status {shortStatus} (from {where}).");
        LastStatus = shortStatus;

        if (shortStatus.Contains("SUCCESS"))
        {
            if (FindVideoUrl(obj, null) is { } url)
            {
                if (VideoUrl == null) _log($"Network: video URL received ({Truncate(url.Split('?')[0], 120)}).");
                VideoUrl ??= url;
            }
            else _log("Network: generation reported successful, but no video URL was found in the response.");
        }
        else if (shortStatus.Contains("FAIL"))
        {
            Failure ??= "Flow reported that the generation failed" + (ErrorText(obj) is { } why ? $": {why}" : ".");
            _log($"Network: {Failure}");
        }
    }

    private static string? FindVideoUrl(JsonNode? node, string? key)
    {
        switch (node)
        {
            case JsonValue v when key != null && v.TryGetValue<string>(out var s) && s.StartsWith("http"):
                var preferred = UrlKeys.Take(4).Contains(key);
                var looksLikeVideo = s.Contains("video", StringComparison.OrdinalIgnoreCase) || s.Contains(".mp4", StringComparison.OrdinalIgnoreCase);
                return UrlKeys.Contains(key) && (preferred || looksLikeVideo) ? s : null;
            case JsonObject obj:
                // Prefer a URL under a "video" object over thumbnails or images elsewhere in the payload.
                foreach (var (k, child) in obj.OrderByDescending(p => p.Key.Contains("video", StringComparison.OrdinalIgnoreCase)))
                    if (!k.Contains("thumbnail", StringComparison.OrdinalIgnoreCase) && FindVideoUrl(child, k) is { } found) return found;
                return null;
            case JsonArray arr:
                foreach (var item in arr) if (FindVideoUrl(item, key) is { } found) return found;
                return null;
            default:
                return null;
        }
    }

    private static string? ErrorText(JsonNode? node)
    {
        var parts = new List<string>();
        void Walk(JsonNode? n, string? key)
        {
            if (parts.Count >= 4) return;
            switch (n)
            {
                case JsonValue v when key != null && ErrorKeys.Contains(key) && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s):
                    if (!parts.Contains(s)) parts.Add(s);
                    break;
                case JsonObject o: foreach (var (k, c) in o) Walk(c, k); break;
                case JsonArray a: foreach (var c in a) Walk(c, key); break;
            }
        }
        Walk(node, null);
        return parts.Count == 0 ? null : Truncate(string.Join(" – ", parts), 400);
    }

    private static JsonNode? TryParse(string body)
    {
        // Some Google endpoints prefix JSON with an anti-XSSI guard such as )]}'
        var start = body.IndexOfAny(new[] { '{', '[' });
        if (start < 0) return null;
        try { return JsonNode.Parse(body[start..]); }
        catch (System.Text.Json.JsonException) { /* maybe several chunks, see below */ }

        // batchexecute answers with length-prefixed chunks: a number line followed by one JSON array per line.
        var chunks = new JsonArray();
        foreach (var line in body.Split('\n'))
        {
            var text = line.Trim();
            if (text.Length == 0 || (text[0] != '[' && text[0] != '{')) continue;
            try { if (JsonNode.Parse(text) is { } chunk) chunks.Add(chunk); }
            catch (System.Text.Json.JsonException) { /* skip a damaged chunk */ }
        }
        return chunks.Count == 0 ? null : chunks;
    }

    private static bool IsStaticAsset(Uri uri, string type) =>
        type.StartsWith("image/") || type.StartsWith("font/") || type.Contains("css") || type.Contains("javascript") ||
        StaticExtensionRegex().IsMatch(uri.AbsolutePath);

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    [GeneratedRegex(@"video", RegexOptions.IgnoreCase)]
    private static partial Regex VideoCallRegex();

    [GeneratedRegex(@"generate", RegexOptions.IgnoreCase)]
    private static partial Regex GenerateCallRegex();

    [GeneratedRegex(@"\.(js|mjs|css|png|jpe?g|gif|svg|webp|ico|woff2?|ttf|map)$", RegexOptions.IgnoreCase)]
    private static partial Regex StaticExtensionRegex();
}
