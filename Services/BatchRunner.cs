using AutoVeo.Models;

namespace AutoVeo.Services;

/// <summary>One unit of work for <see cref="IBatchRunner"/>. Callbacks may arrive on any thread; implementers must marshal to the UI.</summary>
public interface IBatchJob
{
    GenerationRequest Request { get; }

    /// <summary>Cancels just this job (it is expected to be linked to the batch-level token by its owner).</summary>
    CancellationToken CancellationToken { get; }

    /// <summary>The job acquired a concurrency slot and started.</summary>
    void OnStarted();
    void OnProgress(GenerationProgress progress);
    void OnCompleted(string videoPath, TimeSpan elapsed);
    void OnFailed(string message);
    void OnCancelled();
}

/// <summary>Runs generation jobs in parallel, never more than the configured number at the same time.</summary>
public interface IBatchRunner
{
    int MaxConcurrency { get; }

    /// <summary>Changes the limit at any time; running jobs are never interrupted, the new limit applies as slots free up.</summary>
    void SetMaxConcurrency(int value);

    /// <summary>
    /// Runs every job (each waits for a free slot first) and completes when all of them have finished.
    /// A failing job never affects the others: all outcomes are reported through the job's callbacks.
    /// </summary>
    Task RunAsync(IEnumerable<IBatchJob> jobs);
}

public sealed class BatchRunner : IBatchRunner
{
    private readonly IVeoApiClient _veo;
    private readonly IHistoryRepository _history;

    // Slot count is adjusted at runtime: raising the limit releases permits; lowering it records "excess" permits
    // that waiting jobs absorb (instead of using) as they acquire them.
    private readonly SemaphoreSlim _slots = new(0, int.MaxValue);
    private readonly object _limitLock = new();
    private int _excess;

    // SQLite writes are serialised so concurrent completions never contend for the database file.
    private readonly SemaphoreSlim _historyLock = new(1, 1);

    private int _limit;

    public BatchRunner(IVeoApiClient veo, IHistoryRepository history, ISettingsService settings)
    {
        _veo = veo;
        _history = history;
        SetMaxConcurrency(settings.Current.MaxParallelJobs);
    }

    public int MaxConcurrency => _limit;

    public void SetMaxConcurrency(int value)
    {
        value = Math.Clamp(value, 1, BatchLimits.Max);
        lock (_limitLock)
        {
            var diff = value - _limit;
            _limit = value;
            if (diff < 0) _excess += -diff;
            else
            {
                var cancelOut = Math.Min(_excess, diff);
                _excess -= cancelOut;
                if (diff - cancelOut > 0) _slots.Release(diff - cancelOut);
            }
        }
    }

    private bool TryAbsorbExcess()
    {
        lock (_limitLock)
        {
            if (_excess == 0) return false;
            _excess--;
            return true;
        }
    }

    public Task RunAsync(IEnumerable<IBatchJob> jobs) =>
        Task.WhenAll(jobs.Select(job => Task.Run(() => RunOneAsync(job))));

    private async Task RunOneAsync(IBatchJob job)
    {
        try
        {
            do await _slots.WaitAsync(job.CancellationToken).ConfigureAwait(false);
            while (TryAbsorbExcess());
        }
        catch (OperationCanceledException)
        {
            job.OnCancelled(); // cancelled while still queued
            return;
        }

        try
        {
            job.OnStarted();
            var progress = new InlineProgress(job.OnProgress);
            var request = job.Request;

            var result = await _veo.GenerateAsync(request, progress, job.CancellationToken).ConfigureAwait(false);

            await SaveHistoryAsync(request, result).ConfigureAwait(false);
            job.OnCompleted(result.VideoPath, result.Elapsed);
        }
        catch (OperationCanceledException)
        {
            job.OnCancelled();
        }
        catch (VeoApiException ex)
        {
            job.OnFailed(ex.Message);
        }
        catch (Exception ex)
        {
            job.OnFailed($"Unexpected error: {ex.Message}");
        }
        finally
        {
            _slots.Release();
        }
    }

    private async Task SaveHistoryAsync(GenerationRequest request, GenerationResult result)
    {
        var entry = new HistoryEntry
        {
            Prompt = request.Prompt,
            ModelId = request.ModelId,
            AspectRatio = request.AspectRatio,
            Resolution = request.Resolution,
            DurationSeconds = request.DurationSeconds,
            GenerateAudio = request.GenerateAudio,
            SourceImagePath = request.ImagePath,
            VideoPath = result.VideoPath,
        };

        await _historyLock.WaitAsync().ConfigureAwait(false);
        try { await _history.AddAsync(entry).ConfigureAwait(false); }
        finally { _historyLock.Release(); }
    }

    /// <summary>Unlike <see cref="Progress{T}"/> this invokes the callback synchronously on the reporting thread.</summary>
    private sealed class InlineProgress(Action<GenerationProgress> report) : IProgress<GenerationProgress>
    {
        public void Report(GenerationProgress value) => report(value);
    }
}

public static class BatchLimits
{
    public const int Max = 5;
}
