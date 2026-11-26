using System.IO;
using AutoVeo.Models;

namespace AutoVeo.ViewModels;

/// <summary>Display wrapper around a <see cref="HistoryEntry"/> for the sidebar list.</summary>
public sealed class HistoryItemViewModel
{
    public HistoryItemViewModel(HistoryEntry entry) => Entry = entry;

    public HistoryEntry Entry { get; }

    public string Title
    {
        get
        {
            var oneLine = string.Join(' ', Entry.Prompt.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)).Trim();
            if (oneLine.Length == 0) return "(image only)";
            return oneLine.Length > 80 ? oneLine[..80] + "…" : oneLine;
        }
    }

    public string Subtitle =>
        $"{Entry.CreatedUtc.ToLocalTime():g}  ·  {Entry.AspectRatio}  ·  {Entry.Resolution}  ·  {Entry.DurationSeconds}s";

    public string ModelText => Entry.SourceImagePath == null ? Entry.ModelId : $"{Entry.ModelId}  ·  image→video";

    public bool VideoMissing => !File.Exists(Entry.VideoPath);
}
