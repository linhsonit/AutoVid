namespace AutoVeo.Helpers;

public static class PromptSplitter
{
    /// <summary>
    /// Splits pasted text into prompts. Default: prompts are separated by one or more blank lines (a prompt may span
    /// several lines). With <paramref name="onePerLine"/> every non-empty line is its own prompt.
    /// </summary>
    public static IReadOnlyList<string> Split(string? text, bool onePerLine)
    {
        if (string.IsNullOrWhiteSpace(text)) return Array.Empty<string>();

        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var result = new List<string>();

        if (onePerLine)
        {
            result.AddRange(lines.Select(l => l.Trim()).Where(l => l.Length > 0));
            return result;
        }

        var current = new List<string>();
        void Flush()
        {
            if (current.Count > 0) result.Add(string.Join(Environment.NewLine, current));
            current.Clear();
        }

        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) Flush();
            else current.Add(line.TrimEnd());
        }
        Flush();
        return result;
    }
}
