using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Collections.ObjectModel;
using AutoVeo.Helpers;
using AutoVeo.Models;
using AutoVeo.Services;
using AutoVeo.Services.Auth;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AutoVeo.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly ISettingsService _settings;
    private readonly IAuthService _auth;
    private readonly IBatchRunner _runner;
    private readonly IHistoryRepository _history;
    private readonly IDialogService _dialogs;

    private CancellationTokenSource? _searchCts;
    // Batch-level token: every row's own token is linked to it, so a row can be cancelled alone or all at once.
    private CancellationTokenSource _batchCts = new();
    private int _refreshVersion;
    private bool _wasBusy;

    public MainViewModel(ISettingsService settings, IAuthService auth, IBatchRunner runner,
        IHistoryRepository history, IDialogService dialogs)
    {
        _settings = settings;
        _auth = auth;
        _runner = runner;
        _history = history;
        _dialogs = dialogs;
        _modelId = settings.Current.ModelId;
        _maxConcurrency = Math.Clamp(settings.Current.MaxParallelJobs, 1, BatchLimits.Max);
        _runner.SetMaxConcurrency(_maxConcurrency);
        Rows.CollectionChanged += OnRowsChanged;
        CreateRow();
        ApplyBackendConstraints();
        UpdateSummary();
    }

    // ---- option lists ----
    public IReadOnlyList<string> KnownModelIds => KnownModels.All;
    public IReadOnlyList<string> AspectRatios { get; } = new[] { "16:9", "9:16" };
    public IReadOnlyList<int> ConcurrencyOptions { get; } = Enumerable.Range(1, BatchLimits.Max).ToArray();
    public bool IsOmniModel => KnownModels.IsOmni(ModelId ?? "");
    public IReadOnlyList<string> Resolutions => IsOmniModel ? KnownModels.OmniResolutions : KnownModels.VeoResolutions;
    public IReadOnlyList<int> Durations => IsOmniModel ? KnownModels.OmniDurations : KnownModels.VeoDurations;

    // Shown as a banner above the editor until credentials are configured.
    [ObservableProperty] private string? _setupProblem;
    public bool NeedsSetup => SetupProblem != null;
    partial void OnSetupProblemChanged(string? value) => OnPropertyChanged(nameof(NeedsSetup));

    // ---- shared generation parameters (snapshotted into each row when it is queued) ----
    [ObservableProperty] private string _modelId;
    [ObservableProperty] private string _aspectRatio = "16:9";
    [ObservableProperty] private string _resolution = "720p";
    [ObservableProperty] private int _durationSeconds = 8;
    [ObservableProperty] private bool _generateAudio = true;

    // ---- batch state ----
    public ObservableCollection<PromptJobViewModel> Rows { get; } = new();

    [ObservableProperty] private int _maxConcurrency;
    [ObservableProperty] private string _batchSummary = "";

    /// <summary>True while at least one row is queued or running (drives the progress bar).</summary>
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(CancelAllCommand))]
    private bool _isBusy;

    [ObservableProperty] private string _statusText = "Ready";

    // ---- history ----
    public ObservableCollection<HistoryItemViewModel> History { get; } = new();
    [ObservableProperty] private string _searchText = "";

    public bool HasNoHistory => History.Count == 0;
    public bool CanToggleAudio => _settings.Current.Backend == ApiBackend.VertexAi;
    public string BackendDescription =>
        $"{_settings.Current.Backend switch { ApiBackend.GeminiApi => "Gemini API", ApiBackend.VertexAi => "Vertex AI", _ => "Google Flow (session)" }}  ·  {_settings.Current.ModelId}";

    // ---------- lifecycle ----------

    public async Task InitializeAsync()
    {
        await _history.InitializeAsync();
        await RefreshHistoryAsync();
        SetupProblem = _auth.GetConfigurationProblem();
        if (SetupProblem != null)
        {
            StatusText = "Connect to Google to start generating.";
            OpenSettings(); // first run: guide the user straight to the connection screen
        }
    }

    // ---------- property hooks ----------

    // Veo only: 1080p is limited to 8 s clips; keep the two settings consistent in both directions.
    partial void OnResolutionChanged(string value)
    {
        if (!IsOmniModel && value == "1080p" && DurationSeconds != 8) DurationSeconds = 8;
    }

    partial void OnDurationSecondsChanged(int value)
    {
        if (!IsOmniModel && value != 8 && Resolution == "1080p") Resolution = "720p";
    }

    partial void OnModelIdChanged(string value)
    {
        OnPropertyChanged(nameof(IsOmniModel));
        OnPropertyChanged(nameof(Resolutions));
        OnPropertyChanged(nameof(Durations));
        // Snap to the nearest valid option when switching model family (the ComboBox would otherwise show blank).
        if (!Resolutions.Contains(Resolution)) Resolution = "720p";
        if (!Durations.Contains(DurationSeconds)) DurationSeconds = Durations.OrderBy(d => Math.Abs(d - DurationSeconds)).First();
    }

    partial void OnMaxConcurrencyChanged(int value)
    {
        var clamped = Math.Clamp(value, 1, BatchLimits.Max);
        if (clamped != value) { MaxConcurrency = clamped; return; }
        _runner.SetMaxConcurrency(clamped);
        _settings.Current.MaxParallelJobs = clamped;
        _settings.Save();
    }

    partial void OnSearchTextChanged(string value) => _ = DebouncedRefreshAsync();

    // ---------- rows ----------

    private PromptJobViewModel CreateRow(string prompt = "", int? index = null) =>
        InsertRow(new PromptJobViewModel { Prompt = prompt }, index);

    private PromptJobViewModel InsertRow(PromptJobViewModel row, int? index = null)
    {
        row.PropertyChanged += OnRowPropertyChanged;
        row.RunEnded += OnRowRunEnded;
        Rows.Insert(index ?? Rows.Count, row);
        return row;
    }

    private void OnRowsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        for (var i = 0; i < Rows.Count; i++) Rows[i].Number = i + 1;
        UpdateSummary();
    }

    private void OnRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PromptJobViewModel.State) or nameof(PromptJobViewModel.HasContent)) UpdateSummary();
    }

    private void OnRowRunEnded(PromptJobViewModel row)
    {
        // The row's inline preview loads the result itself; just pick up the new library entry.
        if (row.State == JobState.Completed) _ = RefreshHistoryAsync();
    }

    private void DetachRow(PromptJobViewModel row)
    {
        row.StopProgress();
        row.PropertyChanged -= OnRowPropertyChanged;
        row.RunEnded -= OnRowRunEnded;
    }

    private void EnsureOneRow()
    {
        if (Rows.Count == 0) CreateRow();
    }

    [RelayCommand]
    private void AddRow() => CreateRow();

    [RelayCommand]
    private void BulkImport()
    {
        if (_dialogs.ShowBulkImport() is not { Count: > 0 } prompts) return;

        // Fill a trailing empty row first so importing into a fresh window doesn't leave a blank row behind.
        var queue = new Queue<string>(prompts);
        if (Rows.Count > 0 && Rows[^1] is { State: JobState.Idle, HasContent: false } blank) blank.Prompt = queue.Dequeue();
        while (queue.Count > 0) CreateRow(queue.Dequeue());
        StatusText = $"Added {prompts.Count} prompt row(s).";
    }

    [RelayCommand]
    private void DuplicateRow(PromptJobViewModel? row)
    {
        if (row == null) return;
        InsertRow(row.Duplicate(), Rows.IndexOf(row) + 1);
    }

    [RelayCommand]
    private void RemoveRow(PromptJobViewModel? row)
    {
        if (row == null) return;
        row.Cancel();
        DetachRow(row);
        Rows.Remove(row);
        EnsureOneRow();
    }

    [RelayCommand]
    private void ClearCompleted()
    {
        foreach (var row in Rows.Where(r => r.State == JobState.Completed).ToList())
        {
            DetachRow(row);
            Rows.Remove(row);
        }
        EnsureOneRow();
    }

    [RelayCommand]
    private void ClearAll()
    {
        _batchCts.Cancel();
        foreach (var row in Rows.ToList()) DetachRow(row);
        Rows.Clear();
        CreateRow();
    }

    // ---------- per-row images ----------

    [RelayCommand]
    private void BrowseRowImage(PromptJobViewModel? row)
    {
        if (row is { IsEditable: true } && _dialogs.PickImage() is { } path) TrySetRowImage(row, path);
    }

    /// <summary>Used by the browse button and by drag &amp; drop onto a row (called from the view's drop handler).</summary>
    public bool TrySetRowImage(PromptJobViewModel row, string path)
    {
        if (!row.IsEditable) return false;
        try
        {
            ImageHelper.ValidateAndGetMime(path);
        }
        catch (VeoApiException ex)
        {
            _dialogs.ShowError(ex.Message);
            return false;
        }

        row.ImagePath = path;
        row.ImageThumbnail = ImageHelper.TryLoadThumbnail(path); // null (e.g. WebP w/o codec) → view shows a placeholder
        return true;
    }

    [RelayCommand]
    private void ClearRowImage(PromptJobViewModel? row)
    {
        if (row is not { IsEditable: true }) return;
        row.ImagePath = null;
        row.ImageThumbnail = null;
    }

    // ---------- running ----------

    private bool CanRunAll() => Rows.Any(r => r.CanRun);

    [RelayCommand(CanExecute = nameof(CanRunAll))]
    private void RunAll() => QueueRows(Rows.Where(r => r.CanRun).ToList());

    /// <summary>Runs one idle row, or retries a failed/cancelled one.</summary>
    [RelayCommand]
    private void RunRow(PromptJobViewModel? row)
    {
        if (row != null && (row.CanRun || row.CanRetry)) QueueRows(new[] { row });
    }

    /// <summary>Snapshots the shared parameters into each row and hands the rows to the batch runner.</summary>
    private void QueueRows(IReadOnlyList<PromptJobViewModel> rows)
    {
        if (rows.Count == 0) return;

        if (_auth.GetConfigurationProblem() is { } problem)
        {
            StatusText = problem;
            if (_dialogs.ShowSettings()) ReloadSettingsState();
            return;
        }

        _settings.Current.ModelId = ModelId.Trim();
        _settings.Save();
        OnPropertyChanged(nameof(BackendDescription));

        if (_batchCts.IsCancellationRequested)
        {
            _batchCts.Dispose();
            _batchCts = new CancellationTokenSource();
        }

        var audio = CanToggleAudio ? GenerateAudio : true;
        foreach (var row in rows)
        {
            var request = new GenerationRequest(row.Prompt.Trim(), ModelId.Trim(), AspectRatio, Resolution,
                DurationSeconds, audio, row.ImagePath);
            row.Arm(request, _batchCts.Token);
        }

        _ = RunBatchAsync(rows);
    }

    private async Task RunBatchAsync(IReadOnlyList<PromptJobViewModel> rows)
    {
        try { await _runner.RunAsync(rows); }
        catch (Exception ex) { StatusText = $"Batch error: {ex.Message}"; }
    }

    private bool CanCancelAll() => IsBusy;

    [RelayCommand(CanExecute = nameof(CanCancelAll))]
    private void CancelAll() => _batchCts.Cancel();

    [RelayCommand]
    private void CancelRow(PromptJobViewModel? row) => row?.Cancel();

    private void UpdateSummary()
    {
        var counted = Rows.Where(r => r.State != JobState.Idle || r.HasContent).ToList();
        var done = counted.Count(r => r.State == JobState.Completed);
        var running = counted.Count(r => r.State is JobState.Submitting or JobState.Polling);
        var queued = counted.Count(r => r.State == JobState.Queued);
        var failed = counted.Count(r => r.State == JobState.Failed);
        var cancelled = counted.Count(r => r.State == JobState.Cancelled);

        BatchSummary = $"Completed: {done}/{counted.Count}  |  Running: {running}  |  Queued: {queued}  |  Failed: {failed}"
                       + (cancelled > 0 ? $"  |  Cancelled: {cancelled}" : "");
        IsBusy = running + queued > 0;

        if (IsBusy) StatusText = $"Generating… ({running} running, {queued} waiting)";
        else if (_wasBusy) StatusText = $"Batch finished: {done} completed, {failed} failed" + (cancelled > 0 ? $", {cancelled} cancelled." : ".");
        _wasBusy = IsBusy;

        RunAllCommand.NotifyCanExecuteChanged();
    }

    // ---------- results ----------

    [RelayCommand]
    private void OpenRowFolder(PromptJobViewModel? row)
    {
        if (row?.VideoPath is not { } path) return;
        try
        {
            var args = File.Exists(path) ? $"/select,\"{path}\"" : $"\"{Path.GetDirectoryName(path)}\"";
            Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _dialogs.ShowError($"Could not open the folder:\n{ex.Message}");
        }
    }

    [RelayCommand]
    private void SaveRowVideo(PromptJobViewModel? row)
    {
        if (row is { CanPlay: true, VideoPath: { } path }) SaveVideoCopy(path, row.Prompt);
    }

    private void SaveVideoCopy(string source, string prompt)
    {
        if (!File.Exists(source))
        {
            _dialogs.ShowError("The cached video file no longer exists on disk.");
            return;
        }

        var target = _dialogs.PickSaveVideo(SuggestFileName(prompt));
        if (target == null) return;

        try
        {
            File.Copy(source, target, overwrite: true);
            StatusText = $"Saved to {target}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _dialogs.ShowError($"Could not save the video:\n{ex.Message}");
        }
    }

    [RelayCommand]
    private void OpenSettings()
    {
        if (_dialogs.ShowSettings()) ReloadSettingsState();
        else SetupProblem = _auth.GetConfigurationProblem();
    }

    private void ReloadSettingsState()
    {
        ModelId = _settings.Current.ModelId;
        ApplyBackendConstraints();
        OnPropertyChanged(nameof(CanToggleAudio));
        OnPropertyChanged(nameof(BackendDescription));
        SetupProblem = _auth.GetConfigurationProblem();
        StatusText = SetupProblem ?? "Settings saved.";
    }

    private void ApplyBackendConstraints()
    {
        // The Gemini API always generates audio for Veo 3.x and has no switch for it.
        if (_settings.Current.Backend == ApiBackend.GeminiApi) GenerateAudio = true;
    }

    private static string SuggestFileName(string prompt)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(prompt.Take(40).Select(c => invalid.Contains(c) ? ' ' : c).ToArray()).Trim();
        if (clean.Length == 0) clean = "video";
        return $"{clean} {DateTime.Now:yyyyMMdd-HHmm}.mp4";
    }

    // ---------- history ----------

    [RelayCommand]
    private void PlayHistory(HistoryItemViewModel? item)
    {
        if (item == null) return;
        if (item.VideoMissing)
        {
            _dialogs.ShowError("The cached video file no longer exists on disk.");
            return;
        }
        _dialogs.ShowVideoPreview(item.Entry.VideoPath, item.Entry.Prompt);
        StatusText = "Playing from library.";
    }

    [RelayCommand]
    private void SaveHistoryVideo(HistoryItemViewModel? item)
    {
        if (item != null) SaveVideoCopy(item.Entry.VideoPath, item.Entry.Prompt);
    }

    /// <summary>Loads the entry's prompt (and reference image, if still present) into a prompt row and its parameters into the shared settings.</summary>
    [RelayCommand]
    private void ReloadHistory(HistoryItemViewModel? item)
    {
        if (item == null) return;
        var e = item.Entry;

        ModelId = e.ModelId;
        AspectRatio = e.AspectRatio;
        // Duration first so the 1080p ⇄ 8 s coupling never rewrites a valid combination.
        DurationSeconds = e.DurationSeconds;
        Resolution = e.Resolution;
        if (CanToggleAudio) GenerateAudio = e.GenerateAudio;

        var row = Rows.Count > 0 && Rows[^1] is { State: JobState.Idle, HasContent: false } blank ? blank : CreateRow();
        row.Prompt = e.Prompt;

        if (e.SourceImagePath == null) ClearRowImage(row);
        else if (File.Exists(e.SourceImagePath)) TrySetRowImage(row, e.SourceImagePath);
        else
        {
            ClearRowImage(row);
            StatusText = "Settings loaded, but the original reference image is missing.";
            return;
        }
        StatusText = $"Prompt and settings loaded into row #{row.Number}.";
    }

    [RelayCommand]
    private async Task DeleteHistoryAsync(HistoryItemViewModel? item)
    {
        if (item == null) return;
        var choice = _dialogs.AskDelete(item.Title, !item.VideoMissing);
        if (choice == DeleteChoice.Cancel) return;

        var deleteFile = choice == DeleteChoice.EntryAndVideo;
        if (deleteFile)
        {
            // Rows keep the video open in their inline preview; release it so the file can actually be deleted.
            foreach (var row in Rows.Where(r => string.Equals(r.VideoPath, item.Entry.VideoPath, StringComparison.OrdinalIgnoreCase)))
                row.VideoPath = null;
            // Same for the fullscreen pop-out.
            _dialogs.CloseVideoPreview(item.Entry.VideoPath);
        }
        if (deleteFile) await Task.Delay(150);

        var result = await _history.DeleteAsync(item.Entry.Id, deleteFile);
        if (deleteFile && result.VideoError != null)
            _dialogs.ShowError($"The entry was removed, but the video file could not be deleted:\n{result.VideoError}");
        await RefreshHistoryAsync();
    }

    private async Task DebouncedRefreshAsync()
    {
        _searchCts?.Cancel();
        var cts = _searchCts = new CancellationTokenSource();
        try
        {
            await Task.Delay(250, cts.Token);
            await RefreshHistoryAsync(cts.Token);
        }
        catch (OperationCanceledException) { /* superseded by a newer keystroke */ }
    }

    private async Task RefreshHistoryAsync(CancellationToken ct = default)
    {
        var version = ++_refreshVersion;
        var entries = await _history.SearchAsync(SearchText, ct: ct);
        if (version != _refreshVersion) return; // a newer refresh is already in flight
        History.Clear();
        foreach (var e in entries) History.Add(new HistoryItemViewModel(e));
        OnPropertyChanged(nameof(HasNoHistory));
    }
}
