using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AutoVeo.Models;
using AutoVeo.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AutoVeo.ViewModels;

public enum JobState { Idle, Queued, Submitting, Polling, Completed, Failed, Cancelled }

/// <summary>
/// One row of the batch list: editable prompt + optional start frame, and the live state of its generation.
/// The <see cref="IBatchJob"/> callbacks come from worker threads and are marshalled to the UI thread here.
/// </summary>
public sealed partial class PromptJobViewModel : ObservableObject, IBatchJob
{
    private static readonly Brush Grey = Frozen("#6B7280"), Amber = Frozen("#B45309"), Blue = Frozen("#2563EB"),
        Green = Frozen("#15803D"), Red = Frozen("#B91C1C");

    private GenerationRequest? _request;
    private CancellationTokenSource? _cts;
    private CancellationToken _token;

    private DispatcherTimer? _ticker, _doneTimer;
    private JobState _stage;
    private DateTime _stageStart;
    private double _stageFrom, _stageCeiling, _stageTau = 1;
    private bool _hasRealProgress;

    private static Brush Frozen(string hex)
    {
        var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        b.Freeze();
        return b;
    }

    // ---- editable content ----
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasContent), nameof(CanRun), nameof(CanRunRow), nameof(RunTooltip))]
    private string _prompt = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasImage), nameof(HasContent), nameof(CanRun), nameof(CanRunRow), nameof(RunTooltip))]
    private string? _imagePath;

    [ObservableProperty] private BitmapSource? _imageThumbnail;

    /// <summary>1-based position in the list, maintained by the owner.</summary>
    [ObservableProperty] private int _number;

    // ---- run state ----
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StateText), nameof(StateBrush), nameof(IsActive), nameof(IsEditable),
        nameof(CanRun), nameof(CanRetry), nameof(CanRunRow), nameof(RunTooltip), nameof(IsCompleted), nameof(IsFailed),         nameof(CanPlay), nameof(PreviewMessage), nameof(ShowProgress))]
    private JobState _state = JobState.Idle;

    [ObservableProperty] private string _status = "";

    /// <summary>Completion percentage (0-100) of the current run. Real when the backend reports it, otherwise simulated.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ProgressText))]
    private double _progress;

    /// <summary>Keeps the progress bar on screen briefly after completion so the final jump to 100% is visible.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowProgress))]
    private bool _showCompletedProgress;

    public string ProgressText => $"{(int)Math.Round(Progress)}%";
    public bool ShowProgress => IsActive || ShowCompletedProgress;

    /// <summary>Full error text for failed rows.</summary>
    [ObservableProperty] private string? _error;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanPlay), nameof(HasVideo), nameof(PreviewMessage))]
    private string? _videoPath;

    public bool HasImage => ImagePath != null;
    public bool HasVideo => VideoPath != null;
    public bool HasContent => !string.IsNullOrWhiteSpace(Prompt) || ImagePath != null;
    public bool IsActive => State is JobState.Queued or JobState.Submitting or JobState.Polling;
    public bool IsEditable => !IsActive;
    public bool CanRun => State == JobState.Idle && HasContent;
    public bool CanRetry => State is JobState.Failed or JobState.Cancelled;

    /// <summary>The Run button is always shown; it is enabled for idle rows with content and for failed/cancelled rows (retry).</summary>
    public bool CanRunRow => CanRun || CanRetry;

    public string RunTooltip => State switch
    {
        JobState.Idle when !HasContent => "Enter a prompt to run",
        JobState.Idle => "Run this row",
        JobState.Failed or JobState.Cancelled => "Retry this row",
        JobState.Completed => "Already completed",
        _ => "Already running",
    };

    public bool IsCompleted => State == JobState.Completed;
    public bool IsFailed => State == JobState.Failed;
    public bool CanPlay => State == JobState.Completed && VideoPath != null;
    public string StateText => State.ToString();

    /// <summary>Text shown in the inline preview box while there is no video to display.</summary>
    public string PreviewMessage => State switch
    {
        JobState.Idle => "Preview appears here after generation",
        JobState.Queued => "Waiting for a free slot…",
        JobState.Submitting => "Submitting to Google…",
        JobState.Polling => "Generating video…",
        JobState.Failed => "No video (see the error)",
        JobState.Cancelled => "Cancelled",
        _ => "Video not available",
    };

    public Brush StateBrush => State switch
    {
        JobState.Queued => Amber,
        JobState.Submitting or JobState.Polling => Blue,
        JobState.Completed => Green,
        JobState.Failed => Red,
        _ => Grey,
    };

    /// <summary>Raised on the UI thread after a run ends in any terminal state.</summary>
    public event Action<PromptJobViewModel>? RunEnded;

    // ---- lifecycle driven by the owner ----

    /// <summary>Snapshots the request and moves to Queued. The row's token is linked to the batch-level token.</summary>
    public void Arm(GenerationRequest request, CancellationToken batchToken)
    {
        StopProgress();
        Progress = 0;
        ShowCompletedProgress = false;
        _request = request;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(batchToken);
        _token = _cts.Token;
        Error = null;
        VideoPath = null;
        Status = "Waiting for a free slot…";
        State = JobState.Queued;
    }

    public void Cancel()
    {
        try { _cts?.Cancel(); }
        catch (ObjectDisposedException) { /* run already ended */ }
    }

    public PromptJobViewModel Duplicate() =>
        new() { Prompt = Prompt, ImagePath = ImagePath, ImageThumbnail = ImageThumbnail };

    private void Finish(JobState state, string status, string? error = null)
    {
        StopTicker();
        if (state == JobState.Completed)
        {
            Progress = 100;
            ShowCompletedProgress = true;
            _doneTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
            _doneTimer.Tick += (_, _) =>
            {
                StopDoneTimer();
                ShowCompletedProgress = false;
            };
            _doneTimer.Start();
        }
        Error = error;
        Status = status;
        State = state;
        _cts?.Dispose();
        _cts = null;
        RunEnded?.Invoke(this);
    }

    /// <summary>Stops this row's progress timers; called when a run ends and when the row is removed.</summary>
    public void StopProgress()
    {
        StopTicker();
        StopDoneTimer();
    }

    // ---- progress simulation ----
    // Stages follow an eased curve from the value at stage entry towards a ceiling: from + (ceiling - from) * (1 - e^(-t/tau)).
    // The final stage's ceiling is 95%, so the bar slows down but never reaches 100% before the video really exists.

    private void StartTicker()
    {
        StopTicker();
        _ticker = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _ticker.Tick += (_, _) => Tick();
        _ticker.Start();
    }

    private void StopTicker()
    {
        if (_ticker == null) return;
        _ticker.Stop();
        _ticker = null;
    }

    private void StopDoneTimer()
    {
        if (_doneTimer == null) return;
        _doneTimer.Stop();
        _doneTimer = null;
    }

    private void BeginStage(double ceiling, double tauSeconds, double floor = 0)
    {
        if (floor > Progress) Progress = floor;
        _stageFrom = Progress;
        _stageCeiling = ceiling;
        _stageTau = tauSeconds;
        _stageStart = DateTime.UtcNow;
    }

    private void Tick()
    {
        if (!IsActive || _hasRealProgress) return;
        var t = (DateTime.UtcNow - _stageStart).TotalSeconds;
        var value = _stageFrom + (_stageCeiling - _stageFrom) * (1 - Math.Exp(-t / _stageTau));
        if (value > Progress) Progress = value;
    }

    private static void OnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(action);
    }

    // ---- IBatchJob (worker threads) ----

    GenerationRequest IBatchJob.Request => _request ?? throw new InvalidOperationException("Job was not armed.");
    CancellationToken IBatchJob.CancellationToken => _token;

    void IBatchJob.OnStarted() => OnUi(() =>
    {
        if (!IsActive) return;
        State = JobState.Submitting;
        Status = "Starting…";
        _hasRealProgress = false;
        _stage = JobState.Submitting;
        BeginStage(ceiling: 5, tauSeconds: 8);
        StartTicker();
    });

    void IBatchJob.OnProgress(GenerationProgress p) => OnUi(() =>
    {
        if (!IsActive) return;
        State = p.Phase == GenerationPhase.Polling ? JobState.Polling : JobState.Submitting;
        Status = $"{p.Status}   ({p.Elapsed:mm\\:ss})";

        if (State == JobState.Polling && _stage != JobState.Polling)
        {
            _stage = JobState.Polling;
            BeginStage(ceiling: 95, tauSeconds: 60, floor: 15);
        }
        else if (State == JobState.Submitting && p.Status.Contains("Submitting the prompt", StringComparison.OrdinalIgnoreCase))
            BeginStage(ceiling: 15, tauSeconds: 15, floor: 10);

        // A real percentage wins over the simulation, but never moves the bar backwards or to 100% before completion.
        if (p.Percent is { } real)
        {
            _hasRealProgress = true;
            Progress = Math.Max(Progress, Math.Min(real, 99));
        }
    });

    void IBatchJob.OnCompleted(string videoPath, TimeSpan elapsed) => OnUi(() =>
    {
        VideoPath = videoPath;
        Finish(JobState.Completed, $"Done in {elapsed:mm\\:ss}");
    });

    void IBatchJob.OnFailed(string message) => OnUi(() => Finish(JobState.Failed, "Failed", message));

    void IBatchJob.OnCancelled() => OnUi(() => Finish(JobState.Cancelled, "Cancelled (a submitted job may still run on Google's side)"));
}
