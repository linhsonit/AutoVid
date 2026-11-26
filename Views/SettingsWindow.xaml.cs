using System.Windows;
using AutoVeo.ViewModels;

namespace AutoVeo.Views;

public partial class SettingsWindow : Window
{
    private readonly SettingsViewModel _vm;

    public SettingsWindow(SettingsViewModel vm)
    {
        InitializeComponent();
        DataContext = _vm = vm;
        vm.RequestClose += saved => DialogResult = saved;
    }

    // PasswordBox.Password is intentionally not a dependency property, so forward it by hand.
    private void OnApiKeyChanged(object sender, RoutedEventArgs e) => _vm.NewApiKey = ApiKeyBox.Password;

    private void OnClientSecretChanged(object sender, RoutedEventArgs e) => _vm.NewClientSecret = ClientSecretBox.Password;
}
