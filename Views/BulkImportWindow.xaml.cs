using System.Windows;
using AutoVeo.Helpers;

namespace AutoVeo.Views;

public partial class BulkImportWindow : Window
{
    public BulkImportWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => InputBox.Focus();
    }

    public IReadOnlyList<string> Prompts { get; private set; } = Array.Empty<string>();

    private void OnOk(object sender, RoutedEventArgs e)
    {
        Prompts = PromptSplitter.Split(InputBox.Text, PerLineBox.IsChecked == true);
        DialogResult = Prompts.Count > 0;
    }
}
