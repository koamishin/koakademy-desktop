using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Auth;
using KoAkademyDesktop.Services.Notifications;
using KoAkademyDesktop.Services.Theming;
using KoAkademyDesktop.Views.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using WinRT.Interop;

namespace KoAkademyDesktop.Views.Profile;

public sealed partial class ProfilePage : Page
{
    private readonly ProfileAccountService _profileApi;
    private readonly AuthSessionService _authService;
    private readonly ServerProfileService _serverProfiles;
    private readonly AppBrandingService _brandingService;
    private readonly AppSessionContext _session;
    private readonly AppFeedbackService _feedback;

    private ProfilePayloadDto? _profile;
    private MfaAppSetupData? _activeTotpSetup;
    private bool _suppressMfaToggles;

    public ProfilePage()
    {
        InitializeComponent();

        _profileApi = App.Services.GetRequiredService<ProfileAccountService>();
        _authService = App.Services.GetRequiredService<AuthSessionService>();
        _serverProfiles = App.Services.GetRequiredService<ServerProfileService>();
        _brandingService = App.Services.GetRequiredService<AppBrandingService>();
        _session = App.Services.GetRequiredService<AppSessionContext>();
        _feedback = App.Services.GetRequiredService<AppFeedbackService>();

        Loaded += ProfilePage_Loaded;
    }

    private Brush BrushOf(string key) => ThemeBrushHelper.GetBrush(this, key);

    private async void ProfilePage_Loaded(object sender, RoutedEventArgs e)
    {
        LoadLocalCounterIdentity();
        UpdateWorkstationSnapshot();
        UpdateReceiptPreview();
        await LoadProfileAndDevicesAsync();
    }

    private void LoadLocalCounterIdentity()
    {
        var prefs = _serverProfiles.Preferences;
        CounterWindowLabelBox.Text = prefs.CounterWindowLabel ?? string.Empty;
        ReceiptCashierNameBox.Text = prefs.ReceiptCashierDisplayName ?? string.Empty;
        HeroCounterStatusText.Text = !string.IsNullOrWhiteSpace(prefs.CounterWindowLabel)
            ? prefs.CounterWindowLabel
            : "Default Counter";
    }

    private void UpdateWorkstationSnapshot()
    {
        SnapshotMachineText.Text = Environment.MachineName;
        SnapshotServerText.Text = _session.ActiveServer?.BaseUrl ?? _serverProfiles.GetActiveProfile().BaseUrl;
        SnapshotTermText.Text = !string.IsNullOrWhiteSpace(_session.ActiveTermDisplay)
            ? $"{_session.ActiveSchoolDisplay} · {_session.ActiveTermDisplay}"
            : _session.ActiveSchoolDisplay;

        if (_session.ActiveServer is not null)
        {
            HeroServerContextText.Text = $"Connected to {_brandingService.CurrentAppName} ({_session.ActiveServer.BaseUrl}) · Drop a photo anywhere on this card to update avatar.";
        }
    }

    private void UpdateReceiptPreview()
    {
        var orgName = (_brandingService.CurrentAppName ?? "KOAKADEMY").ToUpperInvariant();
        var campus = !string.IsNullOrWhiteSpace(_session.ActiveSchoolDisplay) ? _session.ActiveSchoolDisplay : "Main Campus";
        var counter = !string.IsNullOrWhiteSpace(CounterWindowLabelBox.Text)
            ? CounterWindowLabelBox.Text.Trim()
            : "Window 1 (Default)";
        var cashier = !string.IsNullOrWhiteSpace(ReceiptCashierNameBox.Text)
            ? ReceiptCashierNameBox.Text.Trim()
            : (!string.IsNullOrWhiteSpace(FullNameBox.Text) ? FullNameBox.Text.Trim() : (_session.User?.Name ?? "Administrator"));

        ReceiptPreviewOrgText.Text = orgName;
        ReceiptPreviewCampusText.Text = campus;
        ReceiptPreviewWindowText.Text = $"COUNTER : {counter}";
        ReceiptPreviewCashierText.Text = $"CASHIER : {cashier}";
    }

    private void CounterPreviewInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateReceiptPreview();
    }

    private async Task LoadProfileAndDevicesAsync()
    {
        DevicesLoadingSkeleton.Visibility = Visibility.Visible;
        DevicesListPanel.Visibility = Visibility.Collapsed;
        try
        {
            var profileTask = _profileApi.GetProfileAsync();
            var tokensTask = _profileApi.GetActiveTokensAsync();
            await Task.WhenAll(profileTask, tokensTask);

            if (profileTask.Result.IsSuccess && profileTask.Result.Data is not null)
            {
                ApplyProfilePayload(profileTask.Result.Data);
            }
            else
            {
                ShowFeedback(InfoBarSeverity.Warning, profileTask.Result.ErrorMessage ?? "Could not load full profile details.");
            }

            if (tokensTask.Result.IsSuccess && tokensTask.Result.Data is not null)
            {
                RenderActiveDevices(tokensTask.Result.Data);
            }
        }
        finally
        {
            DevicesLoadingSkeleton.Visibility = Visibility.Collapsed;
            DevicesListPanel.Visibility = Visibility.Visible;
        }
    }

    private void ApplyProfilePayload(ProfilePayloadDto payload)
    {
        _profile = payload;
        var user = payload.User;
        if (user is not null)
        {
            HeroNameText.Text = user.Name;
            HeroEmailText.Text = user.Email;
            HeroRoleText.Text = _session.User?.RoleLabel ?? user.Role;
            ProfileHeroAvatar.DisplayName = user.Name;
            ApplyAvatarSource(user.AvatarUrl);
            RemoveAvatarButton.IsEnabled = !string.IsNullOrWhiteSpace(user.AvatarUrl);

            FullNameBox.Text = user.Name;
            EmailBox.Text = user.Email;
            PhoneBox.Text = user.Phone ?? string.Empty;
            WebsiteBox.Text = user.Website ?? string.Empty;
            AddressBox.Text = user.Address ?? string.Empty;
            CityBox.Text = user.City ?? string.Empty;
            StateBox.Text = user.State ?? string.Empty;
            CountryBox.Text = user.Country ?? string.Empty;
            PostalCodeBox.Text = user.PostalCode ?? string.Empty;
            BioBox.Text = user.Bio ?? string.Empty;
            UpdateReceiptPreview();
        }

        ApplyMfaSummary(payload.Mfa);
    }

    private void ApplyAvatarSource(string? avatarUrl)
    {
        if (string.IsNullOrWhiteSpace(avatarUrl))
        {
            ProfileHeroAvatar.ProfilePicture = null;
            return;
        }

        try
        {
            var uri = Uri.TryCreate(avatarUrl, UriKind.Absolute, out var abs)
                ? abs
                : (File.Exists(avatarUrl) ? new Uri(avatarUrl) : null);

            if (uri is not null)
            {
                ProfileHeroAvatar.ProfilePicture = new BitmapImage
                {
                    CreateOptions = BitmapCreateOptions.IgnoreImageCache,
                    UriSource = uri,
                };
                return;
            }
        }
        catch
        {
        }

        ProfileHeroAvatar.ProfilePicture = null;
    }

    private void ApplyMfaSummary(MfaSummaryDto? mfa)
    {
        if (mfa is null)
        {
            HeroMfaStatusText.Text = "Unavailable";
            return;
        }

        _suppressMfaToggles = true;
        MfaProtectionToggle.IsOn = mfa.SecurityTwoFactorEnabled;
        MfaEmailToggle.IsOn = mfa.EmailAuthentication?.Enabled == true;
        _suppressMfaToggles = false;

        var appEnabled = mfa.AuthenticatorApp?.Enabled == true;
        var emailEnabled = mfa.EmailAuthentication?.Enabled == true;
        var passkeyCount = mfa.Passkeys?.Count ?? 0;

        MfaOverviewStatusText.Text = $"{mfa.ConfiguredMethodsCount} configured {(mfa.ConfiguredMethodsCount == 1 ? "method" : "methods")} · " +
            $"{(appEnabled ? "Authenticator App" : "No App")} · {(emailEnabled ? "Email OTP" : "Email Off")} · {passkeyCount} Passkey{(passkeyCount == 1 ? "" : "s")}";

        var protectedNow = mfa.SecurityTwoFactorEnabled && mfa.ConfiguredMethodsCount > 0;
        MfaStatePillText.Text = protectedNow ? "Protected" : "Action Needed";
        MfaStatePill.Background = BrushOf(protectedNow ? "KoSuccessSoftBrush" : "KoWarningSoftBrush");
        MfaStatePillText.Foreground = BrushOf(protectedNow ? "KoSuccessBrush" : "KoWarningBrush");

        HeroMfaStatusText.Text = protectedNow ? "Protected" : "Action Needed";
        HeroMfaStatusText.Foreground = BrushOf(protectedNow ? "KoSuccessBrush" : "KoWarningBrush");

        if (!string.IsNullOrWhiteSpace(mfa.EmailAuthentication?.Email))
        {
            MfaEmailSubtitleText.Text = $"Send 6-digit verification codes to {mfa.EmailAuthentication.Email}.";
        }

        BeginTotpSetupButton.Visibility = appEnabled ? Visibility.Collapsed : Visibility.Visible;
        RegenerateRecoveryButton.Visibility = appEnabled ? Visibility.Visible : Visibility.Collapsed;
        DisableTotpButton.Visibility = appEnabled ? Visibility.Visible : Visibility.Collapsed;

        MfaAppSubtitleText.Text = appEnabled
            ? $"Active · {mfa.AuthenticatorApp?.RecoveryCodesCount ?? 0} recovery codes remaining."
            : "Use Google Authenticator, Microsoft Authenticator, or 1Password for offline TOTP codes.";
    }

    private void RenderActiveDevices(List<ActiveTokenDto> tokens)
    {
        CurrentDevicePanel.Children.Clear();
        DevicesListPanel.Children.Clear();

        DevicesCountText.Text = $"{tokens.Count} active {(tokens.Count == 1 ? "device session" : "device sessions")} signed in to this account.";
        HeroDevicesStatusText.Text = tokens.Count == 1 ? "1 active session" : $"{tokens.Count} active sessions";
        SignOutAllDevicesButton.IsEnabled = tokens.Count > 0;

        if (tokens.Count == 0)
        {
            CurrentDeviceSection.Visibility = Visibility.Collapsed;
            OtherDevicesHeaderText.Text = "SIGNED-IN SESSIONS";
            DevicesListPanel.Children.Add(new TextBlock
            {
                Text = "No active API device tokens found.",
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                FontSize = 12.5,
            });
            return;
        }

        var currentTokens = new List<ActiveTokenDto>();
        var otherTokens = new List<ActiveTokenDto>();

        foreach (var token in tokens)
        {
            var isCurrentMachine = !string.IsNullOrWhiteSpace(token.Name)
                && token.Name.Contains(Environment.MachineName, StringComparison.OrdinalIgnoreCase);
            if (isCurrentMachine)
            {
                currentTokens.Add(token);
            }
            else
            {
                otherTokens.Add(token);
            }
        }

        CurrentDeviceSection.Visibility = currentTokens.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var token in currentTokens)
        {
            CurrentDevicePanel.Children.Add(BuildDeviceCard(token, isCurrentMachine: true));
        }

        OtherDevicesHeaderText.Text = currentTokens.Count > 0 ? "OTHER SIGNED-IN DEVICES" : "SIGNED-IN SESSIONS";
        if (otherTokens.Count == 0 && currentTokens.Count > 0)
        {
            DevicesListPanel.Children.Add(new TextBlock
            {
                Text = "No other workstations or mobile devices are signed in.",
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                FontSize = 12.5,
            });
            return;
        }

        foreach (var token in otherTokens)
        {
            DevicesListPanel.Children.Add(BuildDeviceCard(token, isCurrentMachine: false));
        }
    }

    private Border BuildDeviceCard(ActiveTokenDto captured, bool isCurrentMachine)
    {
        var card = new Border
        {
            Padding = new Thickness(14, 12, 14, 12),
            Background = BrushOf("KoSurfaceSubtleBrush"),
            BorderBrush = BrushOf(isCurrentMachine ? "AccentFillColorDefaultBrush" : "KoHairlineBorderBrush"),
            BorderThickness = new Thickness(isCurrentMachine ? 1.5 : 1),
            CornerRadius = new CornerRadius(8),
        };

        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var isMobile = captured.Name.Contains("Mobile", StringComparison.OrdinalIgnoreCase)
            || captured.Name.Contains("iPhone", StringComparison.OrdinalIgnoreCase)
            || captured.Name.Contains("Android", StringComparison.OrdinalIgnoreCase);

        var tile = EnterpriseVisualHelper.CreateCategoryTile(
            this,
            isMobile ? "\uE8EA" : "\uE7F8",
            isCurrentMachine ? "KoBrandAccentSoftBrush" : "KoInfoSoftBrush",
            isCurrentMachine ? "KoBrandAccentTextBrush" : "KoInfoBrush",
            size: 34);

        var stack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        titleRow.Children.Add(new TextBlock
        {
            Text = captured.Name,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
        });
        if (isCurrentMachine)
        {
            titleRow.Children.Add(new Border
            {
                Padding = new Thickness(6, 1, 6, 1),
                CornerRadius = new CornerRadius(4),
                Background = BrushOf("KoSuccessSoftBrush"),
                Child = new TextBlock
                {
                    Text = "This PC",
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = BrushOf("KoSuccessBrush"),
                },
            });
        }
        stack.Children.Add(titleRow);

        var lastUsed = FormatRelativeIso(captured.LastUsedAt) ?? "Never used";
        var created = FormatRelativeIso(captured.CreatedAt) ?? "Unknown";
        stack.Children.Add(new TextBlock
        {
            Text = $"Last active {lastUsed} · Signed in {created}",
            FontSize = 11.5,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
        });

        var revokeBtn = new Button
        {
            Content = SemanticIconHelper.CreateActionContent("Revoke", "\uE711", SemanticIconTone.Rose, 11, 12, spacing: 5),
            VerticalAlignment = VerticalAlignment.Center,
        };
        revokeBtn.Click += async (_, _) =>
        {
            revokeBtn.IsEnabled = false;
            var res = await _profileApi.RevokeTokenAsync(captured.Id);
            if (res.IsSuccess)
            {
                ShowFeedback(InfoBarSeverity.Success, $"Revoked device '{captured.Name}'.");
                var fresh = await _profileApi.GetActiveTokensAsync();
                if (fresh.IsSuccess && fresh.Data is not null) RenderActiveDevices(fresh.Data);
            }
            else
            {
                revokeBtn.IsEnabled = true;
                ShowFeedback(InfoBarSeverity.Error, res.ErrorMessage ?? "Could not revoke session.");
            }
        };

        Grid.SetColumn(tile, 0);
        Grid.SetColumn(stack, 1);
        Grid.SetColumn(revokeBtn, 2);
        row.Children.Add(tile);
        row.Children.Add(stack);
        row.Children.Add(revokeBtn);

        card.Child = row;
        return card;
    }

    // ─────────────────────────────────────────────────────────────────────
    // Hero Pill Shortcuts & Tab Switching
    // ─────────────────────────────────────────────────────────────────────

    private void HeroMfaPill_Click(object sender, RoutedEventArgs e)
    {
        ProfileSectionBar.SelectedItem = TabPasswordMfa;
    }

    private void HeroDevicesPill_Click(object sender, RoutedEventArgs e)
    {
        ProfileSectionBar.SelectedItem = TabActiveDevices;
    }

    private void HeroCounterPill_Click(object sender, RoutedEventArgs e)
    {
        ProfileSectionBar.SelectedItem = TabProfileIdentity;
        CounterWindowLabelBox.Focus(FocusState.Programmatic);
    }

    private void OpenSettingsFromProfile_Click(object sender, RoutedEventArgs e)
    {
        App.MainWindowInstance?.NavigateToTag("settings");
    }

    private void ProfileSectionBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        var tag = sender.SelectedItem?.Tag?.ToString() ?? "identity";
        IdentityPanel.Visibility = tag == "identity" ? Visibility.Visible : Visibility.Collapsed;
        SecurityPanel.Visibility = tag == "security" ? Visibility.Visible : Visibility.Collapsed;
        DevicesPanel.Visibility = tag == "devices" ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void RefreshProfileButton_Click(object sender, RoutedEventArgs e)
    {
        await ActionModalHelper.RunButtonBusyAsync(RefreshProfileButton, "Refreshing...", async () =>
        {
            ProfileFeedbackBar.IsOpen = false;
            await LoadProfileAndDevicesAsync();
            if (!ProfileFeedbackBar.IsOpen)
            {
                ShowFeedback(InfoBarSeverity.Success, "Profile and security status refreshed.");
            }
        });
    }

    private async void ProfileSignOutButton_Click(object sender, RoutedEventArgs e)
    {
        if (!await ActionModalHelper.ConfirmAsync(
            XamlRoot,
            "Sign Out of KoAkademy?",
            "You will be returned to the sign-in screen on this workstation.",
            "Sign Out",
            isDanger: true))
        {
            return;
        }

        await ActionModalHelper.RunButtonBusyAsync(ProfileSignOutButton, "Signing Out...", async () =>
        {
            await _authService.SignOutAsync();
        });
    }

    // ─────────────────────────────────────────────────────────────────────
    // Live Password Strength & Match Feedback
    // ─────────────────────────────────────────────────────────────────────

    private void PasswordInputs_PasswordChanged(object sender, RoutedEventArgs e)
    {
        var pw = NewPasswordBox.Password;
        var confirm = ConfirmPasswordBox.Password;

        if (string.IsNullOrEmpty(pw))
        {
            PasswordStrengthBar.Value = 0;
            PasswordStrengthLabelText.Text = string.Empty;
            PasswordStrengthHintText.Text = "Use 8+ chars with upper, number, and symbol.";
            UpdatePasswordRuleBadge(PwRuleLenBadge, PwRuleLenIcon, PwRuleLenText, met: false);
            UpdatePasswordRuleBadge(PwRuleUpperBadge, PwRuleUpperIcon, PwRuleUpperText, met: false);
            UpdatePasswordRuleBadge(PwRuleDigitBadge, PwRuleDigitIcon, PwRuleDigitText, met: false);
            UpdatePasswordRuleBadge(PwRuleSymBadge, PwRuleSymIcon, PwRuleSymText, met: false);
        }
        else
        {
            var hasLen = pw.Length >= 8;
            var hasUpper = pw.Any(char.IsUpper);
            var hasDigit = pw.Any(char.IsDigit);
            var hasSym = pw.Any(c => !char.IsLetterOrDigit(c));

            UpdatePasswordRuleBadge(PwRuleLenBadge, PwRuleLenIcon, PwRuleLenText, hasLen);
            UpdatePasswordRuleBadge(PwRuleUpperBadge, PwRuleUpperIcon, PwRuleUpperText, hasUpper);
            UpdatePasswordRuleBadge(PwRuleDigitBadge, PwRuleDigitIcon, PwRuleDigitText, hasDigit);
            UpdatePasswordRuleBadge(PwRuleSymBadge, PwRuleSymIcon, PwRuleSymText, hasSym);

            var score = 0;
            if (hasLen) score += 25;
            if (pw.Length >= 12) score += 15;
            if (hasUpper) score += 20;
            if (hasDigit) score += 20;
            if (hasSym) score += 20;

            PasswordStrengthBar.Value = score;
            var (label, brushKey) = score switch
            {
                >= 85 => ("Very Strong", "KoSuccessBrush"),
                >= 65 => ("Strong", "KoSuccessBrush"),
                >= 45 => ("Fair", "KoWarningBrush"),
                _ => ("Weak", "KoDangerBrush"),
            };

            PasswordStrengthLabelText.Text = label;
            PasswordStrengthLabelText.Foreground = BrushOf(brushKey);
            PasswordStrengthBar.Foreground = BrushOf(brushKey);

            var missing = new List<string>();
            if (!hasLen) missing.Add("8+ chars");
            if (!hasUpper) missing.Add("uppercase");
            if (!hasDigit) missing.Add("number");
            if (!hasSym) missing.Add("symbol");

            PasswordStrengthHintText.Text = missing.Count == 0
                ? "Great password — meets all security guidelines."
                : $"Add: {string.Join(", ", missing)}";
        }

        if (!string.IsNullOrEmpty(confirm))
        {
            var matches = string.Equals(pw, confirm, StringComparison.Ordinal);
            PasswordMatchHintText.Visibility = Visibility.Visible;
            PasswordMatchHintText.Text = matches ? "Passwords match." : "Confirmation does not match new password.";
            PasswordMatchHintText.Foreground = BrushOf(matches ? "KoSuccessBrush" : "KoDangerBrush");
        }
        else
        {
            PasswordMatchHintText.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdatePasswordRuleBadge(Border badge, FontIcon icon, TextBlock text, bool met)
    {
        badge.Background = BrushOf(met ? "KoSuccessSoftBrush" : "KoSurfaceCardBrush");
        badge.BorderBrush = BrushOf(met ? "KoSuccessBrush" : "KoHairlineBorderBrush");
        icon.Glyph = met ? "\uE73E" : "\uE91F";
        icon.Foreground = BrushOf(met ? "KoSuccessBrush" : "TextFillColorTertiaryBrush");
        text.Foreground = BrushOf(met ? "KoSuccessBrush" : "TextFillColorSecondaryBrush");
    }

    // ─────────────────────────────────────────────────────────────────────
    // Avatar Upload / Drop / Remove
    // ─────────────────────────────────────────────────────────────────────

    private void AvatarDropCard_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "Upload Profile Photo";
            e.DragUIOverride.IsCaptionVisible = true;
        }
    }

    private async void AvatarDropCard_Drop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var items = await e.DataView.GetStorageItemsAsync();
        var file = items.OfType<StorageFile>().FirstOrDefault(f =>
        {
            var ext = Path.GetExtension(f.Name);
            return ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".webp", StringComparison.OrdinalIgnoreCase);
        });
        if (file is not null)
        {
            await UploadAvatarFileAsync(file);
        }
    }

    private async void UploadAvatarButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.PicturesLibrary,
                ViewMode = PickerViewMode.Thumbnail,
            };
            picker.FileTypeFilter.Add(".png");
            picker.FileTypeFilter.Add(".jpg");
            picker.FileTypeFilter.Add(".jpeg");
            picker.FileTypeFilter.Add(".webp");

            if (App.MainWindowInstance is not null)
            {
                InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.MainWindowInstance));
            }

            var file = await picker.PickSingleFileAsync();
            if (file is not null)
            {
                await UploadAvatarFileAsync(file);
            }
        }
        catch (Exception ex)
        {
            ShowFeedback(InfoBarSeverity.Error, $"Could not pick photo: {ex.Message}");
        }
    }

    private async Task UploadAvatarFileAsync(StorageFile file)
    {
        UploadAvatarButton.IsEnabled = false;
        var res = await _profileApi.UploadAvatarAsync(file);
        UploadAvatarButton.IsEnabled = true;

        if (res.IsSuccess && res.Data is not null)
        {
            ApplyProfilePayload(res.Data);
            ShowFeedback(InfoBarSeverity.Success, "Profile photo updated.");
        }
        else
        {
            ShowFeedback(InfoBarSeverity.Error, res.ErrorMessage ?? "Photo upload failed.");
        }
    }

    private async void RemoveAvatarButton_Click(object sender, RoutedEventArgs e)
    {
        if (!await ActionModalHelper.ConfirmAsync(
            XamlRoot,
            "Remove Profile Photo?",
            "Remove your uploaded profile avatar and revert to initials?",
            "Remove Photo",
            isDanger: true))
        {
            return;
        }

        await ActionModalHelper.RunButtonBusyAsync(RemoveAvatarButton, "Removing...", async () =>
        {
            using var progress = _feedback.BeginProgress("Removing Photo", "Updating profile avatar...");
            var res = await _profileApi.DeleteAvatarAsync();
            if (res.IsSuccess && res.Data is not null)
            {
                ApplyProfilePayload(res.Data);
                const string ok = "Profile photo removed.";
                progress.CompleteSuccess("Photo Removed", ok);
                SetLocalFeedback(InfoBarSeverity.Success, ok);
            }
            else
            {
                var err = res.ErrorMessage ?? "Could not remove photo.";
                progress.CompleteError("Remove Failed", err);
                SetLocalFeedback(InfoBarSeverity.Error, err);
            }
        });
    }

    // ─────────────────────────────────────────────────────────────────────
    // Profile Details, Counter Identity & Password Updates
    // ─────────────────────────────────────────────────────────────────────

    private async void SaveProfileButton_Click(object sender, RoutedEventArgs e)
    {
        var name = FullNameBox.Text.Trim();
        var email = EmailBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(email))
        {
            ShowFeedback(InfoBarSeverity.Warning, "Display Name and Email Address are required.");
            return;
        }

        await ActionModalHelper.RunButtonBusyAsync(sender as Button ?? SaveProfileButton, "Saving...", async () =>
        {
            using var progress = _feedback.BeginProgress("Saving Profile", "Syncing account details with server...");
            var req = new UpdateProfileRequest(
                Name: name,
                Email: email,
                Phone: NullIfEmpty(PhoneBox.Text),
                Address: NullIfEmpty(AddressBox.Text),
                City: NullIfEmpty(CityBox.Text),
                State: NullIfEmpty(StateBox.Text),
                Country: NullIfEmpty(CountryBox.Text),
                PostalCode: NullIfEmpty(PostalCodeBox.Text),
                Bio: NullIfEmpty(BioBox.Text),
                Website: NullIfEmpty(WebsiteBox.Text));

            var res = await _profileApi.UpdateProfileAsync(req);
            if (res.IsSuccess && res.Data is not null)
            {
                ApplyProfilePayload(res.Data);
                const string ok = "Profile details saved and synced.";
                progress.CompleteSuccess("Profile Saved", ok);
                SetLocalFeedback(InfoBarSeverity.Success, ok);
            }
            else
            {
                var err = res.ErrorMessage ?? "Could not save profile.";
                progress.CompleteError("Profile Save Failed", err);
                SetLocalFeedback(InfoBarSeverity.Error, err);
            }
        });
    }

    private void SaveCounterIdentityButton_Click(object sender, RoutedEventArgs e)
    {
        var windowLabel = NullIfEmpty(CounterWindowLabelBox.Text);
        _serverProfiles.UpdatePreferences(p => p with
        {
            CounterWindowLabel = windowLabel,
            ReceiptCashierDisplayName = NullIfEmpty(ReceiptCashierNameBox.Text),
        });
        HeroCounterStatusText.Text = windowLabel ?? "Default Counter";
        UpdateReceiptPreview();
        ShowFeedback(InfoBarSeverity.Success, "Counter workstation identity saved for printed thermal receipts and Shift X-Readings.");
    }

    private async void ChangePasswordButton_Click(object sender, RoutedEventArgs e)
    {
        var current = CurrentPasswordBox.Password;
        var next = NewPasswordBox.Password;
        var confirm = ConfirmPasswordBox.Password;

        if (string.IsNullOrWhiteSpace(current) || string.IsNullOrWhiteSpace(next))
        {
            ShowFeedback(InfoBarSeverity.Warning, "Enter both your current password and new password.");
            return;
        }

        if (next.Length < 8)
        {
            ShowFeedback(InfoBarSeverity.Warning, "New password must be at least 8 characters long.");
            return;
        }

        if (!string.Equals(next, confirm, StringComparison.Ordinal))
        {
            ShowFeedback(InfoBarSeverity.Warning, "New password and confirmation do not match.");
            return;
        }

        await ActionModalHelper.RunButtonBusyAsync(ChangePasswordButton, "Updating...", async () =>
        {
            using var progress = _feedback.BeginProgress("Updating Password", "Changing account password...");
            var res = await _profileApi.UpdatePasswordAsync(new ChangePasswordRequest(current, next, confirm));
            if (res.IsSuccess)
            {
                CurrentPasswordBox.Password = string.Empty;
                NewPasswordBox.Password = string.Empty;
                ConfirmPasswordBox.Password = string.Empty;
                PasswordInputs_PasswordChanged(this, new RoutedEventArgs());
                var ok = res.Data ?? "Password updated successfully.";
                progress.CompleteSuccess("Password Updated", ok);
                SetLocalFeedback(InfoBarSeverity.Success, ok);
            }
            else
            {
                var err = res.ErrorMessage ?? "Password update failed.";
                progress.CompleteError("Password Update Failed", err);
                SetLocalFeedback(InfoBarSeverity.Error, err);
            }
        });
    }

    // ─────────────────────────────────────────────────────────────────────
    // Two-Factor Authentication (MFA & TOTP QR Setup)
    // ─────────────────────────────────────────────────────────────────────

    private async void MfaProtectionToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressMfaToggles) return;
        var target = MfaProtectionToggle.IsOn;
        string? password = null;
        if (!target)
        {
            password = await PromptPasswordConfirmationAsync("Pause Two-Factor Protection", "Confirm your account password to pause 2FA sign-in challenges:");
            if (password is null)
            {
                _suppressMfaToggles = true;
                MfaProtectionToggle.IsOn = true;
                _suppressMfaToggles = false;
                return;
            }
        }

        var res = await _profileApi.ToggleMfaProtectionAsync(target, password);
        if (res.IsSuccess && res.Data?.Data is not null)
        {
            ApplyMfaSummary(res.Data.Data);
            ShowFeedback(InfoBarSeverity.Success, res.Data.Message ?? "Two-factor protection updated.");
        }
        else
        {
            ApplyMfaSummary(_profile?.Mfa);
            ShowFeedback(InfoBarSeverity.Error, res.ErrorMessage ?? "Could not update two-factor protection.");
        }
    }

    private async void MfaEmailToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressMfaToggles) return;
        var target = MfaEmailToggle.IsOn;
        string? password = null;
        if (!target)
        {
            password = await PromptPasswordConfirmationAsync("Disable Email 2FA Codes", "Confirm your account password to turn off email verification codes:");
            if (password is null)
            {
                _suppressMfaToggles = true;
                MfaEmailToggle.IsOn = true;
                _suppressMfaToggles = false;
                return;
            }
        }

        var res = await _profileApi.ToggleMfaEmailAsync(target, password);
        if (res.IsSuccess && res.Data?.Data is not null)
        {
            ApplyMfaSummary(res.Data.Data);
            ShowFeedback(InfoBarSeverity.Success, res.Data.Message ?? "Email 2FA preference updated.");
        }
        else
        {
            ApplyMfaSummary(_profile?.Mfa);
            ShowFeedback(InfoBarSeverity.Error, res.ErrorMessage ?? "Could not update email 2FA.");
        }
    }

    private async void BeginTotpSetupButton_Click(object sender, RoutedEventArgs e)
    {
        BeginTotpSetupButton.IsEnabled = false;
        var res = await _profileApi.BeginMfaAppSetupAsync();
        BeginTotpSetupButton.IsEnabled = true;

        if (!res.IsSuccess || res.Data is null)
        {
            ShowFeedback(InfoBarSeverity.Error, res.ErrorMessage ?? "Could not start authenticator setup.");
            return;
        }

        _activeTotpSetup = res.Data;
        TotpSecretText.Text = res.Data.Secret;
        TotpVerifyCodeInput.Clear();
        TotpSetupContainer.Visibility = Visibility.Visible;
        await LoadQrDataUriAsync(res.Data.QrCode);
        TotpVerifyCodeInput.FocusFirst();
    }

    private async Task LoadQrDataUriAsync(string? dataUri)
    {
        TotpQrImage.Source = null;
        if (string.IsNullOrWhiteSpace(dataUri)) return;

        try
        {
            var comma = dataUri.IndexOf(',');
            var base64 = comma >= 0 ? dataUri[(comma + 1)..] : dataUri;
            var bytes = Convert.FromBase64String(base64);
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                await writer.FlushAsync();
            }
            stream.Seek(0);
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream);
            TotpQrImage.Source = bitmap;
        }
        catch
        {
        }
    }

    private async void TotpVerifyCodeInput_EnterPressed(object? sender, EventArgs e)
    {
        await ExecuteConfirmTotpAsync();
    }

    private async void ConfirmTotpButton_Click(object sender, RoutedEventArgs e)
    {
        await ExecuteConfirmTotpAsync();
    }

    private async Task ExecuteConfirmTotpAsync()
    {
        if (_activeTotpSetup is null) return;
        var code = TotpVerifyCodeInput.Code.Trim();
        if (code.Length < 6)
        {
            TotpVerifyCodeInput.PlayErrorShake();
            ShowFeedback(InfoBarSeverity.Warning, "Enter all 6 digits from your authenticator app.");
            return;
        }

        ConfirmTotpButton.IsEnabled = false;
        var res = await _profileApi.ConfirmMfaAppSetupAsync(_activeTotpSetup.SetupId, code);
        ConfirmTotpButton.IsEnabled = true;

        if (res.IsSuccess && res.Data is not null)
        {
            _activeTotpSetup = null;
            TotpVerifyCodeInput.Clear();
            TotpSetupContainer.Visibility = Visibility.Collapsed;
            ApplyMfaSummary(res.Data.Data);
            ShowRecoveryCodes(res.Data.RecoveryCodes);
            ShowFeedback(InfoBarSeverity.Success, res.Data.Message ?? "Authenticator app enabled.");
        }
        else
        {
            TotpVerifyCodeInput.PlayErrorShake();
            ShowFeedback(InfoBarSeverity.Error, res.ErrorMessage ?? "Invalid verification code.");
        }
    }

    private void CancelTotpSetupButton_Click(object sender, RoutedEventArgs e)
    {
        _activeTotpSetup = null;
        TotpSetupContainer.Visibility = Visibility.Collapsed;
    }

    private async void RegenerateRecoveryButton_Click(object sender, RoutedEventArgs e)
    {
        var password = await PromptPasswordConfirmationAsync("Regenerate Recovery Codes", "Enter your current password to invalidate old recovery codes and generate new ones:");
        if (password is null) return;

        var res = await _profileApi.RegenerateRecoveryCodesAsync(password);
        if (res.IsSuccess && res.Data is not null)
        {
            ApplyMfaSummary(res.Data.Data);
            ShowRecoveryCodes(res.Data.RecoveryCodes);
            ShowFeedback(InfoBarSeverity.Success, res.Data.Message ?? "Recovery codes regenerated.");
        }
        else
        {
            ShowFeedback(InfoBarSeverity.Error, res.ErrorMessage ?? "Could not regenerate recovery codes.");
        }
    }

    private async void DisableTotpButton_Click(object sender, RoutedEventArgs e)
    {
        var password = await PromptPasswordConfirmationAsync("Disable Authenticator App", "Enter your current password to remove your authenticator app:");
        if (password is null) return;

        var res = await _profileApi.DisableMfaAppAsync(password);
        if (res.IsSuccess && res.Data is not null)
        {
            RecoveryCodesContainer.Visibility = Visibility.Collapsed;
            ApplyMfaSummary(res.Data.Data);
            ShowFeedback(InfoBarSeverity.Success, res.Data.Message ?? "Authenticator app disabled.");
        }
        else
        {
            ShowFeedback(InfoBarSeverity.Error, res.ErrorMessage ?? "Could not disable authenticator app.");
        }
    }

    private void CopyTotpSecretButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(TotpSecretText.Text)) return;
        var dp = new DataPackage();
        dp.SetText(TotpSecretText.Text);
        Clipboard.SetContent(dp);
        ShowFeedback(InfoBarSeverity.Success, "Authenticator secret key copied.");
    }

    private void CopyRecoveryCodesButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(RecoveryCodesText.Text)) return;
        var dp = new DataPackage();
        dp.SetText(RecoveryCodesText.Text);
        Clipboard.SetContent(dp);
        ShowFeedback(InfoBarSeverity.Success, "Recovery codes copied to clipboard.");
    }

    private void ShowRecoveryCodes(List<string>? codes)
    {
        if (codes is not { Count: > 0 }) return;
        RecoveryCodesText.Text = string.Join(Environment.NewLine, codes);
        RecoveryCodesGrid.Children.Clear();
        RecoveryCodesGrid.ColumnDefinitions.Clear();
        RecoveryCodesGrid.RowDefinitions.Clear();
        RecoveryCodesGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        RecoveryCodesGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var rows = (codes.Count + 1) / 2;
        for (var r = 0; r < rows; r++)
        {
            RecoveryCodesGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        for (var i = 0; i < codes.Count; i++)
        {
            var chip = new Border
            {
                Padding = new Thickness(10, 6, 10, 6),
                Background = BrushOf("KoSurfaceCardBrush"),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Child = new TextBlock
                {
                    Text = codes[i],
                    FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    IsTextSelectionEnabled = true,
                },
            };
            Grid.SetRow(chip, i / 2);
            Grid.SetColumn(chip, i % 2);
            RecoveryCodesGrid.Children.Add(chip);
        }

        RecoveryCodesContainer.Visibility = Visibility.Visible;
    }

    private async void SignOutAllDevicesButton_Click(object sender, RoutedEventArgs e)
    {
        if (!await ActionModalHelper.ConfirmAsync(
            XamlRoot,
            "Sign Out All Active Devices?",
            "This revokes every desktop and mobile token on your account, including this workstation.",
            "Sign Out All",
            isDanger: true))
        {
            return;
        }

        await ActionModalHelper.RunButtonBusyAsync(SignOutAllDevicesButton, "Signing Out...", async () =>
        {
            using var progress = _feedback.BeginProgress("Revoking Devices", "Signing out all active sessions...");
            var res = await _profileApi.LogoutAllDevicesAsync();
            if (res.IsSuccess)
            {
                var ok = res.Data ?? "All devices signed out.";
                progress.CompleteSuccess("All Devices Signed Out", ok);
                SetLocalFeedback(InfoBarSeverity.Success, ok);
                if (!_session.IsDemoPreview)
                {
                    _authService.ForceLocalSignOut(ok);
                }
                else
                {
                    RenderActiveDevices([]);
                }
            }
            else
            {
                var err = res.ErrorMessage ?? "Could not sign out devices.";
                progress.CompleteError("Sign Out Failed", err);
                SetLocalFeedback(InfoBarSeverity.Error, err);
            }
        });
    }

    private async Task<string?> PromptPasswordConfirmationAsync(string title, string prompt)
    {
        if (XamlRoot is null) return null;
        var errBar = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false, IsOpen = false };
        var box = new PasswordBox { PlaceholderText = "Account password..." };
        var stack = new StackPanel { Spacing = 10 };
        stack.Children.Add(errBar);
        stack.Children.Add(new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap });
        stack.Children.Add(box);

        var dlg = new ContentDialog
        {
            Title = title,
            Content = stack,
            PrimaryButtonText = "Confirm",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        dlg.PrimaryButtonClick += (_, args) =>
        {
            if (string.IsNullOrWhiteSpace(box.Password))
            {
                args.Cancel = true;
                errBar.Message = "Enter your account password to confirm.";
                errBar.IsOpen = true;
                box.Focus(FocusState.Programmatic);
            }
        };

        return await dlg.ShowAsync() == ContentDialogResult.Primary ? box.Password : null;
    }

    private void SetLocalFeedback(InfoBarSeverity severity, string message)
    {
        ProfileFeedbackBar.Severity = severity;
        ProfileFeedbackBar.Message = message;
        ProfileFeedbackBar.IsOpen = true;
    }

    private void ShowFeedback(InfoBarSeverity severity, string message)
    {
        SetLocalFeedback(severity, message);
        _feedback.Show(severity, message);
    }

    private static string? NullIfEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? FormatRelativeIso(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso) || !DateTimeOffset.TryParse(iso, out var dt))
        {
            return null;
        }

        var local = dt.ToLocalTime();
        var diff = DateTimeOffset.Now - local;
        if (diff.TotalMinutes < 2) return "just now";
        if (diff.TotalHours < 1) return $"{(int)diff.TotalMinutes}m ago";
        if (diff.TotalHours < 24) return $"{(int)diff.TotalHours}h ago";
        return local.ToString("MMM d, yyyy");
    }
}
