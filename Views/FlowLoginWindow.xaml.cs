using System.IO;
using System.Windows;
using AutoVeo.Services;
using AutoVeo.Services.Auth;
using Microsoft.Web.WebView2.Core;

namespace AutoVeo.Views;

/// <summary>Embedded Edge (WebView2) window where the user signs in to Google Flow; on confirmation the session cookies are captured.</summary>
public partial class FlowLoginWindow : Window
{
    public const string StartUrl = "https://flow.google.com/";

    // Cookies are collected for every origin the sign-in and Flow touch.
    private static readonly string[] CookieOrigins =
    {
        "https://accounts.google.com", "https://www.google.com", "https://flow.google.com", "https://labs.google",
    };

    private readonly IFlowSessionStore _store;
    private readonly string _userDataFolder;

    public FlowLoginWindow(IFlowSessionStore store, AppPaths paths)
    {
        InitializeComponent();
        _store = store;
        _userDataFolder = Path.Combine(paths.Root, "webview");
        Loaded += async (_, _) => await InitBrowserAsync();
    }

    private async Task InitBrowserAsync()
    {
        try
        {
            var env = await FlowGenerationClient.CreateEnvironmentAsync(_userDataFolder);
            await Browser.EnsureCoreWebView2Async(env);
            Browser.CoreWebView2.Navigate(StartUrl);
            SaveButton.IsEnabled = true;
        }
        catch (Exception ex) when (ex is WebView2RuntimeNotFoundException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            MessageBox.Show(this,
                "The Microsoft Edge WebView2 Runtime is required for this sign-in.\nInstall it from https://developer.microsoft.com/microsoft-edge/webview2/ and try again.\n\n" + ex.Message,
                "Auto Veo", MessageBoxButton.OK, MessageBoxImage.Warning);
            DialogResult = false;
        }
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        SaveButton.IsEnabled = false;
        try
        {
            var all = new Dictionary<string, FlowCookie>();
            foreach (var origin in CookieOrigins)
            {
                foreach (var c in await Browser.CoreWebView2.CookieManager.GetCookiesAsync(origin))
                {
                    DateTimeOffset? expires = c.IsSession ? null : new DateTimeOffset(c.Expires.ToUniversalTime(), TimeSpan.Zero);
                    all[$"{c.Domain}|{c.Path}|{c.Name}"] = new FlowCookie(c.Name, c.Value, c.Domain, c.Path, c.IsSecure, expires);
                }
            }

            // SID / __Secure-*PSID are Google's account-session cookies: without them the user is not signed in.
            if (!all.Values.Any(c => c.Name is "SID" or "__Secure-1PSID" or "__Secure-3PSID"))
            {
                MessageBox.Show(this, "No Google sign-in cookies were found. Finish signing in (until Flow's project page loads) and try again.",
                    "Auto Veo", MessageBoxButton.OK, MessageBoxImage.Information);
                SaveButton.IsEnabled = true;
                return;
            }

            _store.Save(all.Values);
            DialogResult = true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Could not read the browser session:\n" + ex.Message, "Auto Veo", MessageBoxButton.OK, MessageBoxImage.Error);
            SaveButton.IsEnabled = true;
        }
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;
}
