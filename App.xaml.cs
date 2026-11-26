using System.Net.Http;
using System.Windows;
using System.Windows.Threading;
using AutoVeo.Services;
using AutoVeo.Services.Auth;
using AutoVeo.ViewModels;
using AutoVeo.Views;
using Microsoft.Extensions.DependencyInjection;

namespace AutoVeo;

public partial class App : Application
{
    private ServiceProvider? _services;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandled;

        // Dialogs (settings, bulk paste, Flow sign-in) get the dark title bar too; MainWindow applies it earlier in OnSourceInitialized.
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, args) =>
        {
            if (s is Window w && ReferenceEquals(args.OriginalSource, w)) Helpers.DarkTitleBar.Apply(w);
        }));

        var sc = new ServiceCollection();
        sc.AddSingleton<AppPaths>();
        sc.AddSingleton<ISettingsService, SettingsService>();
        sc.AddSingleton<ISecretStore, DpapiSecretStore>();
        sc.AddSingleton<IFlowSessionStore, FlowSessionStore>();
        // One shared HttpClient; per-call timeouts are enforced with CancellationTokens (generation + download can be long).
        sc.AddSingleton(_ => new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AutomaticDecompression = System.Net.DecompressionMethods.All,
        })
        { Timeout = Timeout.InfiniteTimeSpan });
        sc.AddSingleton<IAuthService, AuthService>();
        sc.AddSingleton<IFlowGenerationClient, FlowGenerationClient>();
        sc.AddSingleton<IVeoApiClient, VeoApiClient>();
        sc.AddSingleton<IHistoryRepository, HistoryRepository>();
        sc.AddSingleton<IBatchRunner, BatchRunner>();
        sc.AddSingleton<IDialogService>(sp => new WpfDialogService(sp));
        sc.AddSingleton<MainViewModel>();
        sc.AddTransient<SettingsViewModel>();
        _services = sc.BuildServiceProvider();

        var window = new MainWindow(_services.GetRequiredService<MainViewModel>());
        MainWindow = window;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _services?.Dispose();
        base.OnExit(e);
    }

    private static void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show($"Unexpected error:\n{e.Exception.Message}", "Auto Veo", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
