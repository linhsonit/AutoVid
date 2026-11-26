using System.Windows;
using System.Windows.Input;
using AutoVeo.Helpers;
using AutoVeo.ViewModels;

namespace AutoVeo.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;

    public MainWindow(MainViewModel vm)
    {
        InitializeComponent();
        DataContext = _vm = vm;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        DarkTitleBar.Apply(this);
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try { await _vm.InitializeAsync(); }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not open the local library:\n{ex.Message}", "Auto Veo", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // Double-click an item to replay it (single-click buttons handle the other actions).
    private void OnHistoryItemMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && sender is FrameworkElement { DataContext: HistoryItemViewModel item })
            _vm.PlayHistoryCommand.Execute(item);
    }

    // ---- drag & drop of a start-frame image onto a prompt row (validation lives in the view model) ----

    private static string? FirstDroppedFile(DragEventArgs e) =>
        e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files
            ? files[0] : null;

    private void OnRowImageDragOver(object sender, DragEventArgs e)
    {
        var editable = (sender as FrameworkElement)?.DataContext is PromptJobViewModel { IsEditable: true };
        e.Effects = editable && FirstDroppedFile(e) != null ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnRowImageDrop(object sender, DragEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is PromptJobViewModel row && FirstDroppedFile(e) is { } path)
            _vm.TrySetRowImage(row, path);
        e.Handled = true;
    }
}
