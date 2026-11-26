namespace AutoVeo.Models;

/// <summary>User-selected parameters for one generation. The backend/auth come from <see cref="AppSettings"/>.</summary>
public sealed record GenerationRequest(
    string Prompt,
    string ModelId,
    string AspectRatio,
    string Resolution,
    int DurationSeconds,
    bool GenerateAudio,
    string? ImagePath);

public sealed record GenerationResult(string VideoPath, string OperationName, TimeSpan Elapsed);

/// <summary>Where a running job currently is. Veo gives no percentage, so the UI only distinguishes these coarse phases.</summary>
public enum GenerationPhase { Submitting, Polling }

/// <summary>
/// Progress snapshot for the UI. <paramref name="Percent"/> (0-100) is only set when the backend really reports one
/// (Flow shows a "42%" label on the tile); otherwise the UI simulates progress from the phase and elapsed time.
/// </summary>
public sealed record GenerationProgress(string Status, TimeSpan Elapsed, GenerationPhase Phase = GenerationPhase.Submitting, int? Percent = null);

/// <summary>Raised for every API/auth/validation failure; <see cref="Exception.Message"/> is safe to show to the user.</summary>
public sealed class VeoApiException : Exception
{
    public VeoApiException(string message, bool isTransient = false, Exception? inner = null)
        : base(message, inner) => IsTransient = isTransient;

    /// <summary>True when retrying the same call later may succeed (429, 5xx, network blips).</summary>
    public bool IsTransient { get; }
}
