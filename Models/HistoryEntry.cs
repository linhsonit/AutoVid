namespace AutoVeo.Models;

/// <summary>One row of the local prompt/generation library.</summary>
public sealed class HistoryEntry
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
    public string Prompt { get; init; } = "";
    public string ModelId { get; init; } = "";
    public string AspectRatio { get; init; } = "16:9";
    public string Resolution { get; init; } = "720p";
    public int DurationSeconds { get; init; } = 8;
    public bool GenerateAudio { get; init; } = true;

    /// <summary>Original path of the reference image, or null for text-to-video.</summary>
    public string? SourceImagePath { get; init; }

    /// <summary>Absolute path of the cached MP4.</summary>
    public string VideoPath { get; init; } = "";
}

/// <summary>Outcome of <c>IHistoryRepository.DeleteAsync</c>.</summary>
public sealed record HistoryDeleteResult(bool EntryDeleted, bool VideoDeleted, string? VideoError);
