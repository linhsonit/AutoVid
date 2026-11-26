using System.IO;
using System.Globalization;
using AutoVeo.Models;
using Microsoft.Data.Sqlite;

namespace AutoVeo.Services;

public interface IHistoryRepository
{
    Task InitializeAsync(CancellationToken ct = default);
    Task AddAsync(HistoryEntry entry, CancellationToken ct = default);
    Task<HistoryEntry?> GetAsync(Guid id, CancellationToken ct = default);

    /// <summary>Newest first. Empty/null query returns everything (up to <paramref name="limit"/>); otherwise matches prompt, model or parameters.</summary>
    Task<IReadOnlyList<HistoryEntry>> SearchAsync(string? query, int limit = 500, CancellationToken ct = default);

    /// <summary>Deletes the row; optionally also the cached MP4 (only if it lives inside the app cache folder).</summary>
    Task<HistoryDeleteResult> DeleteAsync(Guid id, bool deleteVideoFile, CancellationToken ct = default);
}

/// <summary>SQLite-backed history stored in %LocalAppData%\AutoVeo\history.db.</summary>
public sealed class HistoryRepository : IHistoryRepository
{
    private const string Columns =
        "id, created_utc, prompt, model_id, aspect_ratio, resolution, duration_seconds, generate_audio, source_image_path, video_path";

    private readonly string _connectionString;
    private readonly string _cacheDirectory;

    public HistoryRepository(AppPaths paths)
    {
        _connectionString = new SqliteConnectionStringBuilder { DataSource = paths.DatabasePath }.ToString();
        _cacheDirectory = Path.GetFullPath(paths.CacheDirectory);
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS history (
                id                TEXT PRIMARY KEY,
                created_utc       TEXT NOT NULL,
                prompt            TEXT NOT NULL,
                model_id          TEXT NOT NULL,
                aspect_ratio      TEXT NOT NULL,
                resolution        TEXT NOT NULL,
                duration_seconds  INTEGER NOT NULL,
                generate_audio    INTEGER NOT NULL,
                source_image_path TEXT NULL,
                video_path        TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_history_created ON history(created_utc DESC);
            """;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task AddAsync(HistoryEntry e, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"INSERT INTO history ({Columns}) VALUES ($id,$created,$prompt,$model,$aspect,$res,$dur,$audio,$img,$video)";
        cmd.Parameters.AddWithValue("$id", e.Id.ToString());
        // Round-trip ISO-8601 sorts lexicographically == chronologically.
        cmd.Parameters.AddWithValue("$created", e.CreatedUtc.UtcDateTime.ToString("o", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$prompt", e.Prompt);
        cmd.Parameters.AddWithValue("$model", e.ModelId);
        cmd.Parameters.AddWithValue("$aspect", e.AspectRatio);
        cmd.Parameters.AddWithValue("$res", e.Resolution);
        cmd.Parameters.AddWithValue("$dur", e.DurationSeconds);
        cmd.Parameters.AddWithValue("$audio", e.GenerateAudio ? 1 : 0);
        cmd.Parameters.AddWithValue("$img", (object?)e.SourceImagePath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$video", e.VideoPath);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<HistoryEntry?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {Columns} FROM history WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Map(reader) : null;
    }

    public async Task<IReadOnlyList<HistoryEntry>> SearchAsync(string? query, int limit = 500, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = conn.CreateCommand();

        var sql = $"SELECT {Columns} FROM history";
        if (!string.IsNullOrWhiteSpace(query))
        {
            // Every whitespace-separated term must match at least one searchable column (AND of ORs).
            var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var clauses = new List<string>();
            for (var i = 0; i < terms.Length; i++)
            {
                clauses.Add($"(prompt LIKE $t{i} ESCAPE '\\' OR model_id LIKE $t{i} ESCAPE '\\' " +
                            $"OR aspect_ratio LIKE $t{i} ESCAPE '\\' OR resolution LIKE $t{i} ESCAPE '\\' " +
                            $"OR source_image_path LIKE $t{i} ESCAPE '\\')");
                cmd.Parameters.AddWithValue($"$t{i}", "%" + EscapeLike(terms[i]) + "%");
            }
            sql += " WHERE " + string.Join(" AND ", clauses);
        }
        cmd.CommandText = sql + " ORDER BY created_utc DESC LIMIT $limit";
        cmd.Parameters.AddWithValue("$limit", limit);

        var list = new List<HistoryEntry>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) list.Add(Map(reader));
        return list;
    }

    public async Task<HistoryDeleteResult> DeleteAsync(Guid id, bool deleteVideoFile, CancellationToken ct = default)
    {
        var entry = await GetAsync(id, ct);
        if (entry == null) return new(false, false, null);

        await using (var conn = await OpenAsync(ct))
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "DELETE FROM history WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", id.ToString());
            await cmd.ExecuteNonQueryAsync(ct);
        }

        if (!deleteVideoFile) return new(true, false, null);

        try
        {
            var full = Path.GetFullPath(entry.VideoPath);
            // Safety: never delete files outside the app's own cache folder.
            if (!full.StartsWith(_cacheDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return new(true, false, "The video is outside the app cache, so it was left untouched.");
            if (File.Exists(full)) File.Delete(full);
            return new(true, true, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(true, false, ex.Message);
        }
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);
        return conn;
    }

    private static string EscapeLike(string s) =>
        s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private static HistoryEntry Map(SqliteDataReader r) => new()
    {
        Id = Guid.Parse(r.GetString(0)),
        CreatedUtc = DateTimeOffset.Parse(r.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
        Prompt = r.GetString(2),
        ModelId = r.GetString(3),
        AspectRatio = r.GetString(4),
        Resolution = r.GetString(5),
        DurationSeconds = r.GetInt32(6),
        GenerateAudio = r.GetInt32(7) != 0,
        SourceImagePath = r.IsDBNull(8) ? null : r.GetString(8),
        VideoPath = r.GetString(9),
    };
}
