using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using AutoVeo.Models;
using AutoVeo.Services.Auth;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace AutoVeo.Services;

public interface IFlowGenerationClient
{
    /// <summary>Drives Google Flow in an off-screen browser signed in with the saved session and returns the downloaded MP4.</summary>
    Task<GenerationResult> GenerateAsync(GenerationRequest request, IProgress<GenerationProgress>? progress, CancellationToken ct);
}

/// <summary>
/// Google Flow has no public API, so this client automates the real Flow web UI in a hidden WebView2 that shares the
/// profile (cookies) created by the Flow sign-in window. Flow's markup is not a stable contract: every UI lookup is
/// text/ARIA based and lives in <see cref="Helpers"/>. When Flow changes, a screenshot and page text are written to
/// %LocalAppData%\AutoVeo\flow-debug so the lookups can be adjusted. Set AUTOVEO_FLOW_VISIBLE=1 to watch it run.
/// </summary>
public sealed class FlowGenerationClient : IFlowGenerationClient
{
    private const string FlowUrl = "https://labs.google/fx/tools/flow";
    private static readonly string[] CookieOrigins = { "https://accounts.google.com", "https://www.google.com", "https://labs.google" };

    private const string FailurePattern = @"/failed|something went wrong|couldn.t generate|could not generate|violat|not allowed|policy|quota|limit|unable to|try again|no credits|insufficient|requires \d[\d,]* credits|credits remaining|not enough credits|out of credits|cancell?ed|timed out/i";

    /// <summary>Upper bound for a single in-page script call, so a frozen or crashed page can never hang a job.</summary>
    private static readonly TimeSpan EvalTimeout = TimeSpan.FromSeconds(30);

    /// <summary>How long Flow has to show any sign that it accepted the prompt after the generate button is clicked.</summary>
    private static readonly TimeSpan SubmitConfirmTimeout = TimeSpan.FromSeconds(60);

    /// <summary>If no video has appeared after this long, a diagnostic snapshot is saved (once) while polling continues.</summary>
    private static readonly TimeSpan StallSnapshotAfter = TimeSpan.FromMinutes(5);

    /// <summary>How often the polling loop logs the page state it is checking, even if nothing changed.</summary>
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(30);

    // The automation window sits off-screen; without these flags Chromium treats it as occluded and throttles or pauses the
    // page (timers, rendering, Flow's own status polling), so a finished video may never show up.
    private const string BrowserArguments =
        "--disable-features=CalculateNativeWinOcclusion --disable-background-timer-throttling --disable-renderer-backgrounding --disable-backgrounding-occluded-windows";

    // Belt and braces for the same problem: make the page believe it is visible and focused.
    private const string VisibilityShim = """
    (() => { try {
      Object.defineProperty(Document.prototype, 'visibilityState', { get() { return 'visible'; }, configurable: true });
      Object.defineProperty(Document.prototype, 'hidden', { get() { return false; }, configurable: true });
      Document.prototype.hasFocus = function () { return true; };
      for (const t of [window, document]) t.addEventListener('visibilitychange', e => e.stopImmediatePropagation(), true);
    } catch (e) { } })();
    """;

    /// <summary>
    /// Every WebView2 using the shared profile folder must be created with the same options, otherwise opening a second one
    /// while the first is alive fails. Both the sign-in window and the automation use this.
    /// </summary>
    public static Task<CoreWebView2Environment> CreateEnvironmentAsync(string userDataFolder) =>
        CoreWebView2Environment.CreateAsync(null, userDataFolder, new CoreWebView2EnvironmentOptions(BrowserArguments));

    private static readonly AsyncLocal<string?> CurrentJobId = new();
    private static readonly object LogLock = new();

    private readonly AppPaths _paths;
    private readonly ISettingsService _settings;
    private readonly IFlowSessionStore _session;
    private readonly HttpClient _http;
    private Task<CoreWebView2Environment>? _env;

    public FlowGenerationClient(AppPaths paths, ISettingsService settings, IFlowSessionStore session, HttpClient http)
    {
        _paths = paths;
        _settings = settings;
        _session = session;
        _http = http;
    }

    public Task<GenerationResult> GenerateAsync(GenerationRequest request, IProgress<GenerationProgress>? progress, CancellationToken ct)
    {
        var dispatcher = Application.Current?.Dispatcher ?? throw new VeoApiException("The application window is not available.");
        // WebView2 is single-threaded (UI thread); everything inside RunAsync resumes on it.
        return dispatcher.InvokeAsync(() => RunAsync(request, progress, ct)).Task.Unwrap();
    }

    private async Task<GenerationResult> RunAsync(GenerationRequest request, IProgress<GenerationProgress>? progress, CancellationToken outerCt)
    {
        CurrentJobId.Value = Guid.NewGuid().ToString("N")[..6];
        var clock = Stopwatch.StartNew();
        void Report(string status, GenerationPhase phase = GenerationPhase.Submitting, int? percent = null)
        {
            Log($"{phase}: {status}");
            progress?.Report(new(status, clock.Elapsed, phase, percent));
        }

        // Cancelled by the caller (user/timeout) or when the browser process dies, so no await can outlive a dead page.
        using var fatalCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        var ct = fatalCts.Token;
        string? fatal = null;

        Log($"Starting Flow generation (model={request.ModelId}, ratio={request.AspectRatio}, image={request.ImagePath != null}).");

        Report("Opening Google Flow…");
        var visible = Environment.GetEnvironmentVariable("AUTOVEO_FLOW_VISIBLE") == "1";
        var window = new Window
        {
            Title = "Auto Veo – Flow automation",
            Width = 1440,
            Height = 900,
            WindowStyle = visible ? WindowStyle.SingleBorderWindow : WindowStyle.None,
            ShowInTaskbar = visible,
            ShowActivated = visible,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = visible ? 40 : -32000,
            Top = visible ? 40 : -32000,
        };
        var browser = new WebView2();
        window.Content = browser;
        window.Show();

        CoreWebView2? core = null;
        FlowNetworkMonitor? monitor = null;
        try
        {
            try
            {
                _env ??= CreateEnvironmentAsync(Path.Combine(_paths.Root, "webview"));
                await browser.EnsureCoreWebView2Async(await _env);
            }
            catch (Exception ex) when (ex is WebView2RuntimeNotFoundException or InvalidOperationException or COMException)
            {
                _env = null;
                throw new VeoApiException("The Microsoft Edge WebView2 Runtime is required for Google Flow generation: " + ex.Message, inner: ex);
            }
            core = browser.CoreWebView2;
            core.IsMuted = true;
            core.ProcessFailed += (_, e) =>
            {
                fatal = $"The Flow browser process stopped unexpectedly ({e.ProcessFailedKind}). Please try again.";
                Log(fatal);
                try { fatalCts.Cancel(); } catch (ObjectDisposedException) { /* run already ended */ }
            };
            // An unhandled alert/confirm/beforeunload blocks the page's script thread in this hidden window forever.
            core.ScriptDialogOpening += (_, e) =>
            {
                Log($"Flow opened a {e.Kind} dialog: \"{e.Message}\" ({(e.Kind == CoreWebView2ScriptDialogKind.Beforeunload ? "accepted" : "dismissed")}).");
                if (e.Kind == CoreWebView2ScriptDialogKind.Beforeunload) e.Accept();
            };
            monitor = new FlowNetworkMonitor(core, Log);
            await monitor.EnableAsync();
            if (!visible) await core.AddScriptToExecuteOnDocumentCreatedAsync(VisibilityShim);
            ct.ThrowIfCancellationRequested();

            await RestoreSessionCookiesAsync(core);
            await NavigateAsync(core, FlowUrl, ct);
            Log($"Loaded {core.Source} (page visibility: {await TryEvalAsync(core, "return document.webkitVisibilityState;") ?? "unknown"}).");

            Report("Opening a new Flow project…");
            await OpenProjectAsync(core, ct);

            await ApplyOptionsAsync(core, request, ct);
            if (request.ImagePath != null)
            {
                Report("Uploading the image…");
                await UploadImageAsync(core, request.ImagePath, ct);
            }

            var baseline = await SnapshotAsync(core);

            Report("Submitting the prompt to Flow…");
            monitor.Reset();
            await SubmitPromptAsync(core, monitor, request.Prompt, baseline, Report, ct);

            var interval = TimeSpan.FromSeconds(Math.Clamp(_settings.Current.PollIntervalSeconds, 2, 10));
            var videoUrl = await WaitForVideoAsync(core, monitor, baseline, request.Prompt, interval, Report, ct);

            Report("Downloading video…", GenerationPhase.Polling);
            var path = Path.Combine(_paths.CacheDirectory, $"{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..8]}.mp4");
            await DownloadAsync(core, videoUrl, path, ct);
            Log($"Completed in {clock.Elapsed:mm\\:ss}: {path} ({new FileInfo(path).Length / 1024} KB)");
            return new GenerationResult(path, core.Source, clock.Elapsed);
        }
        catch (OperationCanceledException) when (fatal != null && !outerCt.IsCancellationRequested)
        {
            throw new VeoApiException(fatal, isTransient: true);
        }
        catch (OperationCanceledException)
        {
            Log($"Cancelled or timed out after {clock.Elapsed:mm\\:ss}.");
            if (core != null && await SaveDebugSnapshotAsync(core, monitor, "timeout") is { } debug) Log($"Diagnostics saved to {debug}");
            throw;
        }
        catch (VeoApiException ex) when (core != null && fatal == null && !ex.Message.Contains("flow-debug"))
        {
            Log($"Failed after {clock.Elapsed:mm\\:ss}: {ex.Message}");
            var debug = await SaveDebugSnapshotAsync(core, monitor, "error");
            if (debug != null) Log($"Diagnostics saved to {debug}");
            throw debug == null ? ex : new VeoApiException($"{ex.Message}\n(Diagnostics saved to {debug})", ex.IsTransient, ex);
        }
        catch (Exception ex)
        {
            Log($"Failed after {clock.Elapsed:mm\\:ss}: {ex}");
            throw;
        }
        finally
        {
            monitor?.Dispose();
            browser.Dispose();
            window.Close();
        }
    }

    // ---------- logging ----------

    /// <summary>Writes to the debugger/trace output and to %LocalAppData%\AutoVeo\flow-debug\flow.log.</summary>
    private void Log(string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [Flow {CurrentJobId.Value ?? "------"}] {message}";
        Trace.WriteLine(line);
        try
        {
            var dir = Path.Combine(_paths.Root, "flow-debug");
            lock (LogLock)
            {
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "flow.log"), line + Environment.NewLine);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* logging is best effort */ }
    }

    // ---------- session ----------

    /// <summary>The WebView2 profile already holds the sign-in; if it lost its Google cookies, re-inject the ones saved in the app.</summary>
    private async Task RestoreSessionCookiesAsync(CoreWebView2 core)
    {
        if (!_session.HasSession) throw new VeoApiException("Not signed in to Google Flow. Open Settings and click \"Sign in to Google Flow\".");

        foreach (var origin in CookieOrigins)
            if ((await core.CookieManager.GetCookiesAsync(origin)).Any(c => c.Name is "SID" or "__Secure-1PSID" or "__Secure-3PSID"))
                return;

        foreach (var c in _session.GetCookies())
        {
            if (c.Expires is { } e && e <= DateTimeOffset.UtcNow) continue;
            var cookie = core.CookieManager.CreateCookie(c.Name, c.Value, c.Domain, c.Path);
            cookie.IsSecure = c.Secure;
            if (c.Expires is { } exp) cookie.Expires = exp.UtcDateTime;
            core.CookieManager.AddOrUpdateCookie(cookie);
        }
    }

    private static VeoApiException SessionExpired() =>
        new("Your Google Flow session has expired. Open Settings and click \"Sign in to Google Flow\" again.");

    // ---------- Flow UI steps ----------

    private async Task OpenProjectAsync(CoreWebView2 core, CancellationToken ct)
    {
        if (!await WaitAsync(core, async () =>
        {
            if (await IsSignedOutAsync(core)) throw SessionExpired();
            return core.Source.Contains("/project/") || await Eval<bool>(core, "return !!av.findButton(/new project/);");
        }, TimeSpan.FromSeconds(60), ct))
            throw new VeoApiException("Google Flow did not load a project list or \"New project\" button. The page layout may have changed or your session may be invalid.");

        if (!core.Source.Contains("/project/"))
        {
            await Eval<bool>(core, "return av.click(av.findButton(/new project/));");
            if (!await WaitAsync(core, () => Task.FromResult(core.Source.Contains("/project/")), TimeSpan.FromSeconds(30), ct))
                throw new VeoApiException("Flow did not create a new project after clicking \"New project\".");
        }

        if (!await WaitAsync(core, async () =>
        {
            if (await IsSignedOutAsync(core)) throw SessionExpired();
            return await Eval<bool>(core, "return !!av.promptBox();");
        }, TimeSpan.FromSeconds(45), ct))
            throw new VeoApiException("Flow's prompt box did not appear in the new project.");
    }

    /// <summary>Best effort: failing to change a Flow option must not fail the job, Flow's defaults are still valid.</summary>
    private static async Task ApplyOptionsAsync(CoreWebView2 core, GenerationRequest r, CancellationToken ct)
    {
        if (r.ImagePath != null)
            await TryEvalAsync(core, "return await av.choose(/text to video|ingredients|frames|mode/, /frames to video|image to video/);");

        var ratio = r.AspectRatio.Replace(":", @"\s*:\s*");
        await TryEvalAsync(core, $"return await av.choose(/aspect|\\d+\\s*:\\s*\\d+|landscape|portrait/, /{ratio}/);");

        if (r.ModelId.Contains("fast", StringComparison.OrdinalIgnoreCase))
            await TryEvalAsync(core, "return await av.choose(/veo|model/, /veo 3\\.1.*fast|fast/);");
        ct.ThrowIfCancellationRequested();
    }

    private async Task UploadImageAsync(CoreWebView2 core, string imagePath, CancellationToken ct)
    {
        if (!await HasFileInputAsync(core))
        {
            await TryEvalAsync(core, "return av.click(av.findButton(/add media|add image|upload|^add$|add_2|^\\+$|start/));");
            await Task.Delay(800, ct);
            await TryEvalAsync(core, "return av.click(av.findButton(/upload/));");
        }
        if (!await WaitAsync(core, () => HasFileInputAsync(core), TimeSpan.FromSeconds(10), ct))
            throw new VeoApiException("Could not find Flow's image upload control. Flow's layout may have changed.");

        var found = JsonNode.Parse(await core.CallDevToolsProtocolMethodAsync("Runtime.evaluate",
            Json(new { expression = "[...document.querySelectorAll('input[type=file]')].pop()", returnByValue = false })));
        var objectId = (string?)found?["result"]?["objectId"] ?? throw new VeoApiException("Could not find Flow's image upload control.");
        var node = JsonNode.Parse(await core.CallDevToolsProtocolMethodAsync("DOM.describeNode", Json(new { objectId })));
        var backendId = (int?)node?["node"]?["backendNodeId"] ?? throw new VeoApiException("Could not attach the image to Flow's upload control.");
        await core.CallDevToolsProtocolMethodAsync("DOM.setFileInputFiles", Json(new { files = new[] { imagePath }, backendNodeId = backendId }));

        // Flow shows a crop/confirm dialog after an upload; confirm it if it appears.
        await Task.Delay(2500, ct);
        if (await TryEvalAsync(core, "return av.click(av.findButton(/crop and save|^crop|^save|^done|^confirm|^continue/, true));") is true)
            await Task.Delay(1500, ct);

        var failed = await TryEvalAsync(core, "return av.newLines([], /upload.*(fail|error)|couldn't upload|unsupported|too large/i);");
        if (failed is string msg && msg.Length > 0) throw new VeoApiException($"Flow rejected the image: {msg}");
    }

    private sealed record SubmitTarget(double X, double Y, string Label, bool Covered);

    /// <summary>
    /// Enters the prompt, clicks Flow's generate button with a real (trusted) mouse click and then waits until Flow shows
    /// that it accepted the prompt. Without that confirmation a click Flow ignored would leave the job waiting forever.
    /// </summary>
    private async Task SubmitPromptAsync(CoreWebView2 core, FlowNetworkMonitor monitor, string prompt, Baseline baseline,
        Action<string, GenerationPhase, int?> report, CancellationToken ct)
    {
        Log($"Entering the prompt ({prompt.Length} chars).");
        if (!await Eval<bool>(core, $"return av.setPrompt({JsonSerializer.Serialize(prompt)});"))
            throw new VeoApiException("Could not enter the prompt into Flow's prompt box.");
        await Task.Delay(600, ct);

        SubmitTarget? target = null;
        if (!await WaitAsync(core, async () => (target = await Eval<SubmitTarget?>(core, "return av.submitTarget();")) != null, TimeSpan.FromSeconds(15), ct))
            throw new VeoApiException("Flow's generate button was not found or stayed disabled. Check that you have Flow credits and that the image/prompt is valid.");

        Log($"Clicking Flow's generate button \"{target!.Label}\" at ({target.X:0},{target.Y:0}){(target.Covered ? " – covered by another element, using a DOM click" : "")}.");
        if (target.Covered || !await TryTrustedClickAsync(core, target.X, target.Y))
            await Eval<bool>(core, "return av.click(av.submitButton());");

        report("Waiting for Flow to accept the prompt…", GenerationPhase.Submitting, null);
        var linesJson = JsonSerializer.Serialize(baseline.Lines);
        var promptJson = JsonSerializer.Serialize(prompt);
        string? started = null, lastFailure = null;
        var confirmed = await WaitAsync(core, async () =>
        {
            if (monitor.Failure is { } rejected) throw new VeoApiException(rejected);
            if (monitor.LastStatus is { } apiStatus) { started = $"generation status {apiStatus}"; return true; }
            if (monitor.GenerationRequested) { started = "generation request sent"; return true; }
            if (await IsSignedOutAsync(core)) throw SessionExpired();

            var videos = await Eval<string[]>(core, "return av.videos();") ?? Array.Empty<string>();
            if (videos.Any(v => !baseline.Videos.Contains(v))) { started = "a new video appeared"; return true; }

            var failure = await Eval<string?>(core, $"return av.newLines({linesJson}, {FailurePattern}, {promptJson});");
            if (!string.IsNullOrWhiteSpace(failure))
            {
                Log($"Flow shows a possible error: \"{failure}\"");
                if (failure == lastFailure) throw new VeoApiException($"Flow rejected the prompt: {failure.Trim()}");
            }
            lastFailure = failure;

            started = await Eval<string?>(core, $"return av.started({linesJson}, {promptJson});");
            return started != null;
        }, SubmitConfirmTimeout, ct);

        if (!confirmed)
            throw new VeoApiException(
                $"Flow did not start generating within {SubmitConfirmTimeout.TotalSeconds:0} seconds of submitting the prompt " +
                "(no progress, status or new video appeared). Flow's layout may have changed, or the request was silently rejected.");
        Log($"Flow accepted the prompt ({started}).");
    }

    /// <summary>Clicks through DevTools input events, which Flow treats like a real user click (unlike a script-dispatched one).</summary>
    private async Task<bool> TryTrustedClickAsync(CoreWebView2 core, double x, double y)
    {
        try
        {
            foreach (var type in new[] { "mouseMoved", "mousePressed", "mouseReleased" })
                await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                    Json(new { type, x, y, button = type == "mouseMoved" ? "none" : "left", clickCount = type == "mouseMoved" ? 0 : 1 }))
                    .WaitAsync(EvalTimeout);
            return true;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException or TimeoutException)
        {
            Log($"Trusted click failed ({ex.Message}); falling back to a DOM click.");
            return false;
        }
    }

    private sealed record Baseline(HashSet<string> Videos, string[] Lines, string[] Thumbnails);

    private static async Task<Baseline> SnapshotAsync(CoreWebView2 core)
    {
        var videos = await Eval<string[]>(core, "return av.videos();") ?? Array.Empty<string>();
        var lines = await Eval<string[]>(core, "return av.lines();") ?? Array.Empty<string>();
        var thumbnails = await Eval<string[]>(core, "return av.thumbnails();") ?? Array.Empty<string>();
        return new Baseline(new HashSet<string>(videos), lines, thumbnails);
    }

    /// <summary>
    /// Flow shows a finished video as a thumbnail tile and only mounts a &lt;video&gt; once the tile is hovered or opened.
    /// When a new thumbnail appears, hover it and then open it, and read the video from the player (or the network).
    /// </summary>
    private async Task<(bool Found, string? Url)> TryOpenNewTileAsync(CoreWebView2 core, FlowNetworkMonitor monitor, Baseline baseline, CancellationToken ct)
    {
        var tile = await Eval<SubmitTarget?>(core, $"return av.newTile({JsonSerializer.Serialize(baseline.Thumbnails)});");
        if (tile is null) return (false, null);

        Log($"Flow shows a finished video tile \"{tile.Label}\" at ({tile.X:0},{tile.Y:0}); looking for its video.");

        async Task<string?> FindAsync(TimeSpan timeout)
        {
            string? url = null;
            await WaitAsync(core, async () =>
            {
                var videos = await Eval<string[]>(core, "return av.videos();") ?? Array.Empty<string>();
                url = videos.FirstOrDefault(v => !baseline.Videos.Contains(v)) ?? monitor.MediaUrl;
                return url != null;
            }, timeout, ct);
            return url;
        }

        try
        {
            await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                Json(new { type = "mouseMoved", x = tile.X, y = tile.Y, button = "none", clickCount = 0 })).WaitAsync(EvalTimeout);
            if (await FindAsync(TimeSpan.FromSeconds(3)) is { } hovered) return (true, hovered);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException or TimeoutException)
        {
            Log($"Hovering the video tile failed: {ex.Message}");
        }

        if (!await TryTrustedClickAsync(core, tile.X, tile.Y))
            await Eval<bool>(core, $"return av.click(av.tileThumbnail({JsonSerializer.Serialize(baseline.Thumbnails)}));");
        return (true, await FindAsync(TimeSpan.FromSeconds(12)));
    }

    private async Task<string> WaitForVideoAsync(CoreWebView2 core, FlowNetworkMonitor monitor, Baseline baseline, string prompt,
        TimeSpan interval, Action<string, GenerationPhase, int?> report, CancellationToken ct)
    {
        const int maxConsecutiveErrors = 10;
        var linesJson = JsonSerializer.Serialize(baseline.Lines);
        var promptJson = JsonSerializer.Serialize(prompt);
        var baselineVideosJson = JsonSerializer.Serialize(baseline.Videos);
        string? lastStatus = null, lastFailure = null, lastApiStatus = null, lastDiag = null;
        var errors = 0;
        var clock = Stopwatch.StartNew();
        var lastHeartbeat = TimeSpan.Zero;
        var stallSnapshotSaved = false;
        var approvalClicks = 0;
        const int MaxApprovalClicks = 5;
        var tileAttempts = 0;
        var lastTileAttempt = TimeSpan.Zero;
        const int MaxTileAttempts = 3;

        // Move the UI to the polling phase right away; Flow does not always show a percentage.
        report("Generating in Flow…", GenerationPhase.Polling, null);

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(interval, ct);

            // 1) Flow's own backend responses: the most reliable signal, independent of the page layout.
            if (monitor.Failure is { } failed) throw new VeoApiException(failed);
            if (monitor.VideoUrl is { } apiUrl)
            {
                Log("Completion detected from Flow's network response.");
                return apiUrl;
            }
            if (monitor.LastStatus != lastApiStatus)
            {
                lastApiStatus = monitor.LastStatus;
                report($"Generating in Flow… ({lastApiStatus?.ToLowerInvariant().Replace('_', ' ')})", GenerationPhase.Polling, null);
            }

            // 2) The page itself.
            try
            {
                if (await IsSignedOutAsync(core)) throw SessionExpired();

                // Flow's agent waits for approval (and cancels after about 5 minutes without one), so approve it right away.
                if (approvalClicks < MaxApprovalClicks && await Eval<SubmitTarget?>(core, "return av.approveTarget();") is { } approve)
                {
                    approvalClicks++;
                    Log($"Flow is asking for approval; clicking \"{approve.Label}\" at ({approve.X:0},{approve.Y:0}) (attempt {approvalClicks}/{MaxApprovalClicks}).");
                    if (approve.Covered || !await TryTrustedClickAsync(core, approve.X, approve.Y))
                        await Eval<bool>(core, "return av.clickApprove();");
                    report("Approved the plan in Flow…", GenerationPhase.Polling, null);
                    continue;
                }

                var videos = await Eval<string[]>(core, "return av.videos();") ?? Array.Empty<string>();
                if (videos.FirstOrDefault(v => !baseline.Videos.Contains(v)) is { } url)
                {
                    Log($"Completion detected from the page: new video {(url.Length > 120 ? url[..120] + "…" : url)}");
                    return url;
                }

                if (tileAttempts < MaxTileAttempts && (tileAttempts == 0 || clock.Elapsed - lastTileAttempt >= TimeSpan.FromSeconds(20)))
                {
                    var (found, tileUrl) = await TryOpenNewTileAsync(core, monitor, baseline, ct);
                    if (found)
                    {
                        tileAttempts++;
                        lastTileAttempt = clock.Elapsed;
                        if (tileUrl != null)
                        {
                            Log($"Completion detected from the finished video tile: {(tileUrl.Length > 120 ? tileUrl[..120] + "…" : tileUrl)}");
                            return tileUrl;
                        }
                        Log($"The finished video tile exposed no video yet (attempt {tileAttempts}/{MaxTileAttempts}).");
                    }
                }
                // The same new error line must be seen on two consecutive polls, to ignore transient toasts/tooltips.
                var failure = await Eval<string?>(core, $"return av.newLines({linesJson}, {FailurePattern}, {promptJson});");
                if (!string.IsNullOrWhiteSpace(failure))
                {
                    Log($"Flow shows a possible error: \"{failure}\"");
                    if (failure == lastFailure) throw new VeoApiException($"Flow reported a problem: {failure.Trim()}");
                    lastFailure = failure;
                }
                else lastFailure = null;

                var status = await Eval<string?>(core, "return av.progressText();");
                if (status != lastStatus)
                {
                    lastStatus = status;
                    int? percent = int.TryParse(status?.Replace("%", "").Trim(), out var p) ? Math.Clamp(p, 0, 100) : null;
                    report(string.IsNullOrEmpty(status) ? "Generating in Flow…" : $"Generating in Flow… {status}", GenerationPhase.Polling, percent);
                }

                // What the loop is looking at: logged whenever it changes, and periodically as a heartbeat.
                var diag = await Eval<string?>(core, $"return av.diag({linesJson}, {promptJson}, {baselineVideosJson});");
                if (diag != lastDiag || clock.Elapsed - lastHeartbeat >= HeartbeatInterval)
                {
                    Log($"Poll {clock.Elapsed:mm\\:ss}: api={monitor.LastStatus ?? "none"} requested={monitor.GenerationRequested} {diag}");
                    lastDiag = diag;
                    lastHeartbeat = clock.Elapsed;
                }
                errors = 0;
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException)
            {
                // Usually the page is navigating; give up if the page never comes back.
                Log($"Poll failed ({++errors}/{maxConsecutiveErrors}): {ex.Message}");
                if (errors >= maxConsecutiveErrors)
                    throw new VeoApiException($"Lost contact with the Flow page while waiting for the video: {ex.Message}", isTransient: true, ex);
            }

            if (!stallSnapshotSaved && clock.Elapsed >= StallSnapshotAfter)
            {
                stallSnapshotSaved = true;
                Log($"No video after {StallSnapshotAfter.TotalMinutes:0} minutes; saving a diagnostic snapshot and continuing to wait.");
                if (await SaveDebugSnapshotAsync(core, monitor, "stall") is { } dir) Log($"Diagnostics saved to {dir}");
            }
        }
    }

    // ---------- download ----------

    private async Task DownloadAsync(CoreWebView2 core, string url, string destination, CancellationToken ct)
    {
        var tmp = destination + ".part";
        Log($"Downloading {(url.StartsWith("blob:") ? "blob URL" : url.Split('?')[0])}…");
        try
        {
            // Flow's video URLs (https://flow.google.com/asb/...) redirect to a signed CDN URL and only serve the video to the
            // signed-in browser session; without it they answer 200 with the Flow web app's HTML. Try the browser's own network
            // stack first, and accept a file only once it really is an MP4.
            var isHttp = url.StartsWith("http", StringComparison.OrdinalIgnoreCase);
            var strategies = new List<(string Name, Func<Task<bool>> Run)>();
            if (isHttp) strategies.Add(("browser network stack", () => TryDownloadViaBrowserAsync(core, url, tmp, ct)));
            strategies.Add(("in-page fetch", () => TryDownloadInPageAsync(core, url, tmp, ct)));
            if (isHttp) strategies.Add(("HTTP client", () => TryDownloadWithHttpClientAsync(core, url, tmp, ct)));

            var downloaded = false;
            foreach (var (name, run) in strategies)
            {
                if (!await run()) { Log($"Download via {name} failed."); continue; }
                if (LooksLikeMp4(tmp, out var problem)) { Log($"Downloaded via {name} ({new FileInfo(tmp).Length / 1024} KB)."); downloaded = true; break; }
                Log($"Download via {name} did not produce a playable MP4: {problem}");
            }
            if (!downloaded) throw new VeoApiException("Could not download the generated video from Flow (the response was not a valid MP4 file).", isTransient: true);

            File.Move(tmp, destination, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch { /* best effort */ }
            throw;
        }
    }

    /// <summary>True when the file starts with an ISO base media "ftyp" box; otherwise explains what it contains instead.</summary>
    private static bool LooksLikeMp4(string path, out string problem)
    {
        var head = new byte[16];
        int read;
        using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) read = f.Read(head, 0, head.Length);
        if (read >= 8 && head[4] == 'f' && head[5] == 't' && head[6] == 'y' && head[7] == 'p') { problem = ""; return true; }
        problem = read == 0 ? "the file is empty" : $"unexpected content \"{System.Text.Encoding.ASCII.GetString(head, 0, read).ReplaceLineEndings(" ")}\"";
        return false;
    }

    /// <summary>
    /// Loads the URL with the page's network stack and cookies (CDP Network.loadNetworkResource), which follows Flow's redirect to
    /// the signed CDN URL without CORS restrictions, and streams the body to disk.
    /// </summary>
    private async Task<bool> TryDownloadViaBrowserAsync(CoreWebView2 core, string url, string tmp, CancellationToken ct)
    {
        try
        {
            var tree = JsonNode.Parse(await core.CallDevToolsProtocolMethodAsync("Page.getFrameTree", "{}").WaitAsync(EvalTimeout, ct));
            var frameId = (string?)tree?["frameTree"]?["frame"]?["id"];
            if (frameId == null) return false;

            var loaded = JsonNode.Parse(await core.CallDevToolsProtocolMethodAsync("Network.loadNetworkResource",
                Json(new { frameId, url, options = new { disableCache = false, includeCredentials = true } })).WaitAsync(TimeSpan.FromMinutes(2), ct));
            var resource = loaded?["resource"];
            var status = (int?)resource?["httpStatusCode"];
            var handle = (string?)resource?["stream"];
            Log($"Browser request: success={(bool?)resource?["success"]} http={status} error={(string?)resource?["netErrorName"]} type={(string?)resource?["headers"]?["content-type"]}");
            if ((bool?)resource?["success"] != true || handle == null || status is < 200 or >= 300) return false;

            try
            {
                await using var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var chunk = JsonNode.Parse(await core.CallDevToolsProtocolMethodAsync("IO.read", Json(new { handle, size = 1024 * 1024 })).WaitAsync(TimeSpan.FromMinutes(2), ct));
                    var data = (string?)chunk?["data"] ?? "";
                    if (data.Length > 0) await dst.WriteAsync((bool?)chunk?["base64Encoded"] == true ? Convert.FromBase64String(data) : System.Text.Encoding.UTF8.GetBytes(data), ct);
                    if ((bool?)chunk?["eof"] == true) break;
                }
            }
            finally
            {
                try { await core.CallDevToolsProtocolMethodAsync("IO.close", Json(new { handle })).WaitAsync(EvalTimeout); } catch { /* handle is released with the page anyway */ }
            }
            return true;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or FormatException or JsonException or TimeoutException)
        {
            Log($"Browser request failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>Last resort: the app's own HTTP client, sending the cookies currently held by the browser profile.</summary>
    private async Task<bool> TryDownloadWithHttpClientAsync(CoreWebView2 core, string url, string tmp, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            var live = await core.CookieManager.GetCookiesAsync(url);
            var cookies = live.Count > 0 ? string.Join("; ", live.Select(c => $"{c.Name}={c.Value}")) : _session.BuildCookieHeader(new Uri(url));
            if (cookies != null) req.Headers.TryAddWithoutValidation("Cookie", cookies);
            req.Headers.Referrer = new Uri("https://flow.google.com/");
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            Log($"HTTP client request: HTTP {(int)resp.StatusCode} type={resp.Content.Headers.ContentType}");
            if (!resp.IsSuccessStatusCode) return false;
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            await src.CopyToAsync(dst, ct);
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or COMException or InvalidOperationException)
        {
            Log($"HTTP client request failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>Fetches inside the page (so blob: URLs work) and streams the bytes out in base64 chunks.</summary>
    private async Task<bool> TryDownloadInPageAsync(CoreWebView2 core, string url, string tmp, CancellationToken ct)
    {
        const int chunk = 2 * 1024 * 1024;
        try
        {
            var size = await Eval<long>(core, $"const r = await fetch({JsonSerializer.Serialize(url)}, {{credentials:'include'}}); if(!r.ok) return -1; window.__avBlob = await r.blob(); return window.__avBlob.size;",
                TimeSpan.FromMinutes(5));
            if (size <= 0) return false;

            await using var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            for (long offset = 0; offset < size; offset += chunk)
            {
                ct.ThrowIfCancellationRequested();
                var b64 = await Eval<string>(core,
                    $"return await new Promise((res, rej) => {{ const f = new FileReader(); f.onload = () => res(f.result.split(',')[1]); f.onerror = rej; f.readAsDataURL(window.__avBlob.slice({offset}, {offset + chunk})); }});");
                await dst.WriteAsync(Convert.FromBase64String(b64 ?? ""), ct);
            }
            await Eval<bool>(core, "window.__avBlob = null; return true;");
            return true;
        }
        catch (Exception ex) when (ex is VeoApiException or COMException or FormatException)
        {
            Log($"In-page fetch failed: {ex.Message}");
            return false;
        }
    }

    // ---------- plumbing ----------

    private static Task NavigateAsync(CoreWebView2 core, string url, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Done(object? s, CoreWebView2NavigationCompletedEventArgs e)
        {
            core.NavigationCompleted -= Done;
            if (e.IsSuccess) tcs.TrySetResult();
            else tcs.TrySetException(new VeoApiException($"Could not reach Google Flow ({e.WebErrorStatus}). Check your internet connection.", isTransient: true));
        }
        core.NavigationCompleted += Done;
        ct.Register(() => tcs.TrySetCanceled(ct));
        core.Navigate(url);
        return tcs.Task;
    }

    private static async Task<bool> WaitAsync(CoreWebView2 core, Func<Task<bool>> condition, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < timeout)
        {
            ct.ThrowIfCancellationRequested();
            try { if (await condition()) return true; }
            catch (Exception ex) when (ex is COMException or InvalidOperationException) { /* context destroyed by navigation */ }
            await Task.Delay(500, ct);
        }
        return false;
    }

    private static Task<bool> IsSignedOutAsync(CoreWebView2 core) =>
        Eval<bool>(core, "return location.host === 'accounts.google.com' || (!av.promptBox() && !!av.findButton(/^sign in|^log in/));");

    private static Task<bool> HasFileInputAsync(CoreWebView2 core) =>
        Eval<bool>(core, "return !!document.querySelector('input[type=file]');");

    private static async Task<object?> TryEvalAsync(CoreWebView2 core, string body)
    {
        try { return await Eval<JsonElement?>(core, body) is { } e ? JsonToObject(e) : null; }
        catch (Exception ex) when (ex is VeoApiException or COMException) { return null; }
    }

    private static object? JsonToObject(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.String => e.GetString(),
        JsonValueKind.Number => e.GetDouble(),
        _ => null,
    };

    /// <summary>Runs <paramref name="body"/> in the page with the <c>av</c> helper object; the body must <c>return</c> a JSON value.</summary>
    private static async Task<T> Eval<T>(CoreWebView2 core, string body, TimeSpan? timeout = null)
    {
        var expression = $"(async () => {{ const av = {Helpers}; {body} }})()";
        var limit = timeout ?? EvalTimeout;
        string raw;
        try
        {
            raw = await core.CallDevToolsProtocolMethodAsync("Runtime.evaluate",
                Json(new { expression, awaitPromise = true, returnByValue = true })).WaitAsync(limit);
        }
        catch (TimeoutException timeoutEx)
        {
            throw new VeoApiException($"The Flow page stopped responding (a page script did not finish within {limit.TotalSeconds:0} seconds).", isTransient: true, timeoutEx);
        }
        var node = JsonNode.Parse(raw);
        if (node?["exceptionDetails"] is { } ex)
            throw new VeoApiException($"Flow page script failed: {(string?)ex["exception"]?["description"] ?? (string?)ex["text"]}");
        return node?["result"]?["value"] is { } v ? v.Deserialize<T>()! : default!;
    }

    private static string Json(object o) => JsonSerializer.Serialize(o);

    /// <summary>
    /// Saves &lt;time&gt;_&lt;reason&gt;.png/.txt/.html/.network.log/.console.log under flow-debug. Each part is best effort so one
    /// failure (e.g. a frozen page that cannot render a screenshot) does not lose the rest.
    /// </summary>
    private async Task<string?> SaveDebugSnapshotAsync(CoreWebView2 core, FlowNetworkMonitor? monitor = null, string reason = "error")
    {
        string dir, stem;
        try
        {
            dir = Path.Combine(_paths.Root, "flow-debug");
            Directory.CreateDirectory(dir);
            stem = Path.Combine(dir, $"{DateTime.Now:yyyyMMdd_HHmmss}_{CurrentJobId.Value}_{reason}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }

        async Task Part(string name, Func<Task> write)
        {
            try { await write(); }
            catch (Exception ex) { Log($"Could not save {name} for diagnostics: {ex.Message}"); }
        }

        await Part("screenshot", async () =>
        {
            await using var png = File.Create(stem + ".png");
            await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, png).WaitAsync(TimeSpan.FromSeconds(10));
        });
        await Part("page text", async () => await File.WriteAllTextAsync(stem + ".txt",
            await Eval<string>(core, "return location.href + '\\n\\n' + document.body.innerText;", TimeSpan.FromSeconds(15)) ?? ""));
        await Part("page HTML", async () => await File.WriteAllTextAsync(stem + ".html",
            await Eval<string>(core, "return '<!-- ' + location.href + ' visibility=' + document.webkitVisibilityState + ' -->\\n' + document.documentElement.outerHTML;", TimeSpan.FromSeconds(15)) ?? ""));
        if (monitor != null)
        {
            await Part("network log", () => File.WriteAllTextAsync(stem + ".network.log", monitor.NetworkLog()));
            await Part("console log", () => File.WriteAllTextAsync(stem + ".console.log", monitor.ConsoleLog()));
        }
        Log($"Snapshot written: {Path.GetFileName(stem)}.*");
        return dir;
    }

    // All Flow-specific page lookups. Matching is on visible text / aria-label (Flow's icons are Material ligatures,
    // so a send button reads e.g. "arrow_forward Create"), never on generated CSS class names.
    private const string Helpers = """
    {
      vis(e) { const r = e.getBoundingClientRect(), s = getComputedStyle(e); return r.width > 0 && r.height > 0 && s.visibility !== 'hidden' && s.display !== 'none'; },
      label(e) { return ((e.innerText || '') + ' ' + (e.getAttribute('aria-label') || '') + ' ' + (e.getAttribute('title') || '')).replace(/\s+/g, ' ').trim().toLowerCase(); },
      buttons(inDialog) {
        const root = inDialog ? ([...document.querySelectorAll('[role=dialog],dialog,[aria-modal=true]')].filter(this.vis).pop() || document) : document;
        return [...root.querySelectorAll('button,[role=button],[role=menuitem],[role=option],[role=tab],[role=radio],a')].filter(e => this.vis(e) && !e.disabled && e.getAttribute('aria-disabled') !== 'true');
      },
      findButton(re, inDialog) { return this.buttons(inDialog).find(e => re.test(this.label(e))) || null; },
      click(e) {
        if (!e) return false;
        e.scrollIntoView({ block: 'center' });
        for (const t of ['pointerdown', 'mousedown', 'pointerup', 'mouseup', 'click'])
          e.dispatchEvent(new MouseEvent(t, { bubbles: true, cancelable: true, view: window }));
        return true;
      },
      async choose(openRe, optionRe) {
        let opt = this.findButton(optionRe);
        if (!opt) { const opener = this.findButton(openRe); if (!opener) return false; this.click(opener); await new Promise(r => setTimeout(r, 600)); opt = this.findButton(optionRe); }
        if (!opt) { document.body.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })); return false; }
        this.click(opt); await new Promise(r => setTimeout(r, 400)); return true;
      },
      promptBox() {
        return [...document.querySelectorAll('textarea,[contenteditable=""],[contenteditable="true"],[role=textbox]')]
          .filter(e => this.vis(e) && !e.readOnly).sort((a, b) => b.getBoundingClientRect().top - a.getBoundingClientRect().top)[0] || null;
      },
      setPrompt(text) {
        const box = this.promptBox(); if (!box) return false;
        box.focus();
        if (box.tagName === 'TEXTAREA' || box.tagName === 'INPUT') {
          Object.getOwnPropertyDescriptor(Object.getPrototypeOf(box), 'value').set.call(box, text);
          box.dispatchEvent(new Event('input', { bubbles: true }));
        } else {
          document.execCommand('selectAll', false); document.execCommand('insertText', false, text);
        }
        return true;
      },
      submitButton() {
        const box = this.promptBox(); if (!box) return null;
        const sendRe = /arrow_forward|arrow_upward|\bsend\b|\bgenerate\b|\bcreate\b/;
        const boxTop = box.getBoundingClientRect().top - 200;
        const candidates = this.buttons().filter(e => sendRe.test(this.label(e)) && e.getBoundingClientRect().bottom > boxTop && !/new project|create with|create new/.test(this.label(e)));
        return candidates.sort((a, b) => b.getBoundingClientRect().right - a.getBoundingClientRect().right)[0] || null;
      },
      submitTarget() {
        const e = this.submitButton(); if (!e) return null;
        e.scrollIntoView({ block: 'center' });
        const r = e.getBoundingClientRect(), X = r.left + r.width / 2, Y = r.top + r.height / 2;
        const hit = document.elementFromPoint(X, Y);
        return { X, Y, Label: this.label(e).slice(0, 80), Covered: !hit || !e.contains(hit) };
      },
      // Flow's creation agent answers a prompt with a plan and waits for "Approve" / "Reject" before generating anything.
      approveTarget() {
        const btns = this.buttons();
        if (!btns.some(e => /\b(reject|deny|decline)\b/.test(this.label(e)))) return null;
        const ok = btns.filter(e => /\b(approve|allow|confirm|accept|go ahead)\b/.test(this.label(e)) && !/\b(reject|deny|decline|cancel)\b/.test(this.label(e)));
        const e = ok.find(x => !/\balways\b/.test(this.label(x))) || ok[0];
        if (!e) return null;
        e.scrollIntoView({ block: 'center' });
        const r = e.getBoundingClientRect(), X = r.left + r.width / 2, Y = r.top + r.height / 2;
        const hit = document.elementFromPoint(X, Y);
        return { X, Y, Label: this.label(e).slice(0, 80), Covered: !hit || !e.contains(hit) };
      },
      clickApprove() { const t = this.approveTarget(); if (!t) return false; const b = this.buttons().find(e => this.label(e).slice(0, 80) === t.Label); return this.click(b); },
      text(e) { return ((e && (e.value ?? e.innerText)) || '').trim(); },
      started(baseline, prompt) {
        if (this.progressText()) return 'progress ' + this.progressText();
        const known = new Set(baseline);
        const status = this.lines().find(l => l.length < 120 && !known.has(l) && !prompt.includes(l) && /generating|queued|in queue|starting|preparing|processing|rendering/i.test(l));
        if (status) return 'status "' + status + '"';
        if ([...document.querySelectorAll('[role=progressbar],progress')].some(e => this.vis(e))) return 'progress indicator';
        if (!this.text(this.promptBox())) return 'prompt box cleared';
        return null;
      },
      thumbnails() { return [...document.querySelectorAll('flow-video-tile img.thumbnail')].map(i => i.currentSrc || i.src).filter(Boolean); },
      tileThumbnail(known) {
        const set = new Set(known || []);
        return [...document.querySelectorAll('flow-video-tile img.thumbnail')].find(i => { const s = i.currentSrc || i.src; return s && !set.has(s) && this.vis(i); }) || null;
      },
      // A finished video tile: a thumbnail that was not on the page before the prompt was submitted.
      newTile(baseline) {
        const img = this.tileThumbnail(baseline); if (!img) return null;
        img.scrollIntoView({ block: 'center' });
        const r = img.getBoundingClientRect();
        const named = img.closest('[aria-label]');
        return { X: r.left + r.width / 2, Y: r.top + r.height / 2, Label: ((named && named.getAttribute('aria-label')) || '').slice(0, 80), Covered: false };
      },
      videos() {
        const out = new Set();
        const add = s => { if (s && typeof s === 'string' && !s.startsWith('data:')) out.add(s); };
        for (const v of document.querySelectorAll('video')) {
          add(v.currentSrc); add(v.getAttribute('src') && v.src); add(v.dataset && v.dataset.src);
          for (const s of v.querySelectorAll('source')) add(s.getAttribute('src') && s.src);
        }
        for (const a of document.querySelectorAll('a[href]'))
          if (/\.mp4(\?|$)|video\/mp4/i.test(a.href) || (a.hasAttribute('download') && /video|mp4/i.test(a.href + ' ' + a.download))) add(a.href);
        return [...out];
      },
      diag(baseline, prompt, baseVideos) {
        const known = new Set(baseline), oldVideos = new Set(baseVideos);
        const vids = [...document.querySelectorAll('video')];
        const short = s => (s || '').slice(0, 60);
        const fresh = this.lines().filter(l => !known.has(l) && !prompt.includes(l) && l.length < 160).slice(-6);
        return JSON.stringify({
          url: location.pathname, visibility: document.webkitVisibilityState,
          videoEls: vids.length,
          videoSrcs: vids.slice(-3).map(v => short(v.currentSrc || v.getAttribute('src') || (v.querySelector('source') || {}).src || '(no src)') + ' rs=' + v.readyState),
          newVideos: this.videos().filter(v => !oldVideos.has(v)).length,
          imgs: document.images.length, tiles: this.thumbnails().length,
          progressbars: [...document.querySelectorAll('[role=progressbar],progress')].filter(e => this.vis(e)).length,
          percent: this.progressText(),
          approval: (this.approveTarget() || {}).Label || null,
          newLines: fresh
        });
      },
      lines() { return document.body.innerText.split('\n').map(s => s.trim()).filter(Boolean); },
      newLines(baseline, re, ignore) {
        const known = new Set(baseline);
        return this.lines().find(l => l.length < 300 && !known.has(l) && !(ignore && ignore.includes(l)) && re.test(l)) || null;
      },
      progressText() {
        const m = this.lines().filter(l => /^\d{1,3}\s?%$/.test(l)).pop();
        return m || null;
      }
    }
    """;
}
