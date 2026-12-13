using System.Globalization;
using KoAkademyDesktop.Core.Branding;
using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Auth;
using KoAkademyDesktop.Services.Finance;
using KoAkademyDesktop.Services.Hardware;
using KoAkademyDesktop.Services.Notifications;
using KoAkademyDesktop.Services.Resilience;
using KoAkademyDesktop.Services.Sync;
using KoAkademyDesktop.Services.Theming;
using KoAkademyDesktop.Views.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.System;

namespace KoAkademyDesktop.Views.Finance;

public sealed partial class FinancePage : Page
{
    private readonly AdminWorkspaceService _workspaceService;
    private readonly AppSessionContext _session;
    private readonly AppBrandingService _brandingService;
    private readonly ServerProfileService _profileService;
    private readonly DirectPrintService _directPrintService;
    private readonly CashierShiftService _shiftService;
    private readonly CounterSoundService _soundService;
    private readonly AppFeedbackService _feedback;
    private readonly LocalMirrorStore _mirrorStore;
    private readonly DeltaSyncService _deltaSync;

    private string _activeMode = "pos"; // "pos" | "requests" | "payments"
    private bool _hasExplicitNavigationMode;
    private bool _isPostingPayment;
    private List<TuitionRequestItemDto> _requests = [];
    private List<PaymentItemDto> _payments = [];
    private List<StudentItemDto> _posStudents = [];
    private StudentItemDto? _selectedPosStudent;
    private ReceiptPrintPayload? _lastPrintedReceipt;
    private TuitionRequestItemDto? _selectedRequest;
    private PaymentItemDto? _selectedPayment;
    private string? _pendingPosQuery;
    private double? _pendingPosAmount;
    private string? _pendingPosReference;
    private string? _pendingPosPaymentMethod;
    private CancellationTokenSource? _searchDebounceCts;
    private CancellationTokenSource? _posSearchCts;

    public FinancePage()
    {
        InitializeComponent();

        _workspaceService = App.Services.GetRequiredService<AdminWorkspaceService>();
        _session = App.Services.GetRequiredService<AppSessionContext>();
        _brandingService = App.Services.GetRequiredService<AppBrandingService>();
        _profileService = App.Services.GetRequiredService<ServerProfileService>();
        _directPrintService = App.Services.GetRequiredService<DirectPrintService>();
        _shiftService = App.Services.GetRequiredService<CashierShiftService>();
        _soundService = App.Services.GetRequiredService<CounterSoundService>();
        _feedback = App.Services.GetRequiredService<AppFeedbackService>();
        _mirrorStore = App.Services.GetRequiredService<LocalMirrorStore>();
        _deltaSync = App.Services.GetRequiredService<DeltaSyncService>();

        EnterpriseVisualHelper.AttachSmoothOpacityTransition(FinanceListView, 170);

        Loaded += FinancePage_Loaded;
        Unloaded += FinancePage_Unloaded;
        ActualThemeChanged += FinancePage_ActualThemeChanged;
        PreviewKeyDown += FinancePage_PreviewKeyDown;
    }

    private void FinancePage_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_activeMode == "pos")
        {
            return;
        }

        if (e.Key == VirtualKey.Escape && FinanceSplitView.IsPaneOpen)
        {
            FinanceSplitView.IsPaneOpen = false;
            e.Handled = true;
            return;
        }

        if (KeyboardTriageHelper.ShouldIgnoreTriageKey(XamlRoot))
        {
            return;
        }

        var count = _activeMode == "requests" ? _requests.Count : _payments.Count;
        if (count == 0)
        {
            return;
        }

        switch (e.Key)
        {
            case VirtualKey.J:
                KeyboardTriageHelper.MoveListSelection(FinanceListView, count, +1);
                e.Handled = true;
                break;
            case VirtualKey.K:
                KeyboardTriageHelper.MoveListSelection(FinanceListView, count, -1);
                e.Handled = true;
                break;
            case VirtualKey.Enter:
                var idx = FinanceListView.SelectedIndex;
                if (idx >= 0 && idx < count)
                {
                    if (_activeMode == "requests")
                    {
                        ShowRequestInspector(_requests[idx]);
                    }
                    else
                    {
                        ShowPaymentInspector(_payments[idx]);
                    }
                    e.Handled = true;
                }
                break;
        }
    }

    private Brush BrushOf(string key) => ThemeBrushHelper.GetBrush(this, key);

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is CashierPosNavArgs args)
        {
            _hasExplicitNavigationMode = true;
            _pendingPosQuery = args.StudentQuery;
            _pendingPosAmount = args.PrefillAmount;
            _pendingPosReference = args.PrefillReference;
            _pendingPosPaymentMethod = args.PrefillPaymentMethod;
            if (args.OpenPosTab)
            {
                _activeMode = "pos";
            }
        }
    }

    private void FinancePage_ActualThemeChanged(FrameworkElement sender, object args)
    {
        RenderTable();
        RenderPosStudentMatches();
        UpdateChangeAndPreview();
    }

    private async void FinancePage_Loaded(object sender, RoutedEventArgs e)
    {
        _session.ContextChanged += Session_ContextChanged;
        _shiftService.ShiftUpdated += ShiftService_ShiftUpdated;

        var prefs = _profileService.Preferences;
        if (!_hasExplicitNavigationMode && prefs.DefaultFinanceTab is "pos" or "requests" or "payments")
        {
            _activeMode = prefs.DefaultFinanceTab;
        }

        PosAutoPrintCheckBox.IsChecked = prefs.AutoPrintReceiptOnPayment;
        PosKickDrawerCheckBox.IsChecked = prefs.OpenCashDrawerOnCashPayment;
        PosPrinterTargetText.Text = string.IsNullOrWhiteSpace(prefs.DefaultReceiptPrinter)
            ? $"Preview Only ({prefs.ReceiptPaperWidthMm} mm)"
            : $"{prefs.DefaultReceiptPrinter} · {prefs.ReceiptPaperWidthMm} mm";

        SubtitleText.Text = $"{_session.ActiveSchoolDisplay} · {_session.ActiveTermDisplay}";
        RefreshShiftStrip();
        ApplyActiveModeVisibility();

        var initialPosQuery = !string.IsNullOrWhiteSpace(_pendingPosQuery) ? _pendingPosQuery : string.Empty;
        if (!string.IsNullOrWhiteSpace(_pendingPosQuery))
        {
            PosStudentSearchBox.Text = _pendingPosQuery;
            _pendingPosQuery = null;
        }

        var posLoadTask = LoadPosStudentsAsync(initialPosQuery, autoSelectFirst: true);
        var dataLoadTask = LoadDataAsync();
        await posLoadTask;

        ApplyPosPrefillValues(_pendingPosAmount, _pendingPosReference, _pendingPosPaymentMethod);
        _pendingPosAmount = null;
        _pendingPosReference = null;
        _pendingPosPaymentMethod = null;

        await dataLoadTask;
    }

    private void ApplyPosPrefillValues(double? amount, string? reference, string? paymentMethod)
    {
        if (!string.IsNullOrWhiteSpace(paymentMethod))
        {
            for (var i = 0; i < PosPaymentMethodComboBox.Items.Count; i++)
            {
                if (PosPaymentMethodComboBox.Items[i] is ComboBoxItem ci
                    && string.Equals(ci.Content?.ToString(), paymentMethod, StringComparison.OrdinalIgnoreCase))
                {
                    PosPaymentMethodComboBox.SelectedIndex = i;
                    break;
                }
            }
        }

        if (amount is > 0)
        {
            PosAmountBox.Text = amount.Value.ToString("0.00", CultureInfo.InvariantCulture);
        }

        if (!string.IsNullOrWhiteSpace(reference))
        {
            PosReferenceBox.Text = reference.Trim();
        }

        UpdateChangeAndPreview();
    }

    private async void PosScanReceiptOcrButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null)
        {
            return;
        }

        var dlg = new DocumentOcrDialog
        {
            XamlRoot = XamlRoot,
        };
        await dlg.ShowAsync();

        var ocr = dlg.LatestResult;
        if (dlg.RequestedAction == "pos" && ocr is not null)
        {
            var token = ocr.DetectedStudentId ?? ocr.DetectedEmail;
            if (!string.IsNullOrWhiteSpace(token))
            {
                PosStudentSearchBox.Text = token;
                await LoadPosStudentsAsync(token, autoSelectFirst: true);
            }

            ApplyPosPrefillValues(ocr.DetectedAmount, ocr.DetectedReferenceNumber, ocr.DetectedPaymentMethod);
            PosFeedbackBar.Severity = InfoBarSeverity.Informational;
            PosFeedbackBar.Message = $"Pre-filled from OCR scan ({ocr.SourceName}). Verify values before posting.";
            PosFeedbackBar.IsOpen = true;
        }
        else if (dlg.RequestedAction == "verify" && !string.IsNullOrWhiteSpace(dlg.RequestedStudentToken) && App.MainWindowInstance is not null)
        {
            await App.MainWindowInstance.OpenWalkUpScanDialogAsync(dlg.RequestedStudentToken);
        }
    }

    private void FinancePage_Unloaded(object sender, RoutedEventArgs e)
    {
        _searchDebounceCts?.Cancel();
        _posSearchCts?.Cancel();
        _session.ContextChanged -= Session_ContextChanged;
        _shiftService.ShiftUpdated -= ShiftService_ShiftUpdated;
    }

    private void Session_ContextChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(async () =>
        {
            SubtitleText.Text = $"{_session.ActiveSchoolDisplay} · {_session.ActiveTermDisplay}";
            FinanceSplitView.IsPaneOpen = false;
            await Task.WhenAll(
                LoadPosStudentsAsync(PosStudentSearchBox.Text, autoSelectFirst: false),
                LoadDataAsync());
        });
    }

    private void ShiftService_ShiftUpdated(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(RefreshShiftStrip);
    }

    private void RefreshShiftStrip()
    {
        ShiftCountText.Text = _shiftService.TransactionCount.ToString(CultureInfo.InvariantCulture);
        ShiftCashText.Text = $"₱{_shiftService.CashTotal:N2}";
        ShiftTotalText.Text = $"₱{_shiftService.GrandTotal:N2}";
    }

    private async void ModeSelectorBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!IsLoaded)
        {
            return;
        }

        var next = sender.SelectedItem?.Tag?.ToString() ?? "pos";
        if (string.Equals(next, _activeMode, StringComparison.Ordinal))
        {
            return;
        }

        _activeMode = next;
        FinanceSplitView.IsPaneOpen = false;
        ApplyActiveModeVisibility();

        if (_activeMode == "pos")
        {
            SummaryText.Text = "Cashier Counter Ready";
            if (_posStudents.Count == 0)
            {
                await LoadPosStudentsAsync(PosStudentSearchBox.Text, autoSelectFirst: true);
            }
        }
        else
        {
            await LoadDataAsync(isSoftRefresh: true);
        }
    }

    private void ApplyActiveModeVisibility()
    {
        var isPos = _activeMode == "pos";
        CashierPosView.Visibility = isPos ? Visibility.Visible : Visibility.Collapsed;
        LedgerTableContainer.Visibility = isPos ? Visibility.Collapsed : Visibility.Visible;
        PosShiftMetricsStrip.Visibility = isPos ? Visibility.Visible : Visibility.Collapsed;
        SearchBox.Visibility = isPos ? Visibility.Collapsed : Visibility.Visible;
    }

    // ── Cashier POS Counter Logic ───────────────────────────────────────────

    private async void PosStudentSearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput)
        {
            return;
        }

        _posSearchCts?.Cancel();
        _posSearchCts = new CancellationTokenSource();
        var ct = _posSearchCts.Token;

        try
        {
            await Task.Delay(180, ct);
            await LoadPosStudentsAsync(sender.Text.Trim(), autoSelectFirst: false, ct);
        }
        catch (TaskCanceledException)
        {
        }
    }

    private async void PosStudentSearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        await LoadPosStudentsAsync(sender.Text.Trim(), autoSelectFirst: true);
    }

    private async Task LoadPosStudentsAsync(string query, bool autoSelectFirst, CancellationToken ct = default)
    {
        var res = await _workspaceService.GetStudentsAsync(string.IsNullOrWhiteSpace(query) ? null : query, ct);
        if (ct.IsCancellationRequested)
        {
            return;
        }

        _posStudents = res.IsSuccess && res.Data is not null ? res.Data : [];
        RenderPosStudentMatches();

        if (autoSelectFirst && _posStudents.Count > 0)
        {
            var exact = _posStudents.FirstOrDefault(s =>
                string.Equals(s.StudentId, query, StringComparison.OrdinalIgnoreCase)) ?? _posStudents[0];
            SelectPosStudent(exact);
        }
    }

    private void RenderPosStudentMatches()
    {
        PosStudentMatchesList.Items.Clear();
        var query = PosStudentSearchBox.Text.Trim();
        var mono = new FontFamily("Cascadia Mono, Consolas");

        for (var i = 0; i < Math.Min(_posStudents.Count, 8); i++)
        {
            var student = _posStudents[i];
            var isSelected = _selectedPosStudent is not null && string.Equals(student.Id, _selectedPosStudent.Id, StringComparison.Ordinal);

            var row = new Grid
            {
                ColumnSpacing = 10,
                Padding = new Thickness(6, 5, 6, 5),
                Tag = i,
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var avatar = new PersonPicture { Width = 28, Height = 28, DisplayName = student.FullName, VerticalAlignment = VerticalAlignment.Center };
            var info = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, student.FullName, query, fontSize: 12.5, baseWeight: FontWeights.SemiBold));
            info.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, $"{student.StudentId} · {student.Program} · {student.YearLevel}", query, fontSize: 11, defaultFgKey: "TextFillColorSecondaryBrush"));

            var balBadge = new Border
            {
                Padding = new Thickness(7, 2, 7, 2),
                CornerRadius = new CornerRadius(4),
                VerticalAlignment = VerticalAlignment.Center,
                Background = BrushOf(student.Balance > 0 ? "KoWarningSoftBrush" : "KoSuccessSoftBrush"),
                Child = new TextBlock
                {
                    Text = student.Balance > 0 ? student.BalanceFormatted : "Paid",
                    FontFamily = mono,
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = BrushOf(student.Balance > 0 ? "KoWarningBrush" : "KoSuccessBrush"),
                },
            };

            Grid.SetColumn(avatar, 0);
            Grid.SetColumn(info, 1);
            Grid.SetColumn(balBadge, 2);
            row.Children.Add(avatar);
            row.Children.Add(info);
            row.Children.Add(balBadge);

            var border = new Border
            {
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                BorderBrush = isSelected ? BrushOf("KoBrandAccentBrush") : BrushOf("KoHairlineBorderBrush"),
                Background = isSelected ? BrushOf("KoSurfaceSubtleBrush") : new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                Tag = i,
                Child = row,
            };

            PosStudentMatchesList.Items.Add(border);
        }
    }

    private void PosStudentMatchesList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is FrameworkElement fe && fe.Tag is int idx && idx >= 0 && idx < _posStudents.Count)
        {
            SelectPosStudent(_posStudents[idx]);
        }
    }

    private void SelectPosStudent(StudentItemDto student)
    {
        _selectedPosStudent = student;
        PosPostSuccessActions.Visibility = Visibility.Collapsed;
        PosFeedbackBar.IsOpen = false;

        PosStudentAvatar.DisplayName = student.FullName;
        PosStudentNameText.Text = student.FullName;
        PosStudentMetaText.Text = $"{student.StudentId} · {student.ProgramTitle} · {student.YearLevel}";

        var isCleared = student.IsCleared && student.ActiveHoldsCount == 0;
        PosClearanceText.Text = isCleared ? "Cleared" : $"{student.ActiveHoldsCount} Hold{(student.ActiveHoldsCount == 1 ? "" : "s")}";
        PosClearanceBadge.Background = BrushOf(isCleared ? "KoSuccessSoftBrush" : "KoDangerSoftBrush");
        PosClearanceText.Foreground = BrushOf(isCleared ? "KoSuccessBrush" : "KoDangerBrush");

        PosTuitionText.Text = student.TuitionFormatted;
        PosPaidText.Text = student.PaidFormatted;
        PosBalanceText.Text = student.BalanceFormatted;
        PosPaymentProgressBar.Value = student.PaidPercent;

        if (student.Balance > 0)
        {
            PosAmountBox.Text = student.Balance.ToString("0.00", CultureInfo.InvariantCulture);
            PosTenderedBox.Text = string.Empty;
        }
        else
        {
            PosAmountBox.Text = string.Empty;
        }

        RenderPosStudentMatches();
        UpdateChangeAndPreview();
    }

    private void PresetAmount_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedPosStudent is null || sender is not Button btn || btn.Tag is not string tag)
        {
            return;
        }

        var amount = tag switch
        {
            "full" => _selectedPosStudent.Balance,
            "half" => Math.Round(_selectedPosStudent.Balance / 2.0, 2),
            "5000" => 5000.00,
            "2500" => 2500.00,
            _ => _selectedPosStudent.Balance,
        };

        if (amount > 0)
        {
            PosAmountBox.Text = amount.ToString("0.00", CultureInfo.InvariantCulture);
            UpdateChangeAndPreview();
        }
    }

    private void PosPaymentMethodComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        var method = GetSelectedPaymentMethod();
        var isCash = string.Equals(method, "Cash", StringComparison.OrdinalIgnoreCase);
        PosTenderedBox.IsEnabled = isCash;
        PosKickDrawerCheckBox.IsEnabled = isCash;
        PosReferenceBox.Header = isCash ? "Reference Number (Optional for Cash)" : $"{method} Reference / Trace No.";

        if (!isCash)
        {
            PosTenderedBox.Text = string.Empty;
        }

        UpdateChangeAndPreview();
    }

    private void PosAmountOrTender_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateChangeAndPreview();
    }

    private string GetSelectedPaymentMethod() =>
        (PosPaymentMethodComboBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Cash";

    private static double ParsePeso(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return 0;
        }

        var cleaned = raw.Replace("₱", string.Empty).Replace(",", string.Empty).Trim();
        return double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out var val) && val > 0
            ? Math.Round(val, 2)
            : 0;
    }

    private void UpdateChangeAndPreview()
    {
        var amount = ParsePeso(PosAmountBox.Text);
        var method = GetSelectedPaymentMethod();
        var isCash = string.Equals(method, "Cash", StringComparison.OrdinalIgnoreCase);
        var tendered = isCash ? ParsePeso(PosTenderedBox.Text) : 0;

        if (isCash && tendered > 0)
        {
            var diff = Math.Round(tendered - amount, 2);
            if (diff < 0)
            {
                PosChangeLabel.Text = "SHORT BY";
                PosChangeAmountText.Text = $"₱{Math.Abs(diff):N2}";
                PosChangeAmountText.Foreground = BrushOf("KoDangerBrush");
                PosChangeBanner.BorderBrush = BrushOf("KoDangerBrush");
            }
            else
            {
                PosChangeLabel.Text = "CHANGE DUE";
                PosChangeAmountText.Text = $"₱{diff:N2}";
                PosChangeAmountText.Foreground = BrushOf("KoSuccessBrush");
                PosChangeBanner.BorderBrush = BrushOf("KoSuccessBrush");
            }
        }
        else
        {
            PosChangeLabel.Text = isCash ? "EXACT CASH / CHANGE DUE" : $"{method.ToUpperInvariant()} EXACT TENDER";
            PosChangeAmountText.Text = "₱0.00";
            PosChangeAmountText.Foreground = BrushOf("TextFillColorPrimaryBrush");
            PosChangeBanner.BorderBrush = BrushOf("KoHairlineBorderBrush");
        }

        var balAfter = _selectedPosStudent is not null
            ? Math.Max(0, Math.Round(_selectedPosStudent.Balance - amount, 2))
            : 0;
        PosBalanceAfterText.Text = $"₱{balAfter:N2}";

        if (_selectedPosStudent is not null && amount > 0)
        {
            var previewPayload = BuildReceiptPayload(
                receiptNumber: "OR-PREVIEW",
                student: _selectedPosStudent,
                amount: amount,
                method: method,
                tendered: isCash && tendered > 0 ? tendered : (double?)null,
                changeDue: isCash && tendered >= amount && tendered > 0 ? Math.Round(tendered - amount, 2) : (double?)null,
                balanceAfter: balAfter);
            PosReceiptPreviewText.Text = _directPrintService.BuildReceiptTextPreview(previewPayload);
        }
        else
        {
            PosReceiptPreviewText.Text = "Select a student and enter an amount to preview the Official Receipt...";
        }
    }

    private ReceiptPrintPayload BuildReceiptPayload(
        string receiptNumber,
        StudentItemDto student,
        double amount,
        string method,
        double? tendered,
        double? changeDue,
        double balanceAfter) =>
        new(
            InstitutionName: _brandingService.CurrentAppName,
            CampusName: _session.ActiveSchoolDisplay,
            TermLabel: _session.ActiveTermDisplay,
            ReceiptNumber: receiptNumber,
            PaidAt: DateTimeOffset.Now,
            CashierName: ResolveEffectiveCashierSignature(),
            StudentName: student.FullName,
            StudentId: student.StudentId,
            Program: $"{student.Program} · {student.YearLevel}",
            PaymentMethod: method,
            ReferenceNumber: ReadOptionalPosText(PosReferenceBox.Text),
            AmountPaid: amount,
            CashTendered: tendered,
            ChangeDue: changeDue,
            BalanceAfter: balanceAfter,
            Remarks: ReadOptionalPosText(PosRemarksBox.Text));

    private static string? ReadOptionalPosText(string text) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private async void PostPaymentAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (_activeMode == "pos")
        {
            args.Handled = true;
            await ExecutePosPaymentAsync();
        }
    }

    private async void PosPostPaymentButton_Click(object sender, RoutedEventArgs e)
    {
        await ExecutePosPaymentAsync();
    }

    private async Task ExecutePosPaymentAsync()
    {
        if (_isPostingPayment)
        {
            return;
        }

        if (_selectedPosStudent is null)
        {
            ShowPosFeedback("Select or scan a student before posting a payment.", InfoBarSeverity.Warning);
            return;
        }

        var amount = ParsePeso(PosAmountBox.Text);
        if (amount <= 0)
        {
            ShowPosFeedback("Enter a valid payment amount greater than ₱0.00.", InfoBarSeverity.Warning);
            return;
        }

        _isPostingPayment = true;
        try
        {
            await ExecutePosPaymentBodyAsync(amount);
        }
        finally
        {
            _isPostingPayment = false;
        }
    }

    private async Task ExecutePosPaymentBodyAsync(double amount)
    {
        if (_selectedPosStudent is not { } posStudent)
        {
            ShowPosFeedback("Select or scan a student before posting a payment.", InfoBarSeverity.Warning);
            return;
        }

        var method = GetSelectedPaymentMethod();
        var isCash = string.Equals(method, "Cash", StringComparison.OrdinalIgnoreCase);
        var tendered = isCash ? ParsePeso(PosTenderedBox.Text) : 0;
        if (isCash && tendered > 0 && tendered < amount)
        {
            ShowPosFeedback($"Cash tendered (₱{tendered:N2}) is less than the payment amount (₱{amount:N2}).", InfoBarSeverity.Error);
            return;
        }

        PosPostPaymentButton.IsEnabled = false;
        PosPostSpinner.IsActive = true;
        PosPostSpinner.Visibility = Visibility.Visible;
        PosPostButtonLabel.Text = "Posting Payment...";

        try
        {
            // The cashier can select or edit another draft while the request is in flight.
            var postingContext = _session.Context;
            var isDemo = _session.IsDemoPreview;
            var draft = BuildReceiptPayload(
                receiptNumber: "OR-PREVIEW",
                student: posStudent,
                amount: amount,
                method: method,
                tendered: isCash && tendered > 0 ? tendered : null,
                changeDue: null,
                balanceAfter: Math.Max(0, Math.Round(posStudent.Balance - amount, 2)));
            var submission = new PosPaymentReceiptSubmission(
                posStudent.Id,
                draft,
                AutoPrint: PosAutoPrintCheckBox.IsChecked == true,
                KickDrawer: PosKickDrawerCheckBox.IsChecked == true);
            var req = new RecordPaymentRequest(
                StudentQuery: submission.Draft.StudentId,
                Amount: submission.Draft.AmountPaid,
                PaymentMethod: submission.Draft.PaymentMethod,
                ReferenceNumber: submission.Draft.ReferenceNumber,
                Remarks: submission.Draft.Remarks ?? $"Counter POS payment via {BrandConfig.AppName}");

            var res = await _workspaceService.RecordPaymentAsync(req);
            if (!res.IsSuccess || res.Data is null)
            {
                _soundService.PlayError();
                ShowPosFeedback(res.ErrorMessage ?? "Payment could not be recorded.", InfoBarSeverity.Error);
                return;
            }

            _soundService.PlaySuccess();

            var recorded = res.Data;
            _shiftService.RecordTransaction(
                recorded.ReceiptNumber,
                recorded.StudentName,
                recorded.StudentId,
                recorded.PaymentMethod,
                recorded.Amount,
                req.ReferenceNumber);

            var postedReceipt = submission.Complete(recorded, isDemo);
            _lastPrintedReceipt = postedReceipt;
            var sameStudent = submission.MatchesStudent(recorded);
            var sameContext = ReferenceEquals(postingContext, _session.Context);
            var currentStudent = _selectedPosStudent;
            var updateCurrentStudent = sameContext && submission.CanUpdateBalance(currentStudent, recorded);
            var sameDraft = updateCurrentStudent
                && ParsePeso(PosAmountBox.Text) == draft.AmountPaid
                && GetSelectedPaymentMethod() == draft.PaymentMethod
                && (isCash ? ParsePeso(PosTenderedBox.Text) : 0) == tendered
                && ReadOptionalPosText(PosReferenceBox.Text) == draft.ReferenceNumber
                && ReadOptionalPosText(PosRemarksBox.Text) == draft.Remarks;
            if (sameDraft)
            {
                PosReceiptPreviewText.Text = _directPrintService.BuildReceiptTextPreview(postedReceipt);
            }
            PosPostSuccessActions.Visibility = Visibility.Visible;

            App.Services.GetRequiredService<WorkstationActivityService>().Record(
                category: "payment",
                title: $"Collected ₱{recorded.Amount:N2} · {recorded.ReceiptNumber}",
                subtitle: $"{recorded.StudentName} ({recorded.StudentId}) · {recorded.PaymentMethod}",
                routeTag: "finance",
                receiptPayload: postedReceipt);

            var printNote = string.Empty;
            if (!sameStudent)
            {
                printNote = " · Server returned a different student ID. Verify the posted receipt before reprinting.";
            }
            else if (submission.AutoPrint && _directPrintService.HasDefaultReceiptPrinter)
            {
                var shouldKick = submission.ShouldKickDrawer(recorded);
                var printRes = await Task.Run(() => _directPrintService.PrintThermalReceipt(
                    postedReceipt,
                    kickCashDrawer: shouldKick));
                printNote = printRes.IsSuccess
                    ? $" · Printed to {printRes.PrinterName}"
                    : $" · Print warning: {printRes.Message}";
            }
            else if (submission.ShouldKickDrawer(recorded) && _directPrintService.HasDefaultReceiptPrinter)
            {
                _ = Task.Run(() => _directPrintService.KickCashDrawer());
            }

            if (updateCurrentStudent && currentStudent is not null)
            {
                var updated = currentStudent with { Balance = recorded.BalanceAfter };
                _selectedPosStudent = updated;
                PosBalanceText.Text = updated.BalanceFormatted;
                PosPaidText.Text = updated.PaidFormatted;
                PosPaymentProgressBar.Value = updated.PaidPercent;
                if (sameDraft)
                {
                    PosBalanceAfterText.Text = $"₱{recorded.BalanceAfter:N2}";
                }
                else
                {
                    UpdateChangeAndPreview();
                }
            }

            if (sameContext)
            {
                PatchPosStudentBalanceOptimistically(recorded.StudentId, recorded.BalanceAfter);
            }

            ShowPosFeedback(
                $"Posted {recorded.ReceiptNumber} for {recorded.StudentId} · ₱{recorded.Amount:N2} ({recorded.PaymentMethod}). Remaining balance: ₱{recorded.BalanceAfter:N2}{printNote}",
                sameStudent ? InfoBarSeverity.Success : InfoBarSeverity.Warning);

            if (updateCurrentStudent)
            {
                var refreshQuery = PosStudentSearchBox.Text.Trim();
                _ = LoadPosStudentsAsync(refreshQuery, autoSelectFirst: false);
            }
        }
        finally
        {
            PosPostSpinner.IsActive = false;
            PosPostSpinner.Visibility = Visibility.Collapsed;
            PosPostButtonLabel.Text = "Post Payment & Print OR  (F9)";
            PosPostPaymentButton.IsEnabled = true;
        }
    }

    private async void PosReprintOrButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastPrintedReceipt is null)
        {
            return;
        }

        var receiptToPrint = _lastPrintedReceipt;
        var res = await Task.Run(() => _directPrintService.PrintThermalReceipt(receiptToPrint, kickCashDrawer: false));
        ShowPosFeedback(res.Message, res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
    }

    private void PosNextStudentButton_Click(object sender, RoutedEventArgs e)
    {
        _selectedPosStudent = null;
        PosStudentSearchBox.Text = string.Empty;
        PosAmountBox.Text = string.Empty;
        PosTenderedBox.Text = string.Empty;
        PosReferenceBox.Text = string.Empty;
        PosRemarksBox.Text = string.Empty;
        PosPostSuccessActions.Visibility = Visibility.Collapsed;
        PosFeedbackBar.IsOpen = false;
        PosStudentNameText.Text = "Select a student to collect payment";
        PosStudentMetaText.Text = "Scan a Student ID or pick from the list above";
        PosTuitionText.Text = "₱0.00";
        PosPaidText.Text = "₱0.00";
        PosBalanceText.Text = "₱0.00";
        PosPaymentProgressBar.Value = 0;
        UpdateChangeAndPreview();
        PosStudentSearchBox.Focus(FocusState.Programmatic);
    }

    private string ResolveEffectiveCashierSignature()
    {
        var prefs = _profileService.Preferences;
        var baseName = !string.IsNullOrWhiteSpace(prefs.ReceiptCashierDisplayName)
            ? prefs.ReceiptCashierDisplayName.Trim()
            : (_session.User?.Name ?? "Cashier");

        return string.IsNullOrWhiteSpace(prefs.CounterWindowLabel)
            ? baseName
            : $"{baseName} ({prefs.CounterWindowLabel.Trim()})";
    }

    private void ShowPosFeedback(string message, InfoBarSeverity severity)
    {
        PosFeedbackBar.Severity = severity;
        PosFeedbackBar.Message = message;
        PosFeedbackBar.IsOpen = true;
        _feedback.Show(severity, message, severity switch
        {
            InfoBarSeverity.Success => "Cashier POS",
            InfoBarSeverity.Error => "Payment Failed",
            InfoBarSeverity.Warning => "Cashier Notice",
            _ => "Finance Update",
        });
    }

    private void PatchPosStudentBalanceOptimistically(string? studentId, double balanceAfter)
    {
        if (string.IsNullOrWhiteSpace(studentId) || _posStudents.Count == 0)
        {
            return;
        }

        var changed = false;
        for (var i = 0; i < _posStudents.Count; i++)
        {
            var s = _posStudents[i];
            if (string.Equals(s.StudentId, studentId, StringComparison.OrdinalIgnoreCase))
            {
                _posStudents[i] = s with { Balance = balanceAfter };
                changed = true;
            }
        }

        if (changed)
        {
            RenderPosStudentMatches();
        }
    }

    private string? LookupLocalMirrorStudentName(string studentQuery)
    {
        try
        {
            var scopeKey = _deltaSync.CurrentScopeKey;
            if (string.IsNullOrWhiteSpace(scopeKey) || string.IsNullOrWhiteSpace(studentQuery))
            {
                return null;
            }

            var hits = _mirrorStore.Search(scopeKey, studentQuery, maxTotal: 3, kindFilter: "Student");
            if (hits.Count == 0)
            {
                return null;
            }

            var exact = hits.FirstOrDefault(h =>
                string.Equals(h.PrimaryCode, studentQuery, StringComparison.OrdinalIgnoreCase)
                || string.Equals(h.Title, studentQuery, StringComparison.OrdinalIgnoreCase));
            var chosen = exact ?? hits[0];
            return string.IsNullOrWhiteSpace(chosen.Title) ? null : chosen.Title;
        }
        catch
        {
            return null;
        }
    }

    private async void BatchPaymentsButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null)
        {
            return;
        }

        var mono = new FontFamily("Cascadia Mono, Consolas");
        var initialText = string.Empty;
        try
        {
            var clip = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
            if (clip.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Text))
            {
                var text = await clip.GetTextAsync();
                if (!string.IsNullOrWhiteSpace(text) && (text.Contains('\t') || text.Contains(',')) && text.Contains('\n'))
                {
                    initialText = text;
                }
            }
        }
        catch
        {
            // Clipboard unavailable; user can paste manually
        }

        var hintText = new TextBlock
        {
            Text = "Paste rows from Excel, GCash, or bank deposit sheets (Student ID, Amount, Method?, Reference?, Remarks?). Student names resolve instantly from the local mirror.",
            FontSize = 11.5,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
        };

        var defaultMethodCombo = new ComboBox
        {
            Header = "Default Payment Method (when column is omitted)",
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        foreach (var item in new[] { "Bank Transfer", "GCash", "Maya", "Cash", "Check", "Credit Card", "Debit Card" })
        {
            defaultMethodCombo.Items.Add(new ComboBoxItem { Content = item });
        }
        defaultMethodCombo.SelectedIndex = 0;

        var pasteBox = new TextBox
        {
            Header = "Batch Payment Rows (Tab, CSV, or Semicolon)",
            AcceptsReturn = true,
            Height = 165,
            FontFamily = mono,
            FontSize = 11.5,
            TextWrapping = TextWrapping.NoWrap,
            PlaceholderText = "2026-0001\t5000.00\tGCash\tGC-901234\tMidterm\n2026-0002\t₱12,500.00\tBank Transfer\tBDO-88211\tFull Tuition",
            Text = initialText,
        };
        ScrollViewer.SetVerticalScrollBarVisibility(pasteBox, ScrollBarVisibility.Auto);
        ScrollViewer.SetHorizontalScrollBarVisibility(pasteBox, ScrollBarVisibility.Auto);

        var summaryBar = new InfoBar
        {
            IsClosable = false,
            IsOpen = false,
        };

        var batchProgressBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 1,
            Value = 0,
            Visibility = Visibility.Collapsed,
        };

        var previewPanel = new StackPanel { Spacing = 3 };
        var previewScroll = new ScrollViewer
        {
            MaxHeight = 165,
            Content = previewPanel,
            Visibility = Visibility.Collapsed,
        };

        PosBatchParseResult latestParse = new(false, Array.Empty<PosBatchPaymentRow>(), Array.Empty<PosBatchParseIssue>());
        var batchFinished = false;
        var postedCount = 0;
        var postedTotal = 0.0;
        var failedCount = 0;

        var dialog = new ContentDialog
        {
            Title = "Batch Payment Import",
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
            PrimaryButtonText = "Post Batch",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
            Content = new StackPanel
            {
                Spacing = 10,
                MinWidth = 540,
                Children = { hintText, defaultMethodCombo, pasteBox, summaryBar, batchProgressBar, previewScroll },
            },
        };

        string GetDefaultMethod() =>
            (defaultMethodCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Bank Transfer";

        void RefreshPreview()
        {
            if (batchFinished)
            {
                return;
            }

            latestParse = PosBatchPaymentParser.Parse(pasteBox.Text, GetDefaultMethod());
            previewPanel.Children.Clear();

            var count = latestParse.ValidRows.Count;
            dialog.IsPrimaryButtonEnabled = count > 0;
            dialog.PrimaryButtonText = count > 0 ? $"Post {count} Payment{(count == 1 ? "" : "s")}" : "Post Batch";

            if (string.IsNullOrWhiteSpace(pasteBox.Text))
            {
                summaryBar.IsOpen = false;
                previewScroll.Visibility = Visibility.Collapsed;
                return;
            }

            var headerNote = latestParse.SkippedHeaderRow ? " · header skipped" : string.Empty;
            var issueNote = latestParse.Issues.Count > 0 ? $" · {latestParse.Issues.Count} invalid" : string.Empty;
            summaryBar.Message = $"{count} valid row(s) · Total ₱{latestParse.TotalAmount:N2}{headerNote}{issueNote}";
            summaryBar.Severity = count == 0
                ? InfoBarSeverity.Warning
                : latestParse.Issues.Count > 0
                    ? InfoBarSeverity.Informational
                    : InfoBarSeverity.Success;
            summaryBar.IsOpen = true;

            foreach (var row in latestParse.ValidRows.Take(8))
            {
                var resolvedName = LookupLocalMirrorStudentName(row.StudentQuery);
                var nameTag = string.IsNullOrWhiteSpace(resolvedName) ? "server lookup" : resolvedName;
                var refTag = string.IsNullOrWhiteSpace(row.ReferenceNumber) ? string.Empty : $" · Ref {row.ReferenceNumber}";
                previewPanel.Children.Add(new TextBlock
                {
                    Text = $"✓ {row.StudentQuery} ({nameTag})  →  ₱{row.Amount:N2} · {row.PaymentMethod}{refTag}",
                    FontFamily = mono,
                    FontSize = 11,
                    Foreground = BrushOf("KoSuccessBrush"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
            }

            if (latestParse.ValidRows.Count > 8)
            {
                previewPanel.Children.Add(new TextBlock
                {
                    Text = $"… and {latestParse.ValidRows.Count - 8} more valid payment row(s).",
                    FontSize = 11,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                });
            }

            foreach (var issue in latestParse.Issues.Take(6))
            {
                previewPanel.Children.Add(new TextBlock
                {
                    Text = $"Line {issue.LineNumber}: {issue.Reason}",
                    FontSize = 11,
                    Foreground = BrushOf("KoDangerBrush"),
                    TextWrapping = TextWrapping.Wrap,
                });
            }

            previewScroll.Visibility = previewPanel.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        pasteBox.TextChanged += (_, _) => RefreshPreview();
        defaultMethodCombo.SelectionChanged += (_, _) => RefreshPreview();
        RefreshPreview();

        dialog.PrimaryButtonClick += async (_, args) =>
        {
            if (latestParse.ValidRows.Count == 0 || batchFinished)
            {
                return;
            }

            var deferral = args.GetDeferral();
            var rowsToPost = latestParse.ValidRows;
            var postingContext = _session.Context;
            var activityService = App.Services.GetRequiredService<WorkstationActivityService>();

            dialog.IsPrimaryButtonEnabled = false;
            pasteBox.IsEnabled = false;
            defaultMethodCombo.IsEnabled = false;
            batchProgressBar.Maximum = rowsToPost.Count;
            batchProgressBar.Value = 0;
            batchProgressBar.Visibility = Visibility.Visible;
            previewPanel.Children.Clear();
            previewScroll.Visibility = Visibility.Visible;

            var failedLines = new List<string>();
            try
            {
                for (var i = 0; i < rowsToPost.Count; i++)
                {
                    var row = rowsToPost[i];
                    summaryBar.Severity = InfoBarSeverity.Informational;
                    summaryBar.Message = $"Posting payment {i + 1} of {rowsToPost.Count}: {row.StudentQuery} (₱{row.Amount:N2})...";
                    summaryBar.IsOpen = true;

                    var req = new RecordPaymentRequest(
                        StudentQuery: row.StudentQuery,
                        Amount: row.Amount,
                        PaymentMethod: row.PaymentMethod,
                        ReferenceNumber: row.ReferenceNumber,
                        Remarks: row.Remarks ?? $"Batch POS import via {BrandConfig.AppName}");

                    var res = await _workspaceService.RecordPaymentAsync(req);
                    batchProgressBar.Value = i + 1;

                    if (res.IsSuccess && res.Data is { } recorded)
                    {
                        postedCount++;
                        postedTotal = Math.Round(postedTotal + recorded.Amount, 2);

                        _shiftService.RecordTransaction(
                            recorded.ReceiptNumber,
                            recorded.StudentName,
                            recorded.StudentId,
                            recorded.PaymentMethod,
                            recorded.Amount,
                            req.ReferenceNumber);

                        activityService.Record(
                            category: "payment",
                            title: $"Batch ₱{recorded.Amount:N2} · {recorded.ReceiptNumber}",
                            subtitle: $"{recorded.StudentName} ({recorded.StudentId}) · {recorded.PaymentMethod}",
                            routeTag: "finance");

                        if (ReferenceEquals(postingContext, _session.Context))
                        {
                            PatchPosStudentBalanceOptimistically(recorded.StudentId, recorded.BalanceAfter);
                            if (_selectedPosStudent is not null
                                && string.Equals(_selectedPosStudent.StudentId, recorded.StudentId, StringComparison.OrdinalIgnoreCase))
                            {
                                var updated = _selectedPosStudent with { Balance = recorded.BalanceAfter };
                                _selectedPosStudent = updated;
                                PosBalanceText.Text = updated.BalanceFormatted;
                                PosPaidText.Text = updated.PaidFormatted;
                                PosPaymentProgressBar.Value = updated.PaidPercent;
                            }
                        }

                        previewPanel.Children.Add(new TextBlock
                        {
                            Text = $"✓ Line {row.LineNumber}: {recorded.ReceiptNumber} · {recorded.StudentId} · ₱{recorded.Amount:N2} (Bal ₱{recorded.BalanceAfter:N2})",
                            FontFamily = mono,
                            FontSize = 11,
                            Foreground = BrushOf("KoSuccessBrush"),
                            TextTrimming = TextTrimming.CharacterEllipsis,
                        });
                    }
                    else
                    {
                        failedCount++;
                        var reason = res.ErrorMessage ?? "Could not record payment.";
                        failedLines.Add($"Line {row.LineNumber} ({row.StudentQuery}): {reason}");
                        previewPanel.Children.Add(new TextBlock
                        {
                            Text = $"✕ Line {row.LineNumber}: {row.StudentQuery} · {reason}",
                            FontSize = 11,
                            Foreground = BrushOf("KoDangerBrush"),
                            TextWrapping = TextWrapping.Wrap,
                        });
                    }
                }

                batchFinished = true;
                if (failedCount == 0)
                {
                    _soundService.PlaySuccess();
                }
                else
                {
                    _soundService.PlayError();
                    // Keep dialog open so the cashier can inspect which specific rows failed
                    args.Cancel = true;
                    summaryBar.Severity = postedCount > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Error;
                    summaryBar.Message = $"Batch finished: {postedCount} posted (₱{postedTotal:N2}), {failedCount} failed. Review errors below.";
                    dialog.CloseButtonText = "Done";
                }
            }
            finally
            {
                deferral.Complete();
            }
        };

        await dialog.ShowAsync();

        if (postedCount > 0)
        {
            var sev = failedCount == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning;
            var msg = failedCount == 0
                ? $"Batch posted {postedCount} payment(s) totaling ₱{postedTotal:N2}."
                : $"Batch posted {postedCount} payment(s) (₱{postedTotal:N2}); {failedCount} row(s) failed.";
            ShowPosFeedback(msg, sev);

            if (_activeMode == "pos")
            {
                _ = LoadPosStudentsAsync(PosStudentSearchBox.Text.Trim(), autoSelectFirst: false);
            }
            else
            {
                _ = LoadDataAsync(isSoftRefresh: true);
            }
        }
    }

    private async void ShiftXReadingButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null)
        {
            return;
        }

        var xText = _shiftService.BuildXReadingText(
            _brandingService.CurrentAppName,
            ResolveEffectiveCashierSignature(),
            _session.ActiveTermDisplay,
            _profileService.Preferences.ReceiptPaperWidthMm);

        var dialog = new ContentDialog
        {
            Title = "Cashier Shift Reconciliation (X-Reading)",
            Content = new ScrollViewer
            {
                MaxHeight = 440,
                Content = new TextBlock
                {
                    Text = xText,
                    FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                    FontSize = 12,
                    IsTextSelectionEnabled = true,
                },
            },
            PrimaryButtonText = _directPrintService.HasDefaultReceiptPrinter ? "Print X-Reading Slip" : "Copy Summary",
            SecondaryButtonText = "Reset Shift",
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };

        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary)
        {
            if (_directPrintService.HasDefaultReceiptPrinter)
            {
                var printRes = _directPrintService.PrintRawTextSlip("Cashier Shift X-Reading", xText);
                ShowPosFeedback(printRes.Message, printRes.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
            }
            else
            {
                var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                dp.SetText(xText);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
                ShowPosFeedback("Copied Shift X-Reading summary to clipboard.", InfoBarSeverity.Informational);
            }
        }
        else if (result == ContentDialogResult.Secondary)
        {
            if (await ActionModalHelper.ConfirmAsync(
                XamlRoot,
                "Reset Cashier Shift?",
                "Reset all local shift totals and receipt counters to ₱0.00 for a new shift?",
                "Reset Shift",
                consequenceNote: "Print or copy your X-Reading slip first if you need a reconciliation copy.",
                isDanger: true))
            {
                _shiftService.ResetShift();
                ShowPosFeedback("Cashier shift counters reset for new shift.", InfoBarSeverity.Informational);
            }
        }
    }

    private async void KickDrawerButton_Click(object sender, RoutedEventArgs e)
    {
        var res = await Task.Run(() => _directPrintService.KickCashDrawer());
        ShowPosFeedback(res.Message, res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
    }

    // ── Tuition Requests & Payments Ledger ──────────────────────────────────

    private async Task LoadDataAsync(bool isSoftRefresh = false, CancellationToken ct = default, bool preserveActionBar = false)
    {
        if (_activeMode == "pos")
        {
            SummaryText.Text = $"{_shiftService.TransactionCount} shift ORs · ₱{_shiftService.GrandTotal:N2}";
            return;
        }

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
        if (!preserveActionBar)
        {
            ActionFeedbackBar.IsOpen = false;
        }

        if (_activeMode == "requests")
        {
            var result = await _workspaceService.GetTuitionRequestsAsync("open", SearchBox.Text, ct);
            if (ct.IsCancellationRequested) return;
            if (!result.IsSuccess)
            {
                _feedback.ShowError("Tuition Requests Load Failed", result.ErrorMessage ?? "Could not fetch open tuition requests.");
            }
            _requests = result.IsSuccess && result.Data?.Requests is not null ? result.Data.Requests : [];
            SummaryText.Text = $"{_requests.Count:N0} open {(_requests.Count == 1 ? "request" : "requests")}";
        }
        else
        {
            var result = await _workspaceService.GetPaymentsAsync(SearchBox.Text, ct);
            if (ct.IsCancellationRequested) return;
            if (!result.IsSuccess)
            {
                _feedback.ShowError("Payments Load Failed", result.ErrorMessage ?? "Could not fetch payments ledger.");
            }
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

        if (_activeMode == "requests")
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
        else if (_activeMode == "payments")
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

        if (_activeMode == "requests" && idx >= 0 && idx < _requests.Count)
        {
            ShowRequestInspector(_requests[idx]);
        }
        else if (_activeMode == "payments" && idx >= 0 && idx < _payments.Count)
        {
            ShowPaymentInspector(_payments[idx]);
        }
    }

    private void ShowRequestInspector(TuitionRequestItemDto req)
    {
        _selectedRequest = req;
        _selectedPayment = null;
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
        PaymentActionsPanel.Visibility = Visibility.Collapsed;
        FinanceSplitView.IsPaneOpen = true;
    }

    private void ShowPaymentInspector(PaymentItemDto pay)
    {
        _selectedRequest = null;
        _selectedPayment = pay;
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
        PaymentActionsPanel.Visibility = Visibility.Visible;
        FinanceSplitView.IsPaneOpen = true;
    }

    private async void ReprintLedgerReceiptButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedPayment is null)
        {
            return;
        }

        var receipt = new ReceiptPrintPayload(
            InstitutionName: _brandingService.CurrentAppName,
            CampusName: _session.ActiveSchoolDisplay,
            TermLabel: _session.ActiveTermDisplay,
            ReceiptNumber: _selectedPayment.ReceiptNumber,
            PaidAt: DateTimeOffset.Now,
            CashierName: _selectedPayment.CashierName,
            StudentName: _selectedPayment.StudentName,
            StudentId: _selectedPayment.StudentId,
            Program: _selectedPayment.PrimaryCategoryLabel,
            PaymentMethod: _selectedPayment.PaymentMethod,
            ReferenceNumber: _selectedPayment.ReceiptNumber,
            AmountPaid: _selectedPayment.Amount,
            CashTendered: null,
            ChangeDue: null,
            BalanceAfter: null,
            Remarks: $"REPRINT · {_selectedPayment.Description}");

        if (!_directPrintService.HasDefaultReceiptPrinter && XamlRoot is not null)
        {
            var dlg = new ContentDialog
            {
                Title = $"Thermal OR Reprint Preview · {_selectedPayment.ReceiptNumber}",
                Content = new ScrollViewer
                {
                    MaxHeight = 420,
                    Content = new TextBlock
                    {
                        Text = _directPrintService.BuildReceiptTextPreview(receipt),
                        FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                        FontSize = 12,
                        IsTextSelectionEnabled = true,
                    },
                },
                CloseButtonText = "Close",
                XamlRoot = XamlRoot,
            };
            await dlg.ShowAsync();
            return;
        }

        var res = await Task.Run(() => _directPrintService.PrintThermalReceipt(receipt, kickCashDrawer: false));
        ActionFeedbackBar.Severity = res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Warning;
        ActionFeedbackBar.Message = res.Message;
        ActionFeedbackBar.IsOpen = true;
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

        var req = _selectedRequest;
        RejectRequestButton.IsEnabled = false;
        try
        {
            await ActionModalHelper.RunButtonBusyAsync(ApproveRequestButton, "Approving...", async () =>
            {
                using var progress = _feedback.BeginProgress("Approving Request", $"Approving tuition payment for {req.StudentName}...");
                var res = await _workspaceService.ApproveTuitionRequestAsync(req.Id, $"Approved in {BrandConfig.AppName}");
                if (res.IsSuccess)
                {
                    var ok = res.Data ?? $"Approved payment request for {req.StudentName}.";
                    progress.CompleteSuccess("Request Approved", ok);
                    ActionFeedbackBar.Severity = InfoBarSeverity.Success;
                    ActionFeedbackBar.Message = ok;
                    ActionFeedbackBar.IsOpen = true;
                    FinanceSplitView.IsPaneOpen = false;
                    await LoadDataAsync(isSoftRefresh: true, preserveActionBar: true);
                }
                else
                {
                    var err = res.ErrorMessage ?? "Approval failed.";
                    progress.CompleteError("Approval Failed", err);
                    ActionFeedbackBar.Severity = InfoBarSeverity.Error;
                    ActionFeedbackBar.Message = err;
                    ActionFeedbackBar.IsOpen = true;
                }
            });
        }
        finally
        {
            RejectRequestButton.IsEnabled = true;
        }
    }

    private async void RejectRequestButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedRequest is null)
        {
            return;
        }

        var req = _selectedRequest;
        var reason = await ActionModalHelper.PromptReasonAsync(
            XamlRoot,
            $"Return Tuition Request · {req.StudentName}",
            "Explain why this payment request is being returned so the student can resubmit.",
            "Return Request",
            "e.g. Receipt image is unreadable or amount mismatch",
            minLength: 3,
            isDanger: true);
        if (reason is null)
        {
            return;
        }

        ApproveRequestButton.IsEnabled = false;
        try
        {
            await ActionModalHelper.RunButtonBusyAsync(RejectRequestButton, "Returning...", async () =>
            {
                using var progress = _feedback.BeginProgress("Returning Request", $"Returning payment request to {req.StudentName}...");
                var res = await _workspaceService.RejectTuitionRequestAsync(req.Id, reason);
                if (res.IsSuccess)
                {
                    var ok = res.Data ?? $"Returned payment request to {req.StudentName}.";
                    progress.CompleteSuccess("Request Returned", ok);
                    ActionFeedbackBar.Severity = InfoBarSeverity.Informational;
                    ActionFeedbackBar.Message = ok;
                    ActionFeedbackBar.IsOpen = true;
                    FinanceSplitView.IsPaneOpen = false;
                    await LoadDataAsync(isSoftRefresh: true, preserveActionBar: true);
                }
                else
                {
                    var err = res.ErrorMessage ?? "Could not return request.";
                    progress.CompleteError("Return Failed", err);
                    ActionFeedbackBar.Severity = InfoBarSeverity.Error;
                    ActionFeedbackBar.Message = err;
                    ActionFeedbackBar.IsOpen = true;
                }
            });
        }
        finally
        {
            ApproveRequestButton.IsEnabled = true;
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

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activeMode == "pos")
        {
            await LoadPosStudentsAsync(PosStudentSearchBox.Text.Trim(), autoSelectFirst: false);
        }
        else
        {
            await LoadDataAsync();
        }
    }

    private static string FormatStatus(string status) => status switch
    {
        "pending" => "Pending Review",
        "in_review" => "In Review",
        "approved" => "Approved",
        "rejected" => "Returned",
        _ => status,
    };
}
