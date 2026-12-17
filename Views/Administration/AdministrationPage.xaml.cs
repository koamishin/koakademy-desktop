using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Notifications;
using KoAkademyDesktop.Services.Theming;
using KoAkademyDesktop.Views.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace KoAkademyDesktop.Views.Administration;

public sealed partial class AdministrationPage : Page
{
    private readonly AdminWorkspaceService _workspaceService;
    private readonly AppFeedbackService _feedback;

    private string _activeFilter = "all";
    private List<ManagedUserItemDto> _users = [];
    private ManagedUserItemDto? _selectedUser;
    private CancellationTokenSource? _searchDebounceCts;

    public AdministrationPage()
    {
        InitializeComponent();
        _workspaceService = App.Services.GetRequiredService<AdminWorkspaceService>();
        _feedback = App.Services.GetRequiredService<AppFeedbackService>();
        EnterpriseVisualHelper.AttachSmoothOpacityTransition(UsersListView, 170);

        Loaded += AdministrationPage_Loaded;
        Unloaded += AdministrationPage_Unloaded;
        ActualThemeChanged += AdministrationPage_ActualThemeChanged;
    }

    private Brush BrushOf(string key) => ThemeBrushHelper.GetBrush(this, key);

    private void AdministrationPage_ActualThemeChanged(FrameworkElement sender, object args)
    {
        RenderTable();
    }

    private async void AdministrationPage_Loaded(object sender, RoutedEventArgs e)
    {
        await LoadDataAsync();
    }

    private void AdministrationPage_Unloaded(object sender, RoutedEventArgs e)
    {
        _searchDebounceCts?.Cancel();
    }

    private async void FilterSelectorBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!IsLoaded) return;

        if (sender.SelectedItem?.Tag is string key && key != _activeFilter)
        {
            _activeFilter = key;
            AdminSplitView.IsPaneOpen = false;
            await LoadDataAsync(isSoftRefresh: true);
        }
    }

    private async Task LoadDataAsync(bool isSoftRefresh = false, CancellationToken ct = default)
    {
        if (isSoftRefresh)
        {
            SearchProgressBar.Visibility = Visibility.Visible;
            UsersListView.Opacity = 0.62;
        }
        else
        {
            LoadingSkeleton.Visibility = Visibility.Visible;
            UsersListView.Visibility = Visibility.Collapsed;
            EmptyStateText.Visibility = Visibility.Collapsed;
        }

        var res = await _workspaceService.GetUsersAsync(SearchBox.Text, _activeFilter, ct);
        if (ct.IsCancellationRequested) return;

        SearchProgressBar.Visibility = Visibility.Collapsed;
        LoadingSkeleton.Visibility = Visibility.Collapsed;
        UsersListView.Visibility = Visibility.Visible;

        if (!res.IsSuccess)
        {
            _feedback.ShowError("Users Load Failed", res.ErrorMessage ?? "Could not fetch user accounts.");
        }

        _users = res.IsSuccess && res.Data is not null ? res.Data : [];
        CountText.Text = $"{_users.Count:N0} {(_users.Count == 1 ? "account" : "accounts")}";

        RenderTable();
        UsersListView.Opacity = 1.0;

        if (AdminSplitView.IsPaneOpen && _selectedUser is not null)
        {
            var refreshed = _users.FirstOrDefault(u => string.Equals(u.Id, _selectedUser.Id, StringComparison.OrdinalIgnoreCase));
            if (refreshed is not null)
            {
                ShowInspector(refreshed, clearActionBar: false);
            }
        }
    }

    private void RenderTable()
    {
        UsersListView.Items.Clear();

        if (_users.Count == 0)
        {
            EmptyStateText.Visibility = Visibility.Visible;
            return;
        }

        EmptyStateText.Visibility = Visibility.Collapsed;
        var query = SearchBox.Text.Trim();

        for (var i = 0; i < _users.Count; i++)
        {
            var user = _users[i];
            var accentKey = user.IsSuspended
                ? "KoDangerBrush"
                : (user.IsOnline ? "KoSuccessBrush" : "CardStrokeColorDefaultBrush");

            var wrapper = new Border
            {
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(0, 7, 0, 7),
                Tag = i,
            };

            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2.2, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.4, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.95, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.9, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.95, GridUnitType.Star) });

            var identity = new Grid { ColumnSpacing = 10 };
            identity.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            identity.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            identity.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var strip = new Border
            {
                Width = 3,
                Height = 30,
                CornerRadius = new CornerRadius(2),
                VerticalAlignment = VerticalAlignment.Center,
                Background = BrushOf(accentKey),
            };

            var avatar = new PersonPicture { Width = 30, Height = 30, DisplayName = user.Name, VerticalAlignment = VerticalAlignment.Center };
            var nameStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            nameStack.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, user.Name, query, fontSize: 13, baseWeight: FontWeights.SemiBold));
            nameStack.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, user.Email, query, fontSize: 11.5, defaultFgKey: "TextFillColorSecondaryBrush"));

            Grid.SetColumn(strip, 0);
            Grid.SetColumn(avatar, 1);
            Grid.SetColumn(nameStack, 2);
            identity.Children.Add(strip);
            identity.Children.Add(avatar);
            identity.Children.Add(nameStack);
            Grid.SetColumn(identity, 0);
            row.Children.Add(identity);

            var roleLabel = string.IsNullOrWhiteSpace(user.Department) ? user.RoleLabel : $"{user.RoleLabel} · {user.Department}";
            var roleText = EnterpriseVisualHelper.BuildHighlightedText(this, roleLabel, query, fontSize: 12.5, defaultFgKey: "TextFillColorSecondaryBrush");
            roleText.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(roleText, 1);
            row.Children.Add(roleText);

            var mfaContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            mfaContent.Children.Add(new FontIcon
            {
                Glyph = user.TwoFactorEnabled ? "\uE72E" : "\uE785",
                FontSize = 10.5,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = BrushOf(user.TwoFactorEnabled ? "KoSuccessBrush" : "TextFillColorSecondaryBrush"),
            });
            mfaContent.Children.Add(new TextBlock
            {
                Text = user.TwoFactorEnabled ? "2FA On" : "2FA Off",
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = BrushOf(user.TwoFactorEnabled ? "KoSuccessBrush" : "TextFillColorSecondaryBrush"),
            });

            var mfaBadge = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(7, 2, 7, 3),
                Background = BrushOf(user.TwoFactorEnabled ? "KoSuccessSoftBrush" : "KoSurfaceSubtleBrush"),
                Child = mfaContent,
            };
            Grid.SetColumn(mfaBadge, 2);
            row.Children.Add(mfaBadge);

            var statusBg = user.IsSuspended ? "KoDangerSoftBrush" : (user.IsOnline ? "KoSuccessSoftBrush" : "KoSurfaceSubtleBrush");
            var statusFg = user.IsSuspended ? "KoDangerBrush" : (user.IsOnline ? "KoSuccessBrush" : "TextFillColorSecondaryBrush");
            var statusBadge = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(7, 2, 7, 3),
                Background = BrushOf(statusBg),
                Child = new TextBlock
                {
                    Text = user.StatusText,
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = BrushOf(statusFg),
                },
            };
            Grid.SetColumn(statusBadge, 3);
            row.Children.Add(statusBadge);

            var lastActive = new TextBlock
            {
                Text = user.LastActiveAt,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 12,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            };
            Grid.SetColumn(lastActive, 4);
            row.Children.Add(lastActive);

            wrapper.Child = row;
            UsersListView.Items.Add(wrapper);
        }
    }

    private void UsersListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is FrameworkElement fe && fe.Tag is int idx && idx >= 0 && idx < _users.Count)
        {
            ShowInspector(_users[idx]);
        }
    }

    private void ShowInspector(ManagedUserItemDto user, bool clearActionBar = true)
    {
        _selectedUser = user;
        if (clearActionBar)
        {
            ActionBar.IsOpen = false;
        }

        DetailAvatar.DisplayName = user.Name;
        DetailNameText.Text = user.Name;
        DetailEmailText.Text = user.Email;
        DetailRoleText.Text = string.IsNullOrWhiteSpace(user.Department)
            ? user.RoleLabel
            : $"{user.RoleLabel} · {user.Department}";
        DetailMfaText.Text = user.TwoFactorEnabled ? "Protected (2FA Enabled)" : "Not enforced";
        DetailTokensText.Text = user.ActiveTokens.ToString("N0");
        DetailLastActiveText.Text = user.LastActiveAt;

        var statusBg = user.IsSuspended ? "KoDangerSoftBrush" : (user.IsOnline ? "KoSuccessSoftBrush" : "KoSurfaceSubtleBrush");
        var statusFg = user.IsSuspended ? "KoDangerBrush" : (user.IsOnline ? "KoSuccessBrush" : "TextFillColorSecondaryBrush");
        DetailStatusBadge.Background = BrushOf(statusBg);
        DetailStatusText.Foreground = BrushOf(statusFg);
        DetailStatusText.Text = user.StatusText;

        SecurityActionsPanel.Visibility = user.CanEdit ? Visibility.Visible : Visibility.Collapsed;
        ToggleSuspendButton.Content = user.IsSuspended ? "Restore Account" : "Suspend Account";
        AdminSplitView.IsPaneOpen = true;
    }

    private void CloseDrawerButton_Click(object sender, RoutedEventArgs e)
    {
        AdminSplitView.IsPaneOpen = false;
    }

    private async void RevokeSessionsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedUser is null)
        {
            return;
        }

        var user = _selectedUser;
        if (!await ActionModalHelper.ConfirmAsync(
            XamlRoot,
            "Revoke All Active Sessions?",
            $"Sign out {user.Name} ({user.Email}) from all active web and desktop devices immediately?",
            "Revoke Sessions",
            isDanger: true))
        {
            return;
        }

        await ActionModalHelper.RunButtonBusyAsync(sender as Button, "Revoking...", async () =>
        {
            using var progress = _feedback.BeginProgress("Revoking Sessions", $"Signing out active devices for {user.Name}...");
            var res = await _workspaceService.RevokeUserSessionsAsync(user.Id);
            if (res.IsSuccess)
            {
                var ok = $"Signed out all sessions for {user.Name}.";
                progress.CompleteSuccess("Sessions Revoked", ok);
                ActionBar.Severity = InfoBarSeverity.Success;
                ActionBar.Message = ok;
                ActionBar.IsOpen = true;
                await LoadDataAsync(isSoftRefresh: true);
            }
            else
            {
                var err = res.ErrorMessage ?? "Failed to revoke sessions.";
                progress.CompleteError("Revoke Failed", err);
                ActionBar.Severity = InfoBarSeverity.Error;
                ActionBar.Message = err;
                ActionBar.IsOpen = true;
            }
        });
    }

    private async void ToggleSuspendButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedUser is null)
        {
            return;
        }

        var user = _selectedUser;
        var actionWord = user.IsSuspended ? "restore" : "suspend";
        if (!await ActionModalHelper.ConfirmAsync(
            XamlRoot,
            user.IsSuspended ? "Restore Account?" : "Suspend Account?",
            $"Are you sure you want to {actionWord} {user.Name} ({user.Email})?",
            user.IsSuspended ? "Restore Account" : "Suspend Account",
            consequenceNote: user.IsSuspended
                ? "The user will be able to sign in again."
                : "The user will be blocked from signing in until restored.",
            isDanger: !user.IsSuspended))
        {
            return;
        }

        await ActionModalHelper.RunButtonBusyAsync(ToggleSuspendButton, user.IsSuspended ? "Restoring..." : "Suspending...", async () =>
        {
            using var progress = _feedback.BeginProgress(
                user.IsSuspended ? "Restoring Account" : "Suspending Account",
                $"Updating access for {user.Name}...");
            var res = await _workspaceService.ToggleSuspendUserAsync(user.Id);
            if (res.IsSuccess)
            {
                var ok = user.IsSuspended
                    ? $"Restored account access for {user.Name}."
                    : $"Suspended account access for {user.Name}.";
                progress.CompleteSuccess(user.IsSuspended ? "Account Restored" : "Account Suspended", ok);
                ActionBar.Severity = InfoBarSeverity.Success;
                ActionBar.Message = ok;
                ActionBar.IsOpen = true;
                await LoadDataAsync(isSoftRefresh: true);
            }
            else
            {
                var err = res.ErrorMessage ?? "Could not update account.";
                progress.CompleteError("Update Failed", err);
                ActionBar.Severity = InfoBarSeverity.Error;
                ActionBar.Message = err;
                ActionBar.IsOpen = true;
            }
        });
    }

    private async void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;

        _searchDebounceCts?.Cancel();
        _searchDebounceCts = new CancellationTokenSource();
        var ct = _searchDebounceCts.Token;

        try
        {
            await Task.Delay(200, ct);
            await LoadDataAsync(isSoftRefresh: true, ct: ct);
        }
        catch (TaskCanceledException)
        {
        }
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e) => await LoadDataAsync();
}
