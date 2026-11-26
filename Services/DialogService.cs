using System.Windows;
using Microsoft.Win32;
using AutoVeo.Helpers;
using AutoVeo.Services.Auth;
using AutoVeo.ViewModels;
using AutoVeo.Views;
using Microsoft.Extensions.DependencyInjection;

namespace AutoVeo.Services;

public enum DeleteChoice { Cancel, EntryOnly, EntryAndVideo }

/// <summary>Abstraction over WPF dialogs so view models stay UI-framework-free and testable.</summary>
public interface IDialogService
{
    string? PickImage();
    string? PickFile(string title, string filter);
    string? PickSaveVideo(string suggestedFileName);
    DeleteChoice AskDelete(string promptPreview, bool videoExists);
    void ShowError(string message);
    void ShowInfo(string message);
    /// <summary>Shows the modal settings window; true if the user saved.</summary>
    bool ShowSettings();
    /// <summary>Shows the embedded Google Flow sign-in; true if a session was captured.</summary>
    bool ShowFlowLogin();
    /// <summary>Shows the bulk paste dialog; returns the split prompts, or null if cancelled/empty.</summary>
    IReadOnlyList<string>? ShowBulkImport();
    /// <summary>Opens a video in the fullscreen pop-out player (replacing any open one) and pauses inline previews.</summary>
    void ShowVideoPreview(string videoPath, string? caption);
    /// <summary>Closes the fullscreen pop-out if it is showing <paramref name="videoPath"/> (or any video when null).</summary>
    void CloseVideoPreview(string? videoPath = null);
}

public sealed class WpfDialogService : IDialogService
{
    private readonly IServiceProvider _services;

    public WpfDialogService(IServiceProvider services) => _services = services;

    private static Window? Owner => Application.Current?.MainWindow;

    public string? PickImage() => PickFile("Choose a reference image", ImageHelper.DialogFilter);

    public string? PickFile(string title, string filter)
    {
        var dlg = new OpenFileDialog { Title = title, Filter = filter, CheckFileExists = true };
        return dlg.ShowDialog(Owner) == true ? dlg.FileName : null;
    }

    public string? PickSaveVideo(string suggestedFileName)
    {
        var dlg = new SaveFileDialog
        {
            Title = "Save video",
            Filter = "MP4 video (*.mp4)|*.mp4",
            DefaultExt = ".mp4",
            AddExtension = true,
            OverwritePrompt = true,
            FileName = suggestedFileName,
        };
        return dlg.ShowDialog(Owner) == true ? dlg.FileName : null;
    }

    public DeleteChoice AskDelete(string promptPreview, bool videoExists)
    {
        if (!videoExists)
        {
            var r = MessageBox.Show(Owner, $"Delete this history entry?\n\n“{promptPreview}”", "Delete",
                MessageBoxButton.OKCancel, MessageBoxImage.Question);
            return r == MessageBoxResult.OK ? DeleteChoice.EntryOnly : DeleteChoice.Cancel;
        }

        var result = MessageBox.Show(Owner,
            $"Delete this history entry?\n\n“{promptPreview}”\n\nYes = delete the entry AND the cached video file\nNo = delete the entry only (keep the file)",
            "Delete", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
        return result switch
        {
            MessageBoxResult.Yes => DeleteChoice.EntryAndVideo,
            MessageBoxResult.No => DeleteChoice.EntryOnly,
            _ => DeleteChoice.Cancel,
        };
    }

    public void ShowError(string message) => MessageBox.Show(Owner, message, "Auto Veo", MessageBoxButton.OK, MessageBoxImage.Error);

    public void ShowInfo(string message) => MessageBox.Show(Owner, message, "Auto Veo", MessageBoxButton.OK, MessageBoxImage.Information);

    public bool ShowSettings()
    {
        var vm = _services.GetRequiredService<SettingsViewModel>();
        var window = new SettingsWindow(vm) { Owner = Owner };
        return window.ShowDialog() == true;
    }

    public IReadOnlyList<string>? ShowBulkImport()
    {
        var window = new BulkImportWindow { Owner = Owner };
        return window.ShowDialog() == true ? window.Prompts : null;
    }

    public void ShowVideoPreview(string videoPath, string? caption) =>
        VideoPreviewWindow.Open(Owner, videoPath, TimeSpan.Zero, caption);

    public void CloseVideoPreview(string? videoPath = null) => VideoPreviewWindow.CloseCurrent(videoPath);

    public bool ShowFlowLogin()
    {
        var window = new FlowLoginWindow(_services.GetRequiredService<IFlowSessionStore>(), _services.GetRequiredService<AppPaths>()) { Owner = Application.Current?.Windows.OfType<SettingsWindow>().FirstOrDefault() ?? Owner };
        return window.ShowDialog() == true;
    }
}
