using System.IO;
using AutoVeo.Models;
using AutoVeo.Services;
using AutoVeo.Services.Auth;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AutoVeo.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly ISettingsService _settings;
    private readonly ISecretStore _secrets;
    private readonly IAuthService _auth;
    private readonly IDialogService _dialogs;
    private readonly IVeoApiClient _veo;
    private readonly IFlowSessionStore _flow;

    public SettingsViewModel(ISettingsService settings, ISecretStore secrets, IAuthService auth, IDialogService dialogs, IVeoApiClient veo, IFlowSessionStore flow)
    {
        _flow = flow;
        _settings = settings;
        _secrets = secrets;
        _auth = auth;
        _dialogs = dialogs;
        _veo = veo;

        var s = settings.Current;
        _backend = s.Backend;
        _authMode = s.AuthMode;
        _modelId = s.ModelId;
        _projectId = s.ProjectId;
        _location = s.Location;
        _oAuthClientId = s.OAuthClientId;
        _pollIntervalSeconds = s.PollIntervalSeconds;
        _timeoutMinutes = s.TimeoutMinutes;
        RefreshAvailableAuthModes();
        RefreshAccountText();
    }

    /// <summary>Raised when the window should close; argument = settings were saved.</summary>
    public event Action<bool>? RequestClose;

    public IReadOnlyList<ApiBackend> Backends { get; } = new[] { ApiBackend.GeminiApi, ApiBackend.VertexAi, ApiBackend.GoogleFlow };
    public IReadOnlyList<string> KnownModelIds => KnownModels.All;

    [ObservableProperty] private IReadOnlyList<AuthMode> _availableAuthModes = Array.Empty<AuthMode>();

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsVertex), nameof(ShowApiKey))]
    private ApiBackend _backend;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowOAuth), nameof(ShowServiceAccount), nameof(ShowApiKey))]
    private AuthMode _authMode;

    [ObservableProperty] private string _modelId;
    [ObservableProperty] private string _projectId;
    [ObservableProperty] private string _location;
    [ObservableProperty] private string _oAuthClientId;
    [ObservableProperty] private int _pollIntervalSeconds;
    [ObservableProperty] private int _timeoutMinutes;

    // Entered but not yet persisted. Blank = keep whatever is already stored.
    [ObservableProperty] private string _newApiKey = "";
    [ObservableProperty] private string _newClientSecret = "";

    [ObservableProperty] private string _accountText = "";
    [ObservableProperty] private bool _isSigningIn;
    [ObservableProperty] private bool _isTesting;
    [ObservableProperty] private string _testResult = "";

    public bool IsVertex => Backend == ApiBackend.VertexAi;
    public bool IsFlow => Backend == ApiBackend.GoogleFlow;
    public bool ShowApiKey => Backend == ApiBackend.GeminiApi;
    public bool ShowOAuth => IsVertex && AuthMode == AuthMode.OAuth;
    public bool ShowServiceAccount => IsVertex && AuthMode == AuthMode.ServiceAccount;
    public bool HasStoredApiKey => _secrets.Has(SecretKeys.ApiKey);
    public bool HasStoredClientSecret => _secrets.Has(SecretKeys.OAuthClientSecret);

    partial void OnBackendChanged(ApiBackend value)
    {
        // Swap the model ID only if it is still one of the stock defaults for the other backend.
        if (KnownModels.All.Contains(ModelId)) ModelId = KnownModels.DefaultFor(value);
        RefreshAvailableAuthModes();
        OnPropertyChanged(nameof(IsFlow));
        OnPropertyChanged(nameof(ShowOAuth));
        OnPropertyChanged(nameof(ShowServiceAccount));
    }

    partial void OnAuthModeChanged(AuthMode value) => RefreshAccountText();

    private void RefreshAvailableAuthModes()
    {
        AvailableAuthModes = Backend switch
        {
            ApiBackend.GeminiApi => new[] { AuthMode.ApiKey },
            ApiBackend.GoogleFlow => new[] { AuthMode.FlowSession },
            _ => new[] { AuthMode.OAuth, AuthMode.ServiceAccount },
        };
        if (!AvailableAuthModes.Contains(AuthMode)) AuthMode = AvailableAuthModes[0];
    }

    private void RefreshAccountText()
    {
        // _auth reads the persisted AuthMode, so only trust it for the persisted mode.
        var email = _settings.Current.AuthMode == AuthMode ? _auth.AccountEmail : null;
        AccountText = AuthMode switch
        {
            AuthMode.OAuth => _secrets.Has(SecretKeys.OAuthRefreshToken) ? $"Signed in as {email ?? "your Google account"}" : "Not signed in",
            AuthMode.ServiceAccount => _secrets.Has(SecretKeys.ServiceAccountJson) ? $"Key imported ({ReadServiceAccountEmail() ?? "service account"})" : "No key imported",
            AuthMode.FlowSession => _flow.HasSession ? $"Flow session saved ({_flow.CookieCount} cookies)" : "Not signed in to Flow",
            _ => "",
        };
        OnPropertyChanged(nameof(HasStoredApiKey));
        OnPropertyChanged(nameof(HasStoredClientSecret));
    }

    [RelayCommand]
    private void SignInFlow()
    {
        if (_dialogs.ShowFlowLogin()) _auth.InvalidateCache();
        RefreshAccountText();
    }

    [RelayCommand]
    private void SignOutFlow()
    {
        _flow.Clear();
        RefreshAccountText();
    }

    private string? ReadServiceAccountEmail()
    {
        try
        {
            return _secrets.Get(SecretKeys.ServiceAccountJson) is { } j
                ? (string?)System.Text.Json.Nodes.JsonNode.Parse(j)?["client_email"] : null;
        }
        catch { return null; }
    }

    [RelayCommand]
    private async Task SignInAsync()
    {
        PersistOAuthCredentials();
        IsSigningIn = true;
        try
        {
            var email = await _auth.SignInAsync(CancellationToken.None);
            AccountText = $"Signed in as {email ?? "your Google account"}";
        }
        catch (VeoApiException ex) { _dialogs.ShowError(ex.Message); }
        catch (Exception ex) { _dialogs.ShowError($"Sign-in failed: {ex.Message}"); }
        finally { IsSigningIn = false; }
    }

    [RelayCommand]
    private void SignOut()
    {
        _auth.SignOut();
        RefreshAccountText();
    }

    [RelayCommand]
    private void ImportServiceAccount()
    {
        if (_dialogs.PickFile("Select service-account key (JSON)", "JSON (*.json)|*.json") is not { } path) return;
        try
        {
            var json = File.ReadAllText(path);
            if (ServiceAccountTokenProvider.Validate(json) is { } error) { _dialogs.ShowError(error); return; }
            _secrets.Set(SecretKeys.ServiceAccountJson, json);
            _auth.InvalidateCache();
            RefreshAccountText();
            _dialogs.ShowInfo("Key imported and encrypted with Windows DPAPI. You may delete the original JSON file.");
        }
        catch (IOException ex) { _dialogs.ShowError(ex.Message); }
    }

    private void PersistOAuthCredentials()
    {
        _settings.Current.OAuthClientId = OAuthClientId.Trim();
        _settings.Save();
        if (!string.IsNullOrWhiteSpace(NewClientSecret))
        {
            _secrets.Set(SecretKeys.OAuthClientSecret, NewClientSecret.Trim());
            NewClientSecret = "";
        }
        OnPropertyChanged(nameof(HasStoredClientSecret));
    }

    private void Persist()
    {
        // Keep backend and model family consistent (e.g. Veo IDs don't exist on the Gemini API any more).
        var model = ModelId.Trim();
        if (Backend == ApiBackend.GeminiApi && !KnownModels.IsOmni(model)) model = KnownModels.GeminiApiDefault;
        else if (Backend == ApiBackend.VertexAi && KnownModels.IsOmni(model)) model = KnownModels.VertexDefault;
        ModelId = model;

        var s = _settings.Current;
        s.Backend = Backend;
        s.AuthMode = AuthMode;
        s.ModelId = model;
        s.ProjectId = ProjectId.Trim();
        s.Location = Location.Trim();
        s.OAuthClientId = OAuthClientId.Trim();
        s.PollIntervalSeconds = Math.Clamp(PollIntervalSeconds, 2, 60);
        s.TimeoutMinutes = Math.Clamp(TimeoutMinutes, 1, 60);
        _settings.Save();

        if (!string.IsNullOrWhiteSpace(NewApiKey)) _secrets.Set(SecretKeys.ApiKey, NewApiKey.Trim());
        if (!string.IsNullOrWhiteSpace(NewClientSecret)) _secrets.Set(SecretKeys.OAuthClientSecret, NewClientSecret.Trim());
        NewApiKey = "";
        NewClientSecret = "";

        _auth.InvalidateCache();
        OnPropertyChanged(nameof(HasStoredApiKey));
        OnPropertyChanged(nameof(HasStoredClientSecret));
    }

    [RelayCommand]
    private void Save()
    {
        Persist();
        RequestClose?.Invoke(true);
    }

    /// <summary>Saves what is entered, then verifies it against Google so problems show up before the first generation.</summary>
    [RelayCommand]
    private async Task TestConnectionAsync()
    {
        Persist();
        IsTesting = true;
        TestResult = "Testing…";
        try { TestResult = await _veo.TestConnectionAsync(CancellationToken.None); }
        finally { IsTesting = false; }
    }

    [RelayCommand]
    private void OpenApiKeyPage() =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://aistudio.google.com/apikey") { UseShellExecute = true });

    [RelayCommand]
    private void Cancel() => RequestClose?.Invoke(false);
}
