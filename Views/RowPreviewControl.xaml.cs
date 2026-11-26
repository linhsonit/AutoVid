using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using AutoVeo.Helpers;

namespace AutoVeo.Views;

/// <summary>
/// Inline 16:9 preview for one prompt row. Bind <see cref="Source"/> to the row's video path: it loads the file and shows
/// the first frame paused. Single click toggles play/pause, double click opens <see cref="VideoPreviewWindow"/> fullscreen.
/// Setting the source to null, or unloading the control (row removed/cleared), releases the file handle.
/// </summary>
public partial class RowPreviewControl : UserControl
{
    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source), typeof(string), typeof(RowPreviewControl),
        new PropertyMetadata(null, (d, e) => ((RowPreviewControl)d).OnSourceChanged((string?)e.NewValue)));

    /// <summary>Text shown at the top of the fullscreen pop-out (typically the prompt).</summary>
    public static readonly DependencyProperty CaptionProperty = DependencyProperty.Register(
        nameof(Caption), typeof(string), typeof(RowPreviewControl));

    // Only one row preview plays at a time so audio never overlaps.
    private static RowPreviewControl? _active;

    private static readonly TimeSpan FirstFrame = TimeSpan.FromMilliseconds(100);

    private bool _isPlaying;
    private bool _ready;
    private bool _opening;

    public RowPreviewControl() => InitializeComponent();

    public string? Source
    {
        get => (string?)GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public string? Caption
    {
        get => (string?)GetValue(CaptionProperty);
        set => SetValue(CaptionProperty, value);
    }

    /// <summary>Pauses whichever inline preview is currently playing (if any).</summary>
    public static void PauseActive() => _active?.Pause();

    private void OnSourceChanged(string? path)
    {
        Unload();
        Load(path);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // The control may have been unloaded (and released its file) while detached from the visual tree.
        if (Media.Source == null) Load(Source);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => Unload();

    private void Load(string? path)
    {
        FailText.Visibility = Visibility.Collapsed;
        if (string.IsNullOrEmpty(path)) return;
        if (!File.Exists(path))
        {
            ShowFailure("Video file not found.");
            return;
        }

        _opening = true;
        Media.Source = new Uri(path);
        Media.Play(); // Manual mode only starts loading on Play(); MediaOpened pauses again on the first frame
    }

    /// <summary>Stops playback and closes the media so Windows releases the file handle and decoder resources.</summary>
    private void Unload()
    {
        if (ReferenceEquals(_active, this)) _active = null;
        _opening = false;
        Media.Stop();
        Media.Close();
        Media.Source = null;
        SetReady(false);
        SetPlaying(false);
    }

    private void OnMediaOpened(object sender, RoutedEventArgs e)
    {
        if (!_opening) return;
        _opening = false;
        Media.Pause();
        Media.Position = FirstFrame; // with ScrubbingEnabled this renders the frame while paused
        SetReady(true);
        SetPlaying(false);
        UpdateMuteGlyph();
    }

    private void OnMediaEnded(object sender, RoutedEventArgs e)
    {
        Media.Pause();
        Media.Position = TimeSpan.Zero;
        if (ReferenceEquals(_active, this)) _active = null;
        SetPlaying(false);
    }

    private void OnMediaFailed(object sender, ExceptionRoutedEventArgs e)
    {
        _opening = false;
        SetReady(false);
        SetPlaying(false);
        var reason = MediaDiagnostics.LogFailure("RowPreview", Source, e.ErrorException);
        ShowFailure(string.IsNullOrEmpty(reason) ? "This video could not be played." : "This video could not be played.\n" + reason);
    }

    private void ShowFailure(string message)
    {
        FailText.Text = message;
        FailText.Visibility = Visibility.Visible;
    }

    // ---- input ----

    private void OnSurfaceMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_ready) return;
        if (e.ClickCount == 2) OpenFullscreen();
        else if (e.ClickCount == 1) TogglePlay();
        e.Handled = true;
    }

    private void OnFullscreenClick(object sender, RoutedEventArgs e) => OpenFullscreen();

    private void OnMuteClick(object sender, RoutedEventArgs e)
    {
        Media.IsMuted = !Media.IsMuted;
        UpdateMuteGlyph();
    }

    private void TogglePlay()
    {
        if (_isPlaying)
        {
            Pause();
            return;
        }

        if (_active is { } other && !ReferenceEquals(other, this)) other.Pause();
        _active = this;
        Media.Play();
        SetPlaying(true);
    }

    private void OpenFullscreen()
    {
        if (!_ready || Source is not { } path) return;
        Pause();
        var start = Media.Position;
        var owner = Window.GetWindow(this);
        // Deferred so the pop-out isn't activated in the middle of this window's mouse-down handling.
        Dispatcher.BeginInvoke(() => VideoPreviewWindow.Open(owner, path, start, Caption), DispatcherPriority.Background);
    }

    private void Pause()
    {
        if (ReferenceEquals(_active, this)) _active = null;
        if (!_isPlaying) return;
        Media.Pause();
        SetPlaying(false);
    }

    private void SetReady(bool ready)
    {
        _ready = ready;
        ClickSurface.IsHitTestVisible = ready;
        MuteButton.IsEnabled = ready;
        FullscreenButton.IsEnabled = ready;
    }

    private void SetPlaying(bool playing)
    {
        _isPlaying = playing;
        PlayOverlay.Visibility = _ready && !playing ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateMuteGlyph() => MuteButton.Content = Media.IsMuted ? "\uE74F" : "\uE767"; // Mute / Volume glyphs
}
