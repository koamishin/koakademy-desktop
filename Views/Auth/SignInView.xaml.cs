using KoAkademyDesktop.Core.Branding;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Auth;
using KoAkademyDesktop.Services.Theming;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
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
    private DispatcherTimer? _emailCooldownTimer;
    private int _emailCooldownSeconds;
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
        AnimateElementEntrance(SignInCard, CardEntranceTransform, offsetY: 14, durationMs: 240);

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
        StopEmailCooldown();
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
        StopEmailCooldown();
        MfaPanel.Visibility = Visibility.Collapsed;
        MfaHeroTile.Visibility = Visibility.Collapsed;
        SocialWaitingPanel.Visibility = Visibility.Collapsed;
        CredentialsPanel.Visibility = Visibility.Visible;
        PasswordInput.Password = string.Empty;
        MfaCodeTextBox.Text = string.Empty;
        MfaOtpInput.Clear();
        MfaOtpProgressText.Text = "0 / 6 digits";
        KeepSignedInCheckBox.IsChecked = _profileService.Preferences.KeepSessionSignedIn;
        UpdateTopStepBadge("TLS Encrypted", "\uEA18", "KoSuccessSoftBrush", "KoSuccessBrush");
        HideBanner();
        SetBusy(false);

        var pendingNotice = _authService.ConsumeSignOutNotice();
        if (!string.IsNullOrWhiteSpace(pendingNotice))
        {
            ShowBanner(pendingNotice, InfoBarSeverity.Warning);
        }

        ApplyBrandingToSignIn();
        LoadServerMenu();
        AnimateElementEntrance(CredentialsPanel, CredentialsTransform, offsetY: 10, durationMs: 190);
        _ = ProbeSelectedServerAsync();
    }

    private void ApplyBrandingToSignIn()
    {
        var appName = _brandingService.CurrentAppName;
        if (_activeChallenge is null)
        {
            MfaHeroTile.Visibility = Visibility.Collapsed;
            FormHeading.Text = appName;
            FormSubheading.Text = BrandConfig.IsWhiteLabelBuild && !string.IsNullOrWhiteSpace(BrandConfig.Tagline)
                ? BrandConfig.Tagline
                : "Sign in to Administration Workspace";
        }
        else
        {
            BrandLogoContainer.Visibility = Visibility.Collapsed;
            BrandFallbackBadge.Visibility = Visibility.Collapsed;
            MfaHeroTile.Visibility = Visibility.Visible;
            return;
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

        var lockDefaultItem = SemanticIconHelper.CreateMenuItem(
            "Set Current as Default Server",
            "\uE72E",
            SemanticIconTone.Amber);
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

        var addItem = SemanticIconHelper.CreateMenuItem("Add Server...", "\uE710", SemanticIconTone.Emerald);
        addItem.Click += async (_, _) => await ShowAddServerDialogAsync();
        ServerPickerFlyout.Items.Add(addItem);

        var testItem = SemanticIconHelper.CreateMenuItem("Refresh Server Icon & Name", "\uE72C", SemanticIconTone.Cyan);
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
            var diagnostic = probe.ErrorMessage ?? "The server could not be verified.";
            ToolTipService.SetToolTip(ServerPickerButton, $"{diagnostic} ({server.BaseUrl})");
            ToolTipService.SetToolTip(
                LockedServerIndicator,
                $"{diagnostic} ({server.BaseUrl}) Change it in Application Settings.");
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
            var (glyph, tone) = GetProviderVisual(provider.Key);
            var button = new Button
            {
                Height = 38,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                CornerRadius = new CornerRadius(7),
            };
            AutomationProperties.SetName(button, $"Continue with {provider.Label}");

            var content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            content.Children.Add(SemanticIconHelper.CreateIcon(glyph, tone, 13.5));
            content.Children.Add(new TextBlock
            {
                Text = $"Continue with {provider.Label}",
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
            });
            button.Content = content;

            var key = provider.Key;
            var label = provider.Label;
            button.Click += async (_, _) => await ExecuteSocialSignInAsync(key, label);

            SocialProvidersPanel.Children.Add(button);
        }

        SocialLoginSection.Visibility = Visibility.Visible;
    }

    private static (string Glyph, SemanticIconTone Tone) GetProviderVisual(string providerKey) =>
        providerKey.ToLowerInvariant() switch
        {
            "google" => ("\uE774", SemanticIconTone.Blue),
            "github" => ("\uE943", SemanticIconTone.Indigo),
            "linkedin" => ("\uE71B", SemanticIconTone.Cyan),
            "facebook" => ("\uE77B", SemanticIconTone.Blue),
            "microsoft" => ("\uE774", SemanticIconTone.Teal),
            _ => ("\uE8A7", SemanticIconTone.Orange),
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
        var (glyph, tone) = GetProviderVisual(providerKey);
        SocialWaitingIcon.Glyph = glyph;
        SemanticIconHelper.ApplyTone(SocialWaitingIcon, tone);
        SocialWaitingLabel.Text = $"Waiting for {providerLabel} in your browser...";
        UpdateTopStepBadge("Browser OAuth", "\uE774", "KoInfoSoftBrush", "KoInfoBrush");
        AnimateElementEntrance(SocialWaitingPanel, SocialWaitingTransform, offsetY: 10, durationMs: 180);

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
            UpdateTopStepBadge("TLS Encrypted", "\uEA18", "KoSuccessSoftBrush", "KoSuccessBrush");
            AnimateElementEntrance(CredentialsPanel, CredentialsTransform, offsetY: 8, durationMs: 180);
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

        BrandLogoContainer.Visibility = Visibility.Collapsed;
        BrandFallbackBadge.Visibility = Visibility.Collapsed;
        MfaHeroTile.Visibility = Visibility.Visible;

        FormHeading.Text = "Two-Factor Verification";
        FormSubheading.Text = !string.IsNullOrWhiteSpace(EmailTextBox.Text)
            ? $"Verifying sign-in for {EmailTextBox.Text.Trim()}"
            : "Confirm your second security factor";
        UpdateTopStepBadge("Step 2 of 2 · MFA", "\uEA18", "KoInfoSoftBrush", "KoInfoBrush");

        var hasAuthApp = challenge.Methods.Contains("authenticator", StringComparer.OrdinalIgnoreCase);
        var hasEmail = challenge.Methods.Contains("email", StringComparer.OrdinalIgnoreCase);
        var hasRecovery = challenge.Methods.Contains("recovery_code", StringComparer.OrdinalIgnoreCase);

        _selectedMfaMode = hasAuthApp ? "authenticator" : (hasEmail ? "email" : "recovery_code");

        BuildMfaMethodTabs(hasAuthApp, hasEmail, hasRecovery);
        ApplyMfaModeUi(challenge);

        if (challenge.EmailCodeSent)
        {
            StartEmailCooldown(30);
        }

        if (!string.IsNullOrWhiteSpace(message))
        {
            ShowBanner(message, InfoBarSeverity.Informational);
        }

        MfaCodeTextBox.Text = string.Empty;
        MfaOtpInput.Clear();
        MfaOtpProgressText.Text = "0 / 6 digits";
        AnimateElementEntrance(MfaPanel, MfaTransform, offsetY: 12, durationMs: 210);

        if (_selectedMfaMode == "recovery_code")
        {
            MfaCodeTextBox.Focus(FocusState.Programmatic);
        }
        else
        {
            MfaOtpInput.FocusFirst();
        }
    }

    private void BuildMfaMethodTabs(bool hasAuthApp, bool hasEmail, bool hasRecovery)
    {
        MfaMethodTabsPanel.Children.Clear();
        MfaMethodTabsPanel.ColumnDefinitions.Clear();

        var options = new List<(string Mode, string Label, string Glyph, SemanticIconTone Tone)>();
        if (hasAuthApp)
        {
            options.Add(("authenticator", "Authenticator", "\uEA18", SemanticIconTone.Indigo));
        }

        if (hasEmail)
        {
            options.Add(("email", "Email Code", "\uE715", SemanticIconTone.Cyan));
        }

        if (hasRecovery)
        {
            options.Add(("recovery_code", "Recovery", "\uE72E", SemanticIconTone.Orange));
        }

        if (options.Count <= 1)
        {
            MfaMethodSwitcherHost.Visibility = Visibility.Collapsed;
            return;
        }

        for (var i = 0; i < options.Count; i++)
        {
            MfaMethodTabsPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var (mode, label, glyph, tone) = options[i];
            var isSelected = mode == _selectedMfaMode;

            var btn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Height = 32,
                Padding = new Thickness(8, 0, 8, 0),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(isSelected ? 1 : 0),
                Background = isSelected
                    ? ThemeBrushHelper.GetBrush(this, "KoSurfaceCardBrush")
                    : new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderBrush = isSelected
                    ? ThemeBrushHelper.GetBrush(this, "KoBrandAccentBrush")
                    : new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                Content = SemanticIconHelper.CreateActionContent(
                    label,
                    glyph,
                    tone,
                    iconSize: 11.5,
                    textSize: 12,
                    fontWeight: isSelected ? FontWeights.SemiBold : FontWeights.Normal,
                    spacing: 5),
            };
            Grid.SetColumn(btn, i);

            var capturedMode = mode;
            btn.Click += (_, _) =>
            {
                _selectedMfaMode = capturedMode;
                BuildMfaMethodTabs(hasAuthApp, hasEmail, hasRecovery);
                if (_activeChallenge is not null)
                {
                    ApplyMfaModeUi(_activeChallenge);
                }
            };
            MfaMethodTabsPanel.Children.Add(btn);
        }

        MfaMethodSwitcherHost.Visibility = Visibility.Visible;
    }

    private void ApplyMfaModeUi(MfaChallengeData challenge)
    {
        MfaOtpInput.SetErrorState(false);

        if (_selectedMfaMode == "recovery_code")
        {
            MfaHeroIcon.Glyph = "\uE72E";
            SemanticIconHelper.ApplyTone(MfaHeroIcon, SemanticIconTone.Orange);
            MfaHeroTile.Background = ThemeBrushHelper.GetBrush(this, "KoWarningSoftBrush");
            MfaHeroTile.BorderBrush = ThemeBrushHelper.GetBrush(this, "KoIconOrangeBrush");

            MfaMethodHintIcon.Glyph = "\uE72E";
            SemanticIconHelper.ApplyTone(MfaMethodHintIcon, SemanticIconTone.Orange);
            MfaMethodDescription.Text = "Enter one of your saved single-use recovery codes (e.g. xxxx-xxxx-xxxx).";

            MfaOtpSection.Visibility = Visibility.Collapsed;
            MfaRecoverySection.Visibility = Visibility.Visible;
            PasteMfaCodeButton.Visibility = Visibility.Collapsed;
            SendEmailCodeButton.Visibility = Visibility.Collapsed;
            MfaCodeTextBox.Focus(FocusState.Programmatic);
        }
        else if (_selectedMfaMode == "email")
        {
            MfaHeroIcon.Glyph = "\uE715";
            SemanticIconHelper.ApplyTone(MfaHeroIcon, SemanticIconTone.Cyan);
            MfaHeroTile.Background = ThemeBrushHelper.GetBrush(this, "KoInfoSoftBrush");
            MfaHeroTile.BorderBrush = ThemeBrushHelper.GetBrush(this, "KoIconCyanBrush");

            MfaMethodHintIcon.Glyph = "\uE715";
            SemanticIconHelper.ApplyTone(MfaMethodHintIcon, SemanticIconTone.Cyan);
            MfaOtpLabel.Text = "Email Verification Code";
            MfaMethodDescription.Text = challenge.EmailCodeSent
                ? "Enter the 6-digit verification code sent to your staff email."
                : "Click Send Email Code below to receive a 6-digit code in your inbox.";

            MfaOtpSection.Visibility = Visibility.Visible;
            MfaRecoverySection.Visibility = Visibility.Collapsed;
            PasteMfaCodeButton.Visibility = Visibility.Visible;
            SendEmailCodeButton.Visibility = Visibility.Visible;
            UpdateEmailCooldownLabel(challenge.EmailCodeSent);
            MfaOtpInput.FocusFirst();
        }
        else
        {
            MfaHeroIcon.Glyph = "\uEA18";
            SemanticIconHelper.ApplyTone(MfaHeroIcon, SemanticIconTone.Indigo);
            MfaHeroTile.Background = ThemeBrushHelper.GetBrush(this, "KoInfoSoftBrush");
            MfaHeroTile.BorderBrush = ThemeBrushHelper.GetBrush(this, "KoIconIndigoBrush");

            MfaMethodHintIcon.Glyph = "\uEA18";
            SemanticIconHelper.ApplyTone(MfaMethodHintIcon, SemanticIconTone.Indigo);
            MfaOtpLabel.Text = "Authenticator App Code";
            MfaMethodDescription.Text = "Open your authenticator app (Google, Microsoft, or 1Password) and enter the 6-digit code.";

            MfaOtpSection.Visibility = Visibility.Visible;
            MfaRecoverySection.Visibility = Visibility.Collapsed;
            PasteMfaCodeButton.Visibility = Visibility.Visible;
            SendEmailCodeButton.Visibility = Visibility.Collapsed;
            MfaOtpInput.FocusFirst();
        }
    }

    private void MfaOtpInput_CodeChanged(object? sender, string code)
    {
        MfaOtpProgressText.Text = $"{code.Length} / 6 digits";
        MfaOtpProgressText.Foreground = ThemeBrushHelper.GetBrush(
            this,
            code.Length == 6 ? "KoSuccessBrush" : "TextFillColorSecondaryBrush");
    }

    private async void MfaOtpInput_CodeCompleted(object? sender, string code)
    {
        if (!_isBusy && _selectedMfaMode != "recovery_code")
        {
            await ExecuteVerifyMfaAsync();
        }
    }

    private async void MfaOtpInput_EnterPressed(object? sender, EventArgs e)
    {
        await ExecuteVerifyMfaAsync();
    }

    private async void PasteMfaCodeButton_Click(object sender, RoutedEventArgs e)
    {
        var pasted = await MfaOtpInput.PasteFromClipboardAsync();
        if (!pasted)
        {
            ShowBanner("No 6-digit verification code was found on the clipboard.", InfoBarSeverity.Informational);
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

        var isRecovery = _selectedMfaMode == "recovery_code";
        var input = isRecovery ? MfaCodeTextBox.Text.Trim() : MfaOtpInput.Code.Trim();
        if (string.IsNullOrWhiteSpace(input) || (!isRecovery && input.Length < 6))
        {
            ShowBanner(
                isRecovery ? "Enter your recovery code." : "Enter all 6 digits of your verification code.",
                InfoBarSeverity.Warning);
            if (!isRecovery)
            {
                MfaOtpInput.PlayErrorShake();
            }
            return;
        }

        SetBusy(true);
        HideBanner();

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
            if (!isRecovery)
            {
                MfaOtpInput.PlayErrorShake();
            }
            ShowBanner(outcome.Message ?? "Invalid or expired verification code.", InfoBarSeverity.Error);
        }
    }

    private async void SendEmailCodeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _selectedServer is null || _activeChallenge is null || _emailCooldownSeconds > 0)
        {
            return;
        }

        SendEmailCodeButton.IsEnabled = false;
        SendEmailCodeLabel.Text = "Sending...";
        var result = await _authService.SendEmailCodeAsync(_selectedServer, _activeChallenge.ChallengeId);

        if (result.IsSuccess)
        {
            ShowBanner("Verification code sent to your staff email.", InfoBarSeverity.Success);
            MfaMethodDescription.Text = "Enter the 6-digit verification code sent to your staff email.";
            StartEmailCooldown(30);
            MfaOtpInput.FocusFirst();
        }
        else
        {
            SendEmailCodeButton.IsEnabled = true;
            SendEmailCodeLabel.Text = "Resend Email Code";
            ShowBanner(result.ErrorMessage ?? "Could not send code.", InfoBarSeverity.Error);
        }
    }

    private void StartEmailCooldown(int seconds)
    {
        StopEmailCooldown();
        _emailCooldownSeconds = seconds;
        SendEmailCodeButton.IsEnabled = false;
        UpdateEmailCooldownLabel(emailCodeSent: true);

        _emailCooldownTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _emailCooldownTimer.Tick += (_, _) =>
        {
            _emailCooldownSeconds--;
            if (_emailCooldownSeconds <= 0)
            {
                StopEmailCooldown();
                SendEmailCodeButton.IsEnabled = !_isBusy;
                UpdateEmailCooldownLabel(emailCodeSent: true);
            }
            else
            {
                UpdateEmailCooldownLabel(emailCodeSent: true);
            }
        };
        _emailCooldownTimer.Start();
    }

    private void StopEmailCooldown()
    {
        if (_emailCooldownTimer is not null)
        {
            _emailCooldownTimer.Stop();
            _emailCooldownTimer = null;
        }
        _emailCooldownSeconds = 0;
    }

    private void UpdateEmailCooldownLabel(bool emailCodeSent)
    {
        if (_emailCooldownSeconds > 0)
        {
            SendEmailCodeLabel.Text = $"Resend in {_emailCooldownSeconds}s";
            SendEmailCodeButton.IsEnabled = false;
        }
        else
        {
            SendEmailCodeLabel.Text = emailCodeSent ? "Resend Email Code" : "Send Email Code";
            SendEmailCodeButton.IsEnabled = !_isBusy;
        }
    }

    private void BackToLoginButton_Click(object sender, RoutedEventArgs e)
    {
        _activeChallenge = null;
        StopEmailCooldown();
        MfaPanel.Visibility = Visibility.Collapsed;
        MfaHeroTile.Visibility = Visibility.Collapsed;
        CredentialsPanel.Visibility = Visibility.Visible;
        MfaOtpInput.Clear();
        MfaCodeTextBox.Text = string.Empty;
        ApplyBrandingToSignIn();
        UpdateTopStepBadge("TLS Encrypted", "\uEA18", "KoSuccessSoftBrush", "KoSuccessBrush");
        HideBanner();
        AnimateElementEntrance(CredentialsPanel, CredentialsTransform, offsetY: 10, durationMs: 190);
    }

    private void PreviewWorkspaceButton_Click(object sender, RoutedEventArgs e)
    {
        _authService.EnterOfflinePreview();
    }

    private void UpdateTopStepBadge(string label, string glyph, string bgKey, string fgKey)
    {
        AuthStepBadge.Background = ThemeBrushHelper.GetBrush(this, bgKey);
        var fg = ThemeBrushHelper.GetBrush(this, fgKey);
        AuthStepBadgeIcon.Glyph = glyph;
        AuthStepBadgeIcon.Foreground = fg;
        AuthStepBadgeText.Text = label;
        AuthStepBadgeText.Foreground = fg;
    }

    private static void AnimateElementEntrance(FrameworkElement element, TranslateTransform transform, double offsetY = 10, int durationMs = 200)
    {
        if (EnterpriseVisualHelper.ReduceAnimations)
        {
            element.Opacity = 1;
            transform.Y = 0;
            return;
        }

        element.Opacity = 0;
        transform.Y = offsetY;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var fade = new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = TimeSpan.FromMilliseconds(durationMs),
            EasingFunction = ease,
        };
        var slide = new DoubleAnimation
        {
            From = offsetY,
            To = 0,
            Duration = TimeSpan.FromMilliseconds(durationMs),
            EasingFunction = ease,
        };

        var sb = new Storyboard();
        Storyboard.SetTarget(fade, element);
        Storyboard.SetTargetProperty(fade, "Opacity");
        Storyboard.SetTarget(slide, transform);
        Storyboard.SetTargetProperty(slide, "Y");
        sb.Children.Add(fade);
        sb.Children.Add(slide);
        sb.Begin();
    }

    private void SetBusy(bool busy)
    {
        _isBusy = busy;
        SignInButton.IsEnabled = !busy;
        VerifyMfaButton.IsEnabled = !busy;
        PreviewWorkspaceButton.IsEnabled = !busy;
        MfaOtpInput.IsEnabled = !busy;
        PasteMfaCodeButton.IsEnabled = !busy;
        BackToLoginButton.IsEnabled = !busy;
        if (_emailCooldownSeconds <= 0)
        {
            SendEmailCodeButton.IsEnabled = !busy;
        }

        SignInSpinner.IsActive = busy;
        SignInSpinner.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        SignInArrowIcon.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        SignInButtonLabel.Text = busy ? "Signing in..." : "Sign In to Workspace";

        MfaSpinner.IsActive = busy;
        MfaSpinner.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        VerifyMfaIcon.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        VerifyMfaLabel.Text = busy ? "Verifying..." : "Verify & Sign In";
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
