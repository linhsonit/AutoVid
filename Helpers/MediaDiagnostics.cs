using System.Diagnostics;
using System.IO;
using System.Text;

namespace AutoVeo.Helpers;

/// <summary>Explains why a <see cref="System.Windows.Controls.MediaElement"/> failed to play a local file.</summary>
public static class MediaDiagnostics
{
    private static readonly object LogLock = new();

    /// <summary>
    /// Logs the failing source, the exception (type, HRESULT, message) and what the file actually contains to the debugger
    /// and to %LocalAppData%\AutoVeo\flow-debug\flow.log. Returns a short reason suitable for showing to the user.
    /// </summary>
    public static string LogFailure(string player, string? path, Exception? error)
    {
        var file = Inspect(path, out var reason);
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [Player] {player} failed: src={path ?? "(none)"} | {file} | " +
                   $"error={error?.GetType().Name ?? "(none)"} hresult=0x{error?.HResult ?? 0:X8} message={error?.Message ?? "(none)"}";
        Trace.WriteLine(line);
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AutoVeo", "flow-debug");
            lock (LogLock)
            {
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "flow.log"), line + Environment.NewLine);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* logging is best effort */ }
        return reason;
    }

    private static string Inspect(string? path, out string reason)
    {
        reason = "";
        if (string.IsNullOrEmpty(path)) return "file=(no path)";
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) { reason = "The video file is missing."; return "file=missing"; }

            var head = new byte[16];
            int read;
            using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) read = f.Read(head, 0, head.Length);

            var isMp4 = read >= 8 && head[4] == 'f' && head[5] == 't' && head[6] == 'y' && head[7] == 'p';
            if (!isMp4) reason = read == 0 ? "The video file is empty." : "The file is not a valid MP4 video (it may be a web page returned instead of the video).";
            var text = Encoding.ASCII.GetString(head, 0, read);
            return $"file={info.Length} bytes, mp4Header={isMp4}, head=\"{new string(text.Select(c => c < 32 || c > 126 ? '.' : c).ToArray())}\"";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"file=unreadable ({ex.Message})";
        }
    }
}
