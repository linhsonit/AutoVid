using System.IO;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using AutoVeo.Helpers;

namespace AutoVeo.Views;

/// <summary>
/// Fullscreen pop-out player for one video. Only one instance is open at a time; closing it (Esc, Close button or
/// double-click on the video) stops and closes the <see cref="System.Windows.Controls.MediaElement"/> so the file
/// handle is released, then returns focus to the owner.
/// </summary>
public partial class VideoPreviewWindow : Window
{
    private static VideoPreviewWindow? _current;

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly string _path;
    private readonly TimeSpan _start;
    private bool _isPlaying;
    private bool _isDragging;
    private bool _updatingSlider;

    private VideoPreviewWindow(string path, TimeSpan start, string? caption)
    {
        InitializeComponent();
        _path = path;
        _start = start;
        CaptionText.Text = string.IsNullOrWhiteSpace(caption) ? Path.GetFileName(path) : caption.ReplaceLineEndings(" ");
        _timer.Tick += (_, _) => SyncPosition();
    }

    /// <summary>The file currently shown in the pop-out, if any.</summary>
    public static string? CurrentPath => _current?._path;

    /// <summary>Pauses every inline row preview and shows <paramref name="path"/> fullscreen, replacing any open pop-out.</summary>
    public static void Open(Window? owner, string path, TimeSpan start, string? caption)
    {
        RowPreviewControl.PauseActive();
        _current?.Close();
        var window = new VideoPreviewWindow(path, start, caption);
        if (owner is { IsLoaded: true }) window.Owner = owner;
        _current = window;
        window.Show();
        window.Activate();
    }

    /// <summary>Closes the pop-out (optionally only if it is showing <paramref name="path"/>), releasing its file handle.</summary>
    public static void CloseCurrent(string? path = null)
    {
        if (_current is { } w && (path == null || string.Equals(w._path, path, StringComparison.OrdinalIgnoreCase)))
            w.Close();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!File.Exists(_path))
        {
            ShowFailure("Video file not found.");
            return;
        }
        Media.Source = new Uri(_path);
        Media.Play(); // Manual mode only starts loading on Play()
        SetPlaying(true);
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        if (ReferenceEquals(_current, this)) _current = null;
        _timer.Stop();
        Media.Stop();
        Media.Close();
        Media.Source = null;
        Owner?.Activate();
    }

    private void OnMediaOpened(object sender, RoutedEventArgs e)
    {
        var total = Media.NaturalDuration.HasTimeSpan ? Media.NaturalDuration.TimeSpan : TimeSpan.Zero;
        SetSlider(0, Math.Max(total.TotalSeconds, 0.1));
        // Resume from the inline position unless it is (almost) at the end.
        if (_start > TimeSpan.Zero && _start < total - TimeSpan.FromMilliseconds(500)) Media.Position = _start;
        SeekSlider.IsEnabled = true;
        PlayPauseButton.IsEnabled = true;
        _timer.Start();
        SyncPosition();
    }

    private void OnMediaEnded(object sender, RoutedEventArgs e)
    {
        Media.Pause();
        Media.Position = TimeSpan.Zero;
        SetPlaying(false);
        SyncPosition();
    }

    private void OnMediaFailed(object sender, ExceptionRoutedEventArgs e)
    {
        _timer.Stop();
        SetPlaying(false);
        PlayPauseButton.IsEnabled = false;
        SeekSlider.IsEnabled = false;
        var reason = MediaDiagnostics.LogFailure("VideoPreview", _path, e.ErrorException);
        ShowFailure("This video could not be played.\n" + (string.IsNullOrEmpty(reason) ? e.ErrorException?.Message : reason));
    }

    private void ShowFailure(string message)
    {
        FailText.Text = message;
        FailText.Visibility = Visibility.Visible;
        PlayOverlay.Visibility = Visibility.Collapsed;
    }

    // ---- input ----

    private void OnSurfaceMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) Close();
        else if (e.ClickCount == 1 && PlayPauseButton.IsEnabled) TogglePlay();
        e.Handled = true;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape: Close(); break;
            case Key.Space when PlayPauseButton.IsEnabled: TogglePlay(); break;
            case Key.M: ToggleMute(); break;
            case Key.Left when SeekSlider.IsEnabled: SeekBy(-5); break;
            case Key.Right when SeekSlider.IsEnabled: SeekBy(5); break;
            default: return;
        }
        e.Handled = true;
    }

    private void OnPlayPauseClick(object sender, RoutedEventArgs e) => TogglePlay();

    private void OnMuteClick(object sender, RoutedEventArgs e) => ToggleMute();

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void TogglePlay()
    {
        if (_isPlaying) Media.Pause(); else Media.Play();
        SetPlaying(!_isPlaying);
    }

    private void ToggleMute()
    {
        Media.IsMuted = !Media.IsMuted;
        MuteButton.Content = Media.IsMuted ? "\uE74F" : "\uE767"; // Mute / Volume glyphs
    }

    private void SeekBy(double seconds)
    {
        var target = Math.Clamp(Media.Position.TotalSeconds + seconds, 0, SeekSlider.Maximum);
        Media.Position = TimeSpan.FromSeconds(target);
        SyncPosition();
    }

    // ---- seek bar ----

    private void OnSeekDragStarted(object sender, DragStartedEventArgs e) => _isDragging = true;

    private void OnSeekDragCompleted(object sender, DragCompletedEventArgs e) => _isDragging = false;

    private void OnSeekValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        // Ignore changes made by the timer; only user scrubbing/clicks should seek.
        if (_updatingSlider) return;
        Media.Position = TimeSpan.FromSeconds(e.NewValue);
        UpdateTimeText();
    }

    private void SyncPosition()
    {
        if (_isDragging) return;
        _updatingSlider = true;
        SeekSlider.Value = Math.Min(Media.Position.TotalSeconds, SeekSlider.Maximum);
        _updatingSlider = false;
        UpdateTimeText();
    }

    private void SetSlider(double value, double max)
    {
        _updatingSlider = true;
        SeekSlider.Maximum = max;
        SeekSlider.Value = value;
        _updatingSlider = false;
    }

    private void UpdateTimeText() =>
        TimeText.Text = $"{Format(Media.Position)} / {Format(TimeSpan.FromSeconds(SeekSlider.Maximum))}";

    private static string Format(TimeSpan t) => $"{(int)t.TotalMinutes:00}:{t.Seconds:00}";

    private void SetPlaying(bool playing)
    {
        _isPlaying = playing;
        PlayPauseButton.Content = playing ? "\uE769" : "\uE768"; // Pause / Play glyphs
        PlayOverlay.Visibility = playing ? Visibility.Collapsed : Visibility.Visible;
    }
}
