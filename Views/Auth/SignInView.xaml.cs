using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Auth;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI;

namespace KoAkademyDesktop.Views.Auth;

public sealed partial class SignInView : UserControl
{
    private readonly ServerProfileService _profileService;
    private readonly AuthSessionService _authService;
    private readonly KoAkademyApiClient _apiClient;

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

        Loaded += SignInView_Loaded;
    }

    private async void SignInView_Loaded(object sender, RoutedEventArgs e)
    {
        LoadServerMenu();
        await ProbeSelectedServerAsync();
    }

    private void LoadServerMenu()
    {
        var profiles = _profileService.Profiles;
        _selectedServer = _profileService.GetActiveProfile();

        ServerStatusLabel.Text = _selectedServer.Name;
        if (!string.IsNullOrWhiteSpace(_selectedServer.LastEmail) && string.IsNullOrWhiteSpace(EmailTextBox.Text))
        {
            EmailTextBox.Text = _selectedServer.LastEmail;
        }

        ServerPickerFlyout.Items.Clear();
        foreach (var profile in profiles)
        {
            var item = new ToggleMenuFlyoutItem
            {
                Text = $"{profile.Name} ({profile.BaseUrl})",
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
                await ProbeSelectedServerAsync();
            };
            ServerPickerFlyout.Items.Add(item);
        }

        ServerPickerFlyout.Items.Add(new MenuFlyoutSeparator());

        var addItem = new MenuFlyoutItem { Text = "Add Server..." };
        addItem.Click += async (_, _) => await ShowAddServerDialogAsync();
        ServerPickerFlyout.Items.Add(addItem);

        var testItem = new MenuFlyoutItem { Text = "Test Connection" };
        testItem.Click += async (_, _) => await ProbeSelectedServerAsync();
        ServerPickerFlyout.Items.Add(testItem);
    }

    private async Task ProbeSelectedServerAsync()
    {
        if (_selectedServer is null)
        {
            return;
        }

        var server = _selectedServer;
        ServerStatusDot.Fill = new SolidColorBrush(Color.FromArgb(255, 245, 158, 11));
        ServerStatusLabel.Text = server.Name;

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
            ServerStatusDot.Fill = new SolidColorBrush(Color.FromArgb(255, 16, 185, 129));
            ToolTipService.SetToolTip(ServerPickerButton, $"Connected to {probe.InstitutionName} ({server.BaseUrl})");
        }
        else
        {
            ServerStatusDot.Fill = new SolidColorBrush(Color.FromArgb(255, 161, 161, 170));
            ToolTipService.SetToolTip(ServerPickerButton, $"Server unreachable ({server.BaseUrl})");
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
            rememberSession: true,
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
        var nameBox = new TextBox
        {
            Header = "Server Name",
            PlaceholderText = "e.g. Main Campus",
        };
        var urlBox = new TextBox
        {
            Header = "Server URL",
            PlaceholderText = "https://campus.koakademy.edu",
        };

        var content = new StackPanel { Spacing = 12, Width = 340 };
        content.Children.Add(nameBox);
        content.Children.Add(urlBox);

        var dialog = new ContentDialog
        {
            Title = "Add Institution Server",
            Content = content,
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(urlBox.Text))
        {
            var profile = new ServerProfile
            {
                Name = string.IsNullOrWhiteSpace(nameBox.Text) ? "KoAkademy" : nameBox.Text.Trim(),
                BaseUrl = urlBox.Text.Trim(),
            };

            var saved = _profileService.UpsertProfile(profile);
            _profileService.SetActiveProfile(saved.Id);
            LoadServerMenu();
            await ProbeSelectedServerAsync();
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
            rememberSession: true);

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
            rememberSession: true);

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
        FormHeading.Text = "KoAkademy";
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
