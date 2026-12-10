using KoAkademyDesktop.Core.Branding;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Auth;
using KoAkademyDesktop.Services.Theming;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.System;
using Windows.UI;

namespace KoAkademyDesktop.Views.Auth;

public sealed partial class SignInView : UserControl
{
    private readonly ServerProfileService _profileService;
    private readonly AuthSessionService _authService;
    private readonly KoAkademyApiClient _apiClient;
    private readonly AppBrandingService _brandingService;

    private ServerProfile? _selectedServer;
    private MfaChallengeData? _activeChallenge;
    private string _selectedMfaMode = "authenticator";
    private CancellationTokenSource? _socialCts;
    private bool _isBusy;

    public SignInView()
    {
        InitializeComponent();

        _profileService = App.Services.GetRequiredService<ServerProfileService>();
        _authService = App.Services.GetRequiredService<AuthSessionService>();
        _apiClient = App.Services.GetRequiredService<KoAkademyApiClient>();
        _brandingService = App.Services.GetRequiredService<AppBrandingService>();

        Loaded += SignInView_Loaded;
        Unloaded += SignInView_Unloaded;
    }

    private async void SignInView_Loaded(object sender, RoutedEventArgs e)
    {
        _brandingService.BrandingChanged -= BrandingService_BrandingChanged;
        _brandingService.BrandingChanged += BrandingService_BrandingChanged;
        _profileService.ProfilesChanged -= ProfileService_ProfilesChanged;
        _profileService.ProfilesChanged += ProfileService_ProfilesChanged;

        KeepSignedInCheckBox.IsChecked = _profileService.Preferences.KeepSessionSignedIn;
        ApplyBrandingToSignIn();
        LoadServerMenu();
        var pendingNotice = _authService.ConsumeSignOutNotice();
        if (!string.IsNullOrWhiteSpace(pendingNotice))
        {
            ShowBanner(pendingNotice, InfoBarSeverity.Warning);
        }
        await ProbeSelectedServerAsync();
    }

    private void SignInView_Unloaded(object sender, RoutedEventArgs e)
    {
        _brandingService.BrandingChanged -= BrandingService_BrandingChanged;
        _profileService.ProfilesChanged -= ProfileService_ProfilesChanged;
    }

    private void BrandingService_BrandingChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(ApplyBrandingToSignIn);
    }

    private void ProfileService_ProfilesChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            LoadServerMenu();
            ApplyBrandingToSignIn();
        });
    }

    public void RefreshServerState()
    {
        _activeChallenge = null;
        _socialCts?.Cancel();
        MfaPanel.Visibility = Visibility.Collapsed;
        SocialWaitingPanel.Visibility = Visibility.Collapsed;
        CredentialsPanel.Visibility = Visibility.Visible;
        PasswordInput.Password = string.Empty;
        MfaCodeTextBox.Text = string.Empty;
        KeepSignedInCheckBox.IsChecked = _profileService.Preferences.KeepSessionSignedIn;
        HideBanner();
        SetBusy(false);

        var pendingNotice = _authService.ConsumeSignOutNotice();
        if (!string.IsNullOrWhiteSpace(pendingNotice))
        {
            ShowBanner(pendingNotice, InfoBarSeverity.Warning);
        }

        ApplyBrandingToSignIn();
        LoadServerMenu();
        _ = ProbeSelectedServerAsync();
    }

    private void ApplyBrandingToSignIn()
    {
        var appName = _brandingService.CurrentAppName;
        if (_activeChallenge is null)
        {
            FormHeading.Text = appName;
            FormSubheading.Text = BrandConfig.IsWhiteLabelBuild && !string.IsNullOrWhiteSpace(BrandConfig.Tagline)
                ? BrandConfig.Tagline
                : "Sign in to Administration";
        }

        if (_brandingService.HasCustomIcon && !string.IsNullOrWhiteSpace(_brandingService.CurrentIconPngPath))
        {
            try
            {
                var bitmap = new BitmapImage
                {
                    CreateOptions = BitmapCreateOptions.IgnoreImageCache,
                    UriSource = new Uri(_brandingService.CurrentIconPngPath),
                };
                BrandLogoImage.Source = bitmap;
                BrandLogoContainer.Visibility = Visibility.Visible;
                BrandFallbackBadge.Visibility = Visibility.Collapsed;
                return;
            }
            catch
            {
                // Fall back to initial badge if image fails to load.
            }
        }

        BrandLogoImage.Source = null;
        BrandLogoContainer.Visibility = Visibility.Collapsed;
        BrandFallbackBadge.Visibility = Visibility.Visible;
        BrandFallbackGlyph.Text = _brandingService.CurrentBrandInitial;
    }

    private void LoadServerMenu()
    {
        var profiles = _profileService.Profiles;
        _selectedServer = _profileService.GetActiveProfile();

        var displayLabel = _selectedServer.EffectiveAppName != AppBrandingService.DefaultAppName
            ? _selectedServer.EffectiveAppName
            : _selectedServer.Name;

        ServerStatusLabel.Text = displayLabel;
        LockedServerLabel.Text = displayLabel;

        if (!string.IsNullOrWhiteSpace(_selectedServer.LastEmail) && string.IsNullOrWhiteSpace(EmailTextBox.Text))
        {
            EmailTextBox.Text = _selectedServer.LastEmail;
        }

        if (_profileService.IsDefaultServerLocked)
        {
            ServerPickerButton.Visibility = Visibility.Collapsed;
            LockedServerIndicator.Visibility = Visibility.Visible;
            var lockTip = _profileService.IsCompileTimeLocked
                ? $"Connected to {_selectedServer.EffectiveAppName} ({_selectedServer.BaseUrl})."
                : $"Default server is locked ({_selectedServer.BaseUrl}). Change it in Application Settings.";
            ToolTipService.SetToolTip(LockedServerIndicator, lockTip);
            return;
        }

        ServerPickerButton.Visibility = Visibility.Visible;
        LockedServerIndicator.Visibility = Visibility.Collapsed;

        ServerPickerFlyout.Items.Clear();
        foreach (var profile in profiles)
        {
            var profileDisplayName = profile.EffectiveAppName != AppBrandingService.DefaultAppName
                ? profile.EffectiveAppName
                : profile.Name;
            var item = new ToggleMenuFlyoutItem
            {
                Text = $"{profileDisplayName} ({profile.BaseUrl})",
                IsChecked = profile.Id == _selectedServer.Id,
            };
            item.Click += async (_, _) =>
            {
                _selectedServer = profile;
                _profileService.SetActiveProfile(profile.Id);
                if (!string.IsNullOrWhiteSpace(profile.LastEmail))
                {
                    EmailTextBox.Text = profile.LastEmail;
                }

                LoadServerMenu();
                ApplyBrandingToSignIn();
                await ProbeSelectedServerAsync(forceRefreshIcon: false, syncDisplayName: false);
            };
            ServerPickerFlyout.Items.Add(item);
        }

        ServerPickerFlyout.Items.Add(new MenuFlyoutSeparator());

        var lockDefaultItem = new MenuFlyoutItem
        {
            Text = "Set Current as Default Server",
            Icon = new FontIcon { Glyph = "\uE72E" },
        };
        lockDefaultItem.Click += async (_, _) =>
        {
            if (_selectedServer is null)
            {
                return;
            }

            _profileService.SetDefaultServer(_selectedServer.Id, lockSelection: true);
            LoadServerMenu();
            await ProbeSelectedServerAsync(forceRefreshIcon: false, syncDisplayName: false);
            ShowBanner(
                $"{_selectedServer.EffectiveAppName} is now your default server. You can change it anytime in Application Settings.",
                InfoBarSeverity.Informational);
        };
        ServerPickerFlyout.Items.Add(lockDefaultItem);

        var addItem = new MenuFlyoutItem { Text = "Add Server..." };
        addItem.Click += async (_, _) => await ShowAddServerDialogAsync();
        ServerPickerFlyout.Items.Add(addItem);

        var testItem = new MenuFlyoutItem { Text = "Refresh Server Icon & Name" };
        testItem.Click += async (_, _) => await ProbeSelectedServerAsync(forceRefreshIcon: true, syncDisplayName: true);
        ServerPickerFlyout.Items.Add(testItem);
    }

    private async Task ProbeSelectedServerAsync(bool forceRefreshIcon = false, bool syncDisplayName = false)
    {
        if (_selectedServer is null)
        {
            return;
        }

        var server = _selectedServer;
        var probingBrush = new SolidColorBrush(Color.FromArgb(255, 245, 158, 11));
        ServerStatusDot.Fill = probingBrush;
        LockedServerStatusDot.Fill = probingBrush;

        var probeTask = _apiClient.ProbeServerAsync(server.BaseUrl);
        var socialTask = _apiClient.GetSocialProvidersAsync(server.BaseUrl);

        await Task.WhenAll(probeTask, socialTask);

        if (_selectedServer?.Id != server.Id)
        {
            return;
        }

        var probe = probeTask.Result;
        if (probe.IsReachable)
        {
            var connectedBrush = new SolidColorBrush(Color.FromArgb(255, 16, 185, 129));
            ServerStatusDot.Fill = connectedBrush;
            LockedServerStatusDot.Fill = connectedBrush;

            var sync = await _brandingService.SyncServerBrandingAsync(
                server,
                existingProbe: probe,
                forceRefreshIcon: forceRefreshIcon,
                syncDisplayName: syncDisplayName);

            if (_selectedServer?.Id == server.Id)
            {
                _selectedServer = _profileService.GetActiveProfile();
                var label = sync.AppName;
                ToolTipService.SetToolTip(ServerPickerButton, $"Connected to {label} ({server.BaseUrl})");
                ToolTipService.SetToolTip(
                    LockedServerIndicator,
                    $"Default server locked: {label} ({server.BaseUrl}). Change it in Application Settings.");
            }
        }
        else
        {
            var unreachableBrush = new SolidColorBrush(Color.FromArgb(255, 161, 161, 170));
            ServerStatusDot.Fill = unreachableBrush;
            LockedServerStatusDot.Fill = unreachableBrush;
            ToolTipService.SetToolTip(ServerPickerButton, $"Server unreachable ({server.BaseUrl})");
            ToolTipService.SetToolTip(
                LockedServerIndicator,
                $"Default server unreachable ({server.BaseUrl}). Change it in Application Settings.");
        }

        RenderSocialProviders(socialTask.Result);
    }

    private void RenderSocialProviders(IReadOnlyList<SocialProviderOptionDto> providers)
    {
        SocialProvidersPanel.Children.Clear();

        if (providers.Count == 0)
        {
            SocialLoginSection.Visibility = Visibility.Collapsed;
            return;
        }

        foreach (var provider in providers)
        {
            var button = new Button
            {
                Height = 36,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                CornerRadius = new CornerRadius(6),
            };
            AutomationProperties.SetName(button, $"Continue with {provider.Label}");

            var content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            content.Children.Add(new FontIcon
            {
                FontSize = 13,
                Glyph = GetProviderGlyph(provider.Key),
            });
            content.Children.Add(new TextBlock
            {
                Text = $"Continue with {provider.Label}",
                FontSize = 13,
            });
            button.Content = content;

            var key = provider.Key;
            var label = provider.Label;
            button.Click += async (_, _) => await ExecuteSocialSignInAsync(key, label);

            SocialProvidersPanel.Children.Add(button);
        }

        SocialLoginSection.Visibility = Visibility.Visible;
    }

    private static string GetProviderGlyph(string providerKey) =>
        providerKey.ToLowerInvariant() switch
        {
            "google" => "\uE774",
            "github" => "\uE943",
            "linkedin" => "\uE71B",
            "facebook" => "\uE77B",
            _ => "\uE8A7",
        };

    private async Task ExecuteSocialSignInAsync(string providerKey, string providerLabel)
    {
        if (_isBusy || _selectedServer is null)
        {
            return;
        }

        _isBusy = true;
        HideBanner();
        CredentialsPanel.Visibility = Visibility.Collapsed;
        SocialWaitingPanel.Visibility = Visibility.Visible;
        SocialWaitingLabel.Text = $"Waiting for {providerLabel} in your browser...";

        _socialCts?.Cancel();
        _socialCts?.Dispose();
        _socialCts = new CancellationTokenSource();

        var outcome = await _authService.SignInWithSocialAsync(
            _selectedServer,
            providerKey,
            rememberSession: KeepSignedInCheckBox.IsChecked != false,
            ct: _socialCts.Token);

        SocialWaitingPanel.Visibility = Visibility.Collapsed;
        _isBusy = false;

        // Bring desktop window back into focus after returning from browser
        App.MainWindowInstance?.Activate();

        if (outcome.RequiresMfa && outcome.Challenge is not null)
        {
            EnterMfaStep(outcome.Challenge, outcome.Message);
            return;
        }

        if (!outcome.IsAuthenticated)
        {
            CredentialsPanel.Visibility = Visibility.Visible;
            if (!string.Equals(outcome.ErrorCode, "CANCELLED", StringComparison.OrdinalIgnoreCase))
            {
                ShowBanner(outcome.Message ?? $"Could not sign in with {providerLabel}.", InfoBarSeverity.Error);
            }
        }
    }

    private void CancelSocialButton_Click(object sender, RoutedEventArgs e)
    {
        _socialCts?.Cancel();
    }

    private async Task ShowAddServerDialogAsync()
    {
        var urlBox = new TextBox
        {
            Header = "Server URL",
            PlaceholderText = "https://campus.koakademy.edu",
        };
        var nameBox = new TextBox
        {
            Header = "Display Name (Optional)",
            PlaceholderText = "Auto-detected from server",
        };
        var setDefaultCheckBox = new CheckBox
        {
            Content = "Set as default server (can only be changed in Settings)",
            IsChecked = true,
        };
        var hintText = new TextBlock
        {
            Text = "The server's institution name and icon will be fetched automatically and applied as this application's name and icon.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.72,
        };

        var content = new StackPanel { Spacing = 12, Width = 360 };
        content.Children.Add(urlBox);
        content.Children.Add(nameBox);
        content.Children.Add(setDefaultCheckBox);
        content.Children.Add(hintText);

        var dialog = new ContentDialog
        {
            Title = "Add Institution Server",
            Content = content,
            PrimaryButtonText = "Save & Connect",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(urlBox.Text))
        {
            var normalizedUrl = ServerProfileService.NormalizeBaseUrl(urlBox.Text);
            var customName = nameBox.Text.Trim();
            var fallbackName = !string.IsNullOrWhiteSpace(customName)
                ? customName
                : (Uri.TryCreate(normalizedUrl, UriKind.Absolute, out var uri) ? uri.Host : BrandConfig.AppName);

            var profile = new ServerProfile
            {
                Name = fallbackName,
                BaseUrl = normalizedUrl,
            };

            var saved = _profileService.UpsertProfile(profile);
            var lockAsDefault = setDefaultCheckBox.IsChecked == true;
            if (lockAsDefault)
            {
                _profileService.SetDefaultServer(saved.Id, lockSelection: true);
            }
            else
            {
                _profileService.SetActiveProfile(saved.Id);
            }

            LoadServerMenu();
            ApplyBrandingToSignIn();
            await ProbeSelectedServerAsync(forceRefreshIcon: true, syncDisplayName: string.IsNullOrWhiteSpace(customName));

            if (lockAsDefault)
            {
                ShowBanner(
                    $"Default server set to {_brandingService.CurrentAppName}. To switch servers later, open Application Settings.",
                    InfoBarSeverity.Informational);
            }
        }
    }

    private async void SignInButton_Click(object sender, RoutedEventArgs e)
    {
        await ExecuteSignInAsync();
    }

    private async void CredentialInput_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            await ExecuteSignInAsync();
        }
    }

    private async Task ExecuteSignInAsync()
    {
        if (_isBusy || _selectedServer is null)
        {
            return;
        }

        var email = EmailTextBox.Text.Trim();
        var password = PasswordInput.Password;

        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(password))
        {
            ShowBanner("Enter your email and password to sign in.", InfoBarSeverity.Warning);
            return;
        }

        SetBusy(true);
        HideBanner();

        var outcome = await _authService.SignInAsync(
            _selectedServer,
            email,
            password,
            rememberSession: KeepSignedInCheckBox.IsChecked != false);

        SetBusy(false);

        if (outcome.RequiresMfa && outcome.Challenge is not null)
        {
            EnterMfaStep(outcome.Challenge, outcome.Message);
            return;
        }

        if (!outcome.IsAuthenticated)
        {
            ShowBanner(outcome.Message ?? "Unable to sign in. Check your credentials.", InfoBarSeverity.Error);
        }
    }

    private void EnterMfaStep(MfaChallengeData challenge, string? message)
    {
        _activeChallenge = challenge;
        CredentialsPanel.Visibility = Visibility.Collapsed;
        SocialWaitingPanel.Visibility = Visibility.Collapsed;
        MfaPanel.Visibility = Visibility.Visible;

        FormHeading.Text = "Verification";
        FormSubheading.Text = "Two-factor authentication";

        var hasAuthApp = challenge.Methods.Contains("authenticator", StringComparer.OrdinalIgnoreCase);
        var hasEmail = challenge.Methods.Contains("email", StringComparer.OrdinalIgnoreCase);
        var hasRecovery = challenge.Methods.Contains("recovery_code", StringComparer.OrdinalIgnoreCase);

        _selectedMfaMode = hasAuthApp ? "authenticator" : (hasEmail ? "email" : "recovery_code");

        BuildMfaMethodTabs(hasAuthApp, hasEmail, hasRecovery);
        ApplyMfaModeUi(challenge);

        if (!string.IsNullOrWhiteSpace(message))
        {
            ShowBanner(message, InfoBarSeverity.Informational);
        }

        MfaCodeTextBox.Text = string.Empty;
        MfaCodeTextBox.Focus(FocusState.Programmatic);
    }

    private void BuildMfaMethodTabs(bool hasAuthApp, bool hasEmail, bool hasRecovery)
    {
        MfaMethodTabsPanel.Children.Clear();
        var options = new List<(string Mode, string Label)>();
        if (hasAuthApp)
        {
            options.Add(("authenticator", "Authenticator"));
        }

        if (hasEmail)
        {
            options.Add(("email", "Email Code"));
        }

        if (hasRecovery)
        {
            options.Add(("recovery_code", "Recovery"));
        }

        if (options.Count <= 1)
        {
            MfaMethodTabsPanel.Visibility = Visibility.Collapsed;
            return;
        }

        foreach (var (mode, label) in options)
        {
            var isSelected = mode == _selectedMfaMode;
            var btn = new Button
            {
                Content = label,
                Padding = new Thickness(10, 5, 10, 5),
                FontSize = 12,
                CornerRadius = new CornerRadius(6),
                Style = isSelected ? (Style)Application.Current.Resources["AccentButtonStyle"] : null,
            };
            btn.Click += (_, _) =>
            {
                _selectedMfaMode = mode;
                BuildMfaMethodTabs(hasAuthApp, hasEmail, hasRecovery);
                if (_activeChallenge is not null)
                {
                    ApplyMfaModeUi(_activeChallenge);
                }
            };
            MfaMethodTabsPanel.Children.Add(btn);
        }

        MfaMethodTabsPanel.Visibility = Visibility.Visible;
    }

    private void ApplyMfaModeUi(MfaChallengeData challenge)
    {
        if (_selectedMfaMode == "recovery_code")
        {
            MfaCodeTextBox.Header = "Recovery Code";
            MfaCodeTextBox.PlaceholderText = "xxxx-xxxx-xxxx";
            MfaMethodDescription.Text = "Enter one of your saved single-use recovery codes.";
            SendEmailCodeButton.Visibility = Visibility.Collapsed;
        }
        else if (_selectedMfaMode == "email")
        {
            MfaCodeTextBox.Header = "Email Verification Code";
            MfaCodeTextBox.PlaceholderText = "000000";
            MfaMethodDescription.Text = challenge.EmailCodeSent
                ? "Enter the 6-digit code sent to your email."
                : "Click Send code to receive a 6-digit code by email.";
            SendEmailCodeButton.Content = challenge.EmailCodeSent ? "Resend code" : "Send code";
            SendEmailCodeButton.Visibility = Visibility.Visible;
        }
        else
        {
            MfaCodeTextBox.Header = "Authenticator Code";
            MfaCodeTextBox.PlaceholderText = "000000";
            MfaMethodDescription.Text = "Enter the 6-digit code from your authenticator app.";
            SendEmailCodeButton.Visibility = Visibility.Collapsed;
        }
    }

    private async void VerifyMfaButton_Click(object sender, RoutedEventArgs e)
    {
        await ExecuteVerifyMfaAsync();
    }

    private async void MfaInput_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            await ExecuteVerifyMfaAsync();
        }
    }

    private async Task ExecuteVerifyMfaAsync()
    {
        if (_isBusy || _selectedServer is null || _activeChallenge is null)
        {
            return;
        }

        var input = MfaCodeTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(input))
        {
            ShowBanner("Enter your verification code.", InfoBarSeverity.Warning);
            return;
        }

        SetBusy(true);
        HideBanner();

        var isRecovery = _selectedMfaMode == "recovery_code";
        var outcome = await _authService.CompleteMfaChallengeAsync(
            _selectedServer,
            string.IsNullOrWhiteSpace(EmailTextBox.Text) ? null : EmailTextBox.Text.Trim(),
            _activeChallenge.ChallengeId,
            code: isRecovery ? null : input,
            recoveryCode: isRecovery ? input : null,
            rememberSession: KeepSignedInCheckBox.IsChecked != false);

        SetBusy(false);

        if (!outcome.IsAuthenticated)
        {
            ShowBanner(outcome.Message ?? "Invalid or expired verification code.", InfoBarSeverity.Error);
        }
    }

    private async void SendEmailCodeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _selectedServer is null || _activeChallenge is null)
        {
            return;
        }

        SendEmailCodeButton.IsEnabled = false;
        var result = await _authService.SendEmailCodeAsync(_selectedServer, _activeChallenge.ChallengeId);
        SendEmailCodeButton.IsEnabled = true;

        if (result.IsSuccess)
        {
            ShowBanner("Verification code sent to your email.", InfoBarSeverity.Success);
            SendEmailCodeButton.Content = "Resend code";
        }
        else
        {
            ShowBanner(result.ErrorMessage ?? "Could not send code.", InfoBarSeverity.Error);
        }
    }

    private void BackToLoginButton_Click(object sender, RoutedEventArgs e)
    {
        _activeChallenge = null;
        MfaPanel.Visibility = Visibility.Collapsed;
        CredentialsPanel.Visibility = Visibility.Visible;
        FormHeading.Text = _brandingService.CurrentAppName;
        FormSubheading.Text = "Sign in to Administration";
        HideBanner();
    }

    private void PreviewWorkspaceButton_Click(object sender, RoutedEventArgs e)
    {
        _authService.EnterOfflinePreview();
    }

    private void SetBusy(bool busy)
    {
        _isBusy = busy;
        SignInButton.IsEnabled = !busy;
        VerifyMfaButton.IsEnabled = !busy;
        PreviewWorkspaceButton.IsEnabled = !busy;
        SignInSpinner.IsActive = busy;
        SignInSpinner.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        SignInButtonLabel.Text = busy ? "Signing in..." : "Sign In";
        MfaSpinner.IsActive = busy;
        MfaSpinner.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowBanner(string message, InfoBarSeverity severity)
    {
        AuthInfoBar.Severity = severity;
        AuthInfoBar.Message = message;
        AuthInfoBar.IsOpen = true;
    }

    private void HideBanner()
    {
        AuthInfoBar.IsOpen = false;
    }
}
