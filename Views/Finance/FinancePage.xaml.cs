using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Theming;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace KoAkademyDesktop.Views.Finance;

public sealed partial class FinancePage : Page
{
    private readonly AdminWorkspaceService _workspaceService;
    private readonly AppSessionContext _session;

    private bool _showingRequests = true;
    private List<TuitionRequestItemDto> _requests = [];
    private List<PaymentItemDto> _payments = [];
    private TuitionRequestItemDto? _selectedRequest;
    private CancellationTokenSource? _searchDebounceCts;

    public FinancePage()
    {
        InitializeComponent();

        _workspaceService = App.Services.GetRequiredService<AdminWorkspaceService>();
        _session = App.Services.GetRequiredService<AppSessionContext>();

        EnterpriseVisualHelper.AttachSmoothOpacityTransition(FinanceListView, 170);

        Loaded += FinancePage_Loaded;
        Unloaded += FinancePage_Unloaded;
        ActualThemeChanged += FinancePage_ActualThemeChanged;
    }

    private Brush BrushOf(string key) => ThemeBrushHelper.GetBrush(this, key);

    private void FinancePage_ActualThemeChanged(FrameworkElement sender, object args)
    {
        RenderTable();
    }

    private async void FinancePage_Loaded(object sender, RoutedEventArgs e)
    {
        _session.ContextChanged += Session_ContextChanged;
        SubtitleText.Text = $"{_session.ActiveSchoolDisplay} · {_session.ActiveTermDisplay}";
        await LoadDataAsync();
    }

    private void FinancePage_Unloaded(object sender, RoutedEventArgs e)
    {
        _searchDebounceCts?.Cancel();
        _session.ContextChanged -= Session_ContextChanged;
    }

    private void Session_ContextChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(async () =>
        {
            SubtitleText.Text = $"{_session.ActiveSchoolDisplay} · {_session.ActiveTermDisplay}";
            FinanceSplitView.IsPaneOpen = false;
            await LoadDataAsync();
        });
    }

    private async void ModeSelectorBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!IsLoaded) return;

        var wantRequests = sender.SelectedItem?.Tag?.ToString() != "payments";
        if (wantRequests == _showingRequests)
        {
            return;
        }

        _showingRequests = wantRequests;
        FinanceSplitView.IsPaneOpen = false;
        await LoadDataAsync(isSoftRefresh: true);
    }

    private async Task LoadDataAsync(bool isSoftRefresh = false, CancellationToken ct = default)
    {
        if (isSoftRefresh)
        {
            SearchProgressBar.Visibility = Visibility.Visible;
            FinanceListView.Opacity = 0.62;
        }
        else
        {
            LoadingRing.IsActive = true;
            LoadingRing.Visibility = Visibility.Visible;
            EmptyStateText.Visibility = Visibility.Collapsed;
        }
        ActionFeedbackBar.IsOpen = false;

        if (_showingRequests)
        {
            var result = await _workspaceService.GetTuitionRequestsAsync("open", SearchBox.Text, ct);
            if (ct.IsCancellationRequested) return;
            _requests = result.IsSuccess && result.Data?.Requests is not null ? result.Data.Requests : [];
            SummaryText.Text = $"{_requests.Count:N0} open {(_requests.Count == 1 ? "request" : "requests")}";
        }
        else
        {
            var result = await _workspaceService.GetPaymentsAsync(SearchBox.Text, ct);
            if (ct.IsCancellationRequested) return;
            _payments = result.IsSuccess && result.Data is not null ? result.Data : [];
            var total = _payments.Sum(p => p.Amount);
            SummaryText.Text = $"{_payments.Count:N0} payments · ₱{total:N2}";
        }

        SearchProgressBar.Visibility = Visibility.Collapsed;
        LoadingRing.IsActive = false;
        LoadingRing.Visibility = Visibility.Collapsed;

        RenderTable();
        FinanceListView.Opacity = 1.0;
    }

    private void RenderTable()
    {
        FinanceListView.Items.Clear();
        var query = SearchBox.Text.Trim();

        if (_showingRequests)
        {
            if (_requests.Count == 0)
            {
                EmptyStateText.Text = "No open tuition requests.";
                EmptyStateText.Visibility = Visibility.Visible;
                return;
            }

            for (var i = 0; i < _requests.Count; i++)
            {
                var req = _requests[i];
                var row = BuildRow(req.StudentName, req.StudentId, req.Subtitle, req.AmountFormatted, FormatStatus(req.Status), isWarning: true, query: query);
                row.Tag = i;
                FinanceListView.Items.Add(row);
            }
        }
        else
        {
            if (_payments.Count == 0)
            {
                EmptyStateText.Text = "No recorded payments found.";
                EmptyStateText.Visibility = Visibility.Visible;
                return;
            }

            for (var i = 0; i < _payments.Count; i++)
            {
                var pay = _payments[i];
                var row = BuildRow(pay.StudentName, pay.StudentId, pay.Subtitle, pay.AmountFormatted, pay.Status, isWarning: false, query: query);
                row.Tag = i;
                FinanceListView.Items.Add(row);
            }
        }

        EmptyStateText.Visibility = Visibility.Collapsed;
    }

    private Border BuildRow(string studentName, string studentId, string details, string amount, string status, bool isWarning, string query)
    {
        var monoFont = new FontFamily("Cascadia Mono, Consolas");
        var accentKey = isWarning ? "KoWarningBrush" : "KoSuccessBrush";
        var softKey = isWarning ? "KoWarningSoftBrush" : "KoSuccessSoftBrush";

        var wrapper = new Border
        {
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(0, 7, 0, 7),
        };

        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2.3, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.6, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });

        var identity = new Grid { ColumnSpacing = 10 };
        identity.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        identity.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        identity.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var accentStrip = new Border
        {
            Width = 3,
            Height = 30,
            CornerRadius = new CornerRadius(2),
            VerticalAlignment = VerticalAlignment.Center,
            Background = BrushOf(accentKey),
        };

        var avatar = new PersonPicture { Width = 30, Height = 30, DisplayName = studentName, VerticalAlignment = VerticalAlignment.Center };
        var nameStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        nameStack.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, studentName, query, fontSize: 13, baseWeight: FontWeights.SemiBold));
        nameStack.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, studentId, query, fontSize: 11.5, baseWeight: FontWeights.Normal, defaultFgKey: "TextFillColorSecondaryBrush", fontFamily: monoFont));

        Grid.SetColumn(accentStrip, 0);
        Grid.SetColumn(avatar, 1);
        Grid.SetColumn(nameStack, 2);
        identity.Children.Add(accentStrip);
        identity.Children.Add(avatar);
        identity.Children.Add(nameStack);
        Grid.SetColumn(identity, 0);
        row.Children.Add(identity);

        var detailsText = EnterpriseVisualHelper.BuildHighlightedText(this, details, query, fontSize: 12.5, defaultFgKey: "TextFillColorSecondaryBrush");
        detailsText.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(detailsText, 1);
        row.Children.Add(detailsText);

        var amountText = new TextBlock
        {
            Text = amount,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            FontFamily = monoFont,
            FontWeight = FontWeights.SemiBold,
            FontSize = 12.5,
        };
        Grid.SetColumn(amountText, 2);
        row.Children.Add(amountText);

        var badge = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 2, 8, 3),
            Background = BrushOf(softKey),
            Child = new TextBlock
            {
                Text = status,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = BrushOf(accentKey),
            },
        };
        Grid.SetColumn(badge, 3);
        row.Children.Add(badge);

        wrapper.Child = row;
        return wrapper;
    }

    private void FinanceListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not FrameworkElement fe || fe.Tag is not int idx)
        {
            return;
        }

        if (_showingRequests && idx >= 0 && idx < _requests.Count)
        {
            ShowRequestInspector(_requests[idx]);
        }
        else if (!_showingRequests && idx >= 0 && idx < _payments.Count)
        {
            ShowPaymentInspector(_payments[idx]);
        }
    }

    private void ShowRequestInspector(TuitionRequestItemDto req)
    {
        _selectedRequest = req;
        DetailAvatar.DisplayName = req.StudentName;
        DetailTitleText.Text = req.StudentName;
        DetailSubtitleText.Text = $"{req.StudentId} · {req.SubmittedAt}";
        DetailAmountText.Text = req.AmountFormatted;
        DetailRefText.Text = string.IsNullOrWhiteSpace(req.ReceiptNumber) ? "—" : req.ReceiptNumber;
        DetailMetaText.Text = req.ConcernType;
        DetailNotesText.Text = string.IsNullOrWhiteSpace(req.Details) ? "No additional notes" : req.Details;

        DetailStatusBadge.Background = BrushOf("KoWarningSoftBrush");
        DetailStatusText.Foreground = BrushOf("KoWarningBrush");
        DetailStatusText.Text = FormatStatus(req.Status);

        RequestActionsPanel.Visibility = req.Status is "pending" or "in_review" ? Visibility.Visible : Visibility.Collapsed;
        FinanceSplitView.IsPaneOpen = true;
    }

    private void ShowPaymentInspector(PaymentItemDto pay)
    {
        _selectedRequest = null;
        DetailAvatar.DisplayName = pay.StudentName;
        DetailTitleText.Text = pay.StudentName;
        DetailSubtitleText.Text = $"{pay.StudentId} · {pay.PaidAt}";
        DetailAmountText.Text = pay.AmountFormatted;
        DetailRefText.Text = pay.ReceiptNumber;
        DetailMetaText.Text = $"{pay.PaymentMethod} · Cashier: {pay.CashierName}";
        DetailNotesText.Text = string.IsNullOrWhiteSpace(pay.Description) ? pay.PrimaryCategoryLabel : pay.Description;

        DetailStatusBadge.Background = BrushOf("KoSuccessSoftBrush");
        DetailStatusText.Foreground = BrushOf("KoSuccessBrush");
        DetailStatusText.Text = pay.Status;

        RequestActionsPanel.Visibility = Visibility.Collapsed;
        FinanceSplitView.IsPaneOpen = true;
    }

    private void CloseDrawerButton_Click(object sender, RoutedEventArgs e)
    {
        FinanceSplitView.IsPaneOpen = false;
    }

    private async void ApproveRequestButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedRequest is null)
        {
            return;
        }

        ApproveRequestButton.IsEnabled = false;
        var res = await _workspaceService.ApproveTuitionRequestAsync(_selectedRequest.Id, "Approved in KoAkademy Desktop");
        ApproveRequestButton.IsEnabled = true;

        ActionFeedbackBar.Severity = res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error;
        ActionFeedbackBar.Message = res.IsSuccess ? "Payment request approved." : (res.ErrorMessage ?? "Approval failed.");
        ActionFeedbackBar.IsOpen = true;

        if (res.IsSuccess)
        {
            await LoadDataAsync(isSoftRefresh: true);
        }
    }

    private async void RejectRequestButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedRequest is null)
        {
            return;
        }

        var reasonBox = new TextBox
        {
            Header = "Reason for returning request",
            PlaceholderText = "e.g. Receipt image is unreadable",
            Width = 340,
        };

        var dialog = new ContentDialog
        {
            Title = "Return Tuition Request",
            Content = reasonBox,
            PrimaryButtonText = "Return",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(reasonBox.Text))
        {
            var res = await _workspaceService.RejectTuitionRequestAsync(_selectedRequest.Id, reasonBox.Text.Trim());
            ActionFeedbackBar.Severity = res.IsSuccess ? InfoBarSeverity.Informational : InfoBarSeverity.Error;
            ActionFeedbackBar.Message = res.IsSuccess ? "Request returned to student." : (res.ErrorMessage ?? "Could not return request.");
            ActionFeedbackBar.IsOpen = true;

            if (res.IsSuccess)
            {
                await LoadDataAsync(isSoftRefresh: true);
            }
        }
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

    private static string FormatStatus(string status) => status switch
    {
        "pending" => "Pending Review",
        "in_review" => "In Review",
        "approved" => "Approved",
        "rejected" => "Returned",
        _ => status,
    };
}
