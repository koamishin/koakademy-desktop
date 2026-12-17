using System.Globalization;
using KoAkademyDesktop.Core.Branding;
using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Auth;
using KoAkademyDesktop.Services.Documents;
using KoAkademyDesktop.Services.Finance;
using KoAkademyDesktop.Services.Hardware;
using KoAkademyDesktop.Services.Notifications;
using KoAkademyDesktop.Services.Resilience;
using KoAkademyDesktop.Services.Sync;
using KoAkademyDesktop.Services.Theming;
using KoAkademyDesktop.Views.Common;
using KoAkademyDesktop.Views.Students;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace KoAkademyDesktop.Views.Finance;

public sealed partial class FinancePage : Page
{
    private sealed class DraftExtraCharge
    {
        public required string RowId { get; init; }
        public required string Kind { get; init; } // "fee" | "item"
        public string? FeeKey { get; init; }
        public long? ProductId { get; init; }
        public required string Label { get; init; }
        public double UnitPrice { get; init; }
        public int Quantity { get; set; } = 1;
        public double Amount { get; set; }
    }

    private readonly AdminWorkspaceService _workspaceService;
    private readonly DesktopDocumentService _documentService;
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
    private bool _isDialogOpen;
    private bool _isSyncingUi;
    private bool _isStudentListExpanded = true;
    private bool _isChangeCalcExpanded;
    private CashierDeskSettings _deskSettings = new();
    private List<TuitionRequestItemDto> _requests = [];
    private List<PaymentItemDto> _payments = [];
    private List<StudentItemDto> _posStudents = [];
    private List<PaymentItemDto> _selectedStudentPayments = [];
    private StudentItemDto? _selectedPosStudent;
    private StudentCashierContextDto? _studentCashierContext;
    private readonly Dictionary<string, double> _tuitionAllocations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBox> _tuitionAmountBoxes = new(StringComparer.Ordinal);
    private readonly List<DraftExtraCharge> _extraCharges = [];
    private ReceiptPrintPayload? _lastPrintedReceipt;
    private TuitionRequestItemDto? _selectedRequest;
    private PaymentItemDto? _selectedPayment;
    private string? _pendingPosQuery;
    private double? _pendingPosAmount;
    private string? _pendingPosReference;
    private string? _pendingPosPaymentMethod;
    private CancellationTokenSource? _searchDebounceCts;
    private CancellationTokenSource? _posSearchCts;
    private CancellationTokenSource? _studentHistoryCts;
    private CancellationTokenSource? _cashierContextCts;

    private string CashierSettingsScope => _profileService.GetActiveProfile().Id;

    public FinancePage()
    {
        InitializeComponent();

        _workspaceService = App.Services.GetRequiredService<AdminWorkspaceService>();
        _documentService = App.Services.GetRequiredService<DesktopDocumentService>();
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
        RenderTuitionAllocationRows();
        RenderExtraCharges();
        RenderStudentHistory();
        UpdateReceiptSummaryAndPreview();
        if (_selectedPosStudent is not null)
        {
            ApplyAccountStandingBadge(_selectedPosStudent);
        }
    }

    private async void FinancePage_Loaded(object sender, RoutedEventArgs e)
    {
        _session.ContextChanged += Session_ContextChanged;
        _shiftService.ShiftUpdated += ShiftService_ShiftUpdated;
        _profileService.CashierSettingsChanged += ProfileService_CashierSettingsChanged;

        var prefs = _profileService.Preferences;
        if (!_hasExplicitNavigationMode && prefs.DefaultFinanceTab is "pos" or "requests" or "payments")
        {
            _activeMode = prefs.DefaultFinanceTab;
        }

        _deskSettings = _profileService.GetCashierDeskSettings(CashierSettingsScope);
        _isChangeCalcExpanded = _deskSettings.ShowCashCalculatorOnCash;
        ApplyCashierWorkflowUi();
        SelectPaymentMethodByName(_deskSettings.DefaultPaymentMethod);
        SyncSelectorBarToActiveMode();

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

    private void FinancePage_Unloaded(object sender, RoutedEventArgs e)
    {
        _searchDebounceCts?.Cancel();
        _posSearchCts?.Cancel();
        _studentHistoryCts?.Cancel();
        _cashierContextCts?.Cancel();
        _session.ContextChanged -= Session_ContextChanged;
        _shiftService.ShiftUpdated -= ShiftService_ShiftUpdated;
        _profileService.CashierSettingsChanged -= ProfileService_CashierSettingsChanged;
    }

    private void ProfileService_CashierSettingsChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            _deskSettings = _profileService.GetCashierDeskSettings(CashierSettingsScope);
            _isChangeCalcExpanded = _deskSettings.ShowCashCalculatorOnCash;
            ApplyCashierWorkflowUi();
            UpdateReceiptSummaryAndPreview();
        });
    }

    private void Session_ContextChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(async () =>
        {
            _deskSettings = _profileService.GetCashierDeskSettings(CashierSettingsScope);
            _isChangeCalcExpanded = _deskSettings.ShowCashCalculatorOnCash;
            ApplyCashierWorkflowUi();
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
        var count = _shiftService.TransactionCount;
        var cash = _shiftService.CashTotal;
        var nonCash = _shiftService.DigitalTotal + _shiftService.BankCheckCardTotal;
        var total = _shiftService.GrandTotal;

        ShiftCountText.Text = count.ToString(CultureInfo.InvariantCulture);
        ShiftCashText.Text = $"₱{cash:N2}";
        ShiftNonCashText.Text = $"₱{nonCash:N2}";
        ShiftTotalText.Text = $"₱{total:N2}";

        if (_activeMode == "pos")
        {
            SummaryText.Text = count == 0
                ? "Cashier Desk Ready"
                : $"{count} {(count == 1 ? "receipt" : "receipts")} · ₱{total:N2}";
        }
    }

    private void SyncSelectorBarToActiveMode()
    {
        foreach (var item in ModeSelectorBar.Items)
        {
            if (string.Equals(item.Tag?.ToString(), _activeMode, StringComparison.Ordinal))
            {
                ModeSelectorBar.SelectedItem = item;
                break;
            }
        }
    }

    private async Task<ContentDialogResult> ShowDialogSafelyAsync(ContentDialog dialog)
    {
        if (_isDialogOpen || XamlRoot is null)
        {
            return ContentDialogResult.None;
        }

        _isDialogOpen = true;
        try
        {
            dialog.XamlRoot ??= XamlRoot;
            return await dialog.ShowAsync();
        }
        finally
        {
            _isDialogOpen = false;
        }
    }

    // ── Dynamic Institutional Cashier Workflow Adaptation ───────────────────

    private void ApplyCashierWorkflowUi()
    {
        _isSyncingUi = true;
        try
        {
            var prefs = _profileService.Preferences;
            var hasDocPrinter = _directPrintService.HasDefaultDocumentPrinter;
            var desc = CashierWorkflowHelper.Describe(_deskSettings.Mode, hasDocPrinter, prefs.SilentPrintDocuments);
            var isThermal = desc.UsesThermalHardware;
            var isBooklet = _deskSettings.Mode == CashierWorkflowMode.PaperBooklet;
            var isPdf = _deskSettings.Mode == CashierWorkflowMode.StandardPdf;
            var isPaperless = _deskSettings.Mode == CashierWorkflowMode.Paperless;

            DeskModeHeaderText.Text = desc.ShortLabel;
            DeskModeHeaderGlyph.Glyph = _deskSettings.Mode switch
            {
                CashierWorkflowMode.StandardPdf => "\uE8A5",
                CashierWorkflowMode.PaperBooklet => "\uE70F",
                CashierWorkflowMode.Paperless => "\uE898",
                CashierWorkflowMode.ThermalPos => "\uE749",
                _ => "\uE8A5",
            };
            PosWorkflowBadgeText.Text = desc.Title;
            CollectionSummaryButtonText.Text = desc.CollectionReportLabel;
            HeaderKickDrawerButton.Visibility = isThermal ? Visibility.Visible : Visibility.Collapsed;
            ShiftCashLabelText.Text = isThermal ? "Cash Drawer:" : "Cash:";

            PosThermalPreviewExpander.Visibility = isThermal ? Visibility.Visible : Visibility.Collapsed;
            PosThermalOptionsPanel.Visibility = isThermal ? Visibility.Visible : Visibility.Collapsed;
            PosAutoPrintCheckBox.IsChecked = prefs.AutoPrintReceiptOnPayment;
            PosKickDrawerCheckBox.IsChecked = prefs.OpenCashDrawerOnCashPayment;
            PosPrinterTargetText.Text = string.IsNullOrWhiteSpace(prefs.DefaultReceiptPrinter)
                ? $"Preview Only ({prefs.ReceiptPaperWidthMm} mm)"
                : $"{prefs.DefaultReceiptPrinter} · {prefs.ReceiptPaperWidthMm} mm";

            PosPaperOrSection.Visibility = isBooklet ? Visibility.Visible : Visibility.Collapsed;
            PosPaperOrHeaderText.Text = _deskSettings.RequirePaperOrNumber
                ? "Paper O.R. / A.R. Booklet Number *"
                : "Paper O.R. / A.R. Booklet Number (Optional)";
            PosAutoIncrementOrCheckBox.IsChecked = _deskSettings.AutoIncrementPaperOr;
            if (isBooklet && string.IsNullOrWhiteSpace(PosPaperOrBox.Text) && !string.IsNullOrWhiteSpace(_deskSettings.NextPaperOrNumber))
            {
                PosPaperOrBox.Text = _deskSettings.NextPaperOrNumber;
            }

            PosOpenPdfAfterPostCheckBox.Visibility = isPdf ? Visibility.Visible : Visibility.Collapsed;
            PosOpenPdfAfterPostCheckBox.IsChecked = _deskSettings.OpenReceiptAfterPost;
            PosOpenPdfAfterPostCheckBox.Content = hasDocPrinter && prefs.SilentPrintDocuments
                ? $"Print Official Receipt (A5 PDF) directly to {prefs.DefaultDocumentPrinter}"
                : "Open Official Receipt (A5 PDF) after posting";

            PosWorkflowHintStrip.Visibility = (isBooklet || isPaperless) ? Visibility.Visible : Visibility.Collapsed;
            PosWorkflowHintText.Text = isBooklet
                ? "Posts with your physical booklet O.R. reference without printer popups. PDF copy remains available anytime."
                : "Digital paperless mode: records immediately with no printer dialogs. PDF receipt remains available on demand.";

            PosPostButtonGlyph.Glyph = desc.PrimaryActionGlyph;
            if (!_isPostingPayment)
            {
                PosPostButtonLabel.Text = desc.PrimaryActionLabel;
            }

            PosReprintOrButton.Visibility = isThermal ? Visibility.Visible : Visibility.Collapsed;
            ReprintLedgerReceiptButton.Visibility = (isThermal || _directPrintService.HasDefaultReceiptPrinter)
                ? Visibility.Visible
                : Visibility.Collapsed;

            UpdatePaymentMethodContextUi();
        }
        finally
        {
            _isSyncingUi = false;
        }
    }

    private void UpdatePaymentMethodContextUi()
    {
        var method = GetSelectedPaymentMethod();
        var isCash = string.Equals(method, "Cash", StringComparison.OrdinalIgnoreCase);
        var isBooklet = _deskSettings.Mode == CashierWorkflowMode.PaperBooklet;

        // Change calculator is strictly optional and collapsed by default unless expanded or opted-in
        ToggleChangeCalcButton.Visibility = isCash ? Visibility.Visible : Visibility.Collapsed;
        ToggleChangeCalcLabel.Text = _isChangeCalcExpanded ? "Hide change calculator" : "Need change calculator?";
        PosCashTenderSection.Visibility = isCash && _isChangeCalcExpanded ? Visibility.Visible : Visibility.Collapsed;
        PosTenderedBox.IsEnabled = isCash;
        PosKickDrawerCheckBox.IsEnabled = isCash;

        if (!isCash && !string.IsNullOrEmpty(PosTenderedBox.Text))
        {
            PosTenderedBox.Text = string.Empty;
        }

        if (isBooklet && isCash)
        {
            PosReferenceBox.Visibility = Visibility.Collapsed;
            Grid.SetColumnSpan(PosPaymentMethodComboBox, 2);
        }
        else
        {
            PosReferenceBox.Visibility = Visibility.Visible;
            Grid.SetColumnSpan(PosPaymentMethodComboBox, 1);
            if (isBooklet)
            {
                PosReferenceBox.Header = $"{method} Reference / Trace No. (Optional)";
                PosReferenceBox.PlaceholderText = $"e.g. {method} trace # (recorded alongside your Paper O.R. #)";
            }
            else if (isCash)
            {
                PosReferenceBox.Header = "O.R. / Reference Number (Optional)";
                PosReferenceBox.PlaceholderText = "Optional manual O.R. or reference number";
            }
            else
            {
                PosReferenceBox.Header = $"{method} Reference / Trace No.";
                PosReferenceBox.PlaceholderText = method switch
                {
                    "GCash" or "Maya" => $"e.g. {method} transaction reference number",
                    "Bank Transfer" => "e.g. Bank deposit slip / Instapay / PESONet trace #",
                    "Check" => "e.g. Bank name & check number",
                    _ => $"e.g. {method} authorization or reference #",
                };
            }
        }
    }

    private void ToggleChangeCalcButton_Click(object sender, RoutedEventArgs e)
    {
        _isChangeCalcExpanded = !_isChangeCalcExpanded;
        if (!_isChangeCalcExpanded)
        {
            PosTenderedBox.Text = string.Empty;
        }

        UpdatePaymentMethodContextUi();
        UpdateReceiptSummaryAndPreview();
        if (_isChangeCalcExpanded)
        {
            PosTenderedBox.Focus(FocusState.Programmatic);
        }
    }

    private async void ConfigureDeskButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isDialogOpen || XamlRoot is null)
        {
            return;
        }

        var current = _deskSettings;
        var selectedMode = current.Mode;

        var modePanel = new StackPanel { Spacing = 8 };
        var modeCards = new Dictionary<CashierWorkflowMode, Border>();

        var modeItems = new[]
        {
            (CashierWorkflowMode.StandardPdf, "\uE8A5", "Official Receipt (A5 PDF)", "Best for schools & colleges using standard office laser/inkjet printers or PDF archiving. Opens or prints a crisp half-sheet A5 Official Receipt."),
            (CashierWorkflowMode.PaperBooklet, "\uE70F", "Pre-Printed O.R. Booklet", "For bursar desks issuing manual pre-numbered BIR Official Receipt or Acknowledgement Receipt booklets, with optional auto-increment."),
            (CashierWorkflowMode.Paperless, "\uE898", "Digital / Paperless eReceipt", "Posts payments immediately without printer prompts or hardware controls. PDF copies stay available on demand."),
            (CashierWorkflowMode.ThermalPos, "\uE749", "Thermal Counter (POS · 80mm/58mm)", "Opt-in high-volume counter mode with ESC/POS thermal receipt slips, cash drawer kick, and Shift X-Reading."),
        };

        var bookletOptionsPanel = new StackPanel { Spacing = 8 };
        var requirePaperOrToggle = new CheckBox
        {
            Content = "Require Paper O.R. / A.R. number before recording payment",
            IsChecked = current.RequirePaperOrNumber,
        };
        var autoIncrementToggle = new CheckBox
        {
            Content = "Auto-increment booklet number after each posted payment",
            IsChecked = current.AutoIncrementPaperOr,
        };
        var nextOrBox = new TextBox
        {
            Header = "Current / Next Booklet O.R. Number",
            PlaceholderText = "e.g. OR-004125 or 004125",
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            Text = !string.IsNullOrWhiteSpace(PosPaperOrBox.Text) ? PosPaperOrBox.Text.Trim() : (current.NextPaperOrNumber ?? string.Empty),
        };
        bookletOptionsPanel.Children.Add(requirePaperOrToggle);
        bookletOptionsPanel.Children.Add(autoIncrementToggle);
        bookletOptionsPanel.Children.Add(nextOrBox);

        var pdfAutoOpenCheck = new CheckBox
        {
            Content = _directPrintService.HasDefaultDocumentPrinter && _profileService.Preferences.SilentPrintDocuments
                ? $"Automatically print A5 PDF receipt to {_profileService.Preferences.DefaultDocumentPrinter}"
                : "Automatically open A5 Official Receipt PDF preview after posting",
            IsChecked = current.OpenReceiptAfterPost,
        };

        var cashCalcCheck = new CheckBox
        {
            Content = "Keep Cash Change Calculator expanded by default on Cash payments",
            IsChecked = current.ShowCashCalculatorOnCash,
        };

        var defaultMethodCombo = new ComboBox
        {
            Header = "Default Payment Method",
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var selectedMethodIdx = 0;
        for (var i = 0; i < CashierWorkflowHelper.PaymentMethods.Length; i++)
        {
            var m = CashierWorkflowHelper.PaymentMethods[i];
            defaultMethodCombo.Items.Add(new ComboBoxItem { Content = m });
            if (string.Equals(m, current.DefaultPaymentMethod, StringComparison.OrdinalIgnoreCase))
            {
                selectedMethodIdx = i;
            }
        }
        defaultMethodCombo.SelectedIndex = selectedMethodIdx;

        void RefreshModeSelection()
        {
            foreach (var (mode, card) in modeCards)
            {
                var active = mode == selectedMode;
                card.BorderBrush = active ? BrushOf("KoBrandAccentBrush") : BrushOf("KoHairlineBorderBrush");
                card.BorderThickness = new Thickness(active ? 1.5 : 1);
                card.Background = active ? BrushOf("KoBrandAccentSoftBrush") : BrushOf("KoSurfaceSubtleBrush");
            }

            bookletOptionsPanel.Visibility = selectedMode == CashierWorkflowMode.PaperBooklet
                ? Visibility.Visible
                : Visibility.Collapsed;
            pdfAutoOpenCheck.Visibility = selectedMode == CashierWorkflowMode.StandardPdf
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        foreach (var (mode, glyph, title, description) in modeItems)
        {
            var card = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 10, 12, 10),
                BorderThickness = new Thickness(1),
            };
            var grid = new Grid { ColumnSpacing = 12 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var iconBox = new Border
            {
                Width = 32,
                Height = 32,
                CornerRadius = new CornerRadius(6),
                Background = BrushOf("KoSurfaceCardBrush"),
                VerticalAlignment = VerticalAlignment.Top,
                Child = new FontIcon { Glyph = glyph, FontSize = 14 },
            };
            var textStack = new StackPanel { Spacing = 2 };
            textStack.Children.Add(new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.SemiBold });
            textStack.Children.Add(new TextBlock
            {
                Text = description,
                FontSize = 11.5,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
            });

            Grid.SetColumn(iconBox, 0);
            Grid.SetColumn(textStack, 1);
            grid.Children.Add(iconBox);
            grid.Children.Add(textStack);
            card.Child = grid;

            var capturedMode = mode;
            var btn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(0),
                BorderThickness = new Thickness(0),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                UseSystemFocusVisuals = false,
                Content = card,
            };
            btn.Click += (_, _) =>
            {
                selectedMode = capturedMode;
                RefreshModeSelection();
            };

            modeCards[mode] = card;
            modePanel.Children.Add(btn);
        }

        RefreshModeSelection();

        var scopeCaption = new TextBlock
        {
            Text = $"Saved for {_session.ActiveSchoolDisplay}. Each institution profile remembers its own Cashier Desk workflow.",
            FontSize = 11.5,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
        };

        var root = new StackPanel
        {
            Spacing = 12,
            MinWidth = 480,
            Children =
            {
                scopeCaption,
                modePanel,
                bookletOptionsPanel,
                pdfAutoOpenCheck,
                defaultMethodCombo,
                cashCalcCheck,
            },
        };

        var dialog = new ContentDialog
        {
            Title = "Cashier Desk Workflow",
            Content = new ScrollViewer
            {
                MaxHeight = 520,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = root,
            },
            PrimaryButtonText = "Apply Workflow",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            RequestedTheme = ActualTheme,
            XamlRoot = XamlRoot,
        };

        if (await ShowDialogSafelyAsync(dialog) == ContentDialogResult.Primary)
        {
            var chosenMethod = (defaultMethodCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Cash";
            var cleanNextOr = string.IsNullOrWhiteSpace(nextOrBox.Text) ? null : nextOrBox.Text.Trim();
            var updated = current with
            {
                Mode = selectedMode,
                OpenReceiptAfterPost = pdfAutoOpenCheck.IsChecked == true,
                RequirePaperOrNumber = requirePaperOrToggle.IsChecked == true,
                AutoIncrementPaperOr = autoIncrementToggle.IsChecked == true,
                NextPaperOrNumber = cleanNextOr,
                DefaultPaymentMethod = chosenMethod,
                ShowCashCalculatorOnCash = cashCalcCheck.IsChecked == true,
            };

            _deskSettings = updated;
            _isChangeCalcExpanded = updated.ShowCashCalculatorOnCash;
            if (updated.Mode == CashierWorkflowMode.PaperBooklet && !string.IsNullOrWhiteSpace(cleanNextOr))
            {
                PosPaperOrBox.Text = cleanNextOr;
            }

            _profileService.SetCashierDeskSettings(CashierSettingsScope, updated);
            SelectPaymentMethodByName(chosenMethod);
            ApplyCashierWorkflowUi();
            UpdateReceiptSummaryAndPreview();

            var modeDesc = CashierWorkflowHelper.Describe(updated.Mode, _directPrintService.HasDefaultDocumentPrinter, _profileService.Preferences.SilentPrintDocuments);
            ShowPosFeedback($"Cashier Desk switched to {modeDesc.Title}.", InfoBarSeverity.Informational);
        }
    }

    private void PosPdfOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_isSyncingUi || !IsLoaded)
        {
            return;
        }

        _deskSettings = _deskSettings with { OpenReceiptAfterPost = PosOpenPdfAfterPostCheckBox.IsChecked == true };
        _profileService.SetCashierDeskSettings(CashierSettingsScope, _deskSettings);
    }

    private void PosBookletOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_isSyncingUi || !IsLoaded)
        {
            return;
        }

        _deskSettings = _deskSettings with { AutoIncrementPaperOr = PosAutoIncrementOrCheckBox.IsChecked == true };
        _profileService.SetCashierDeskSettings(CashierSettingsScope, _deskSettings);
    }

    private void ApplyPosPrefillValues(double? amount, string? reference, string? paymentMethod)
    {
        if (!string.IsNullOrWhiteSpace(paymentMethod))
        {
            SelectPaymentMethodByName(paymentMethod);
        }

        if (amount is > 0)
        {
            AllocateAmountAcrossTuitions(amount.Value);
        }

        if (!string.IsNullOrWhiteSpace(reference))
        {
            PosReferenceBox.Text = reference.Trim();
        }

        UpdateReceiptSummaryAndPreview();
    }

    private void AllocateAmountAcrossTuitions(double amount)
    {
        var terms = _studentCashierContext?.UnpaidTuitions ?? [];
        if (terms.Count == 0 || amount <= 0)
        {
            return;
        }

        _tuitionAllocations.Clear();
        var remaining = Math.Round(amount, 2);
        // Settle oldest unpaid semesters first, then current term
        foreach (var term in terms)
        {
            if (remaining <= 0) break;
            var apply = Math.Min(remaining, term.Balance);
            if (apply > 0)
            {
                _tuitionAllocations[term.Id] = Math.Round(apply, 2);
                remaining = Math.Round(remaining - apply, 2);
            }
        }

        RenderTuitionAllocationRows();
        UpdateReceiptSummaryAndPreview();
    }

    private void SelectPaymentMethodByName(string? paymentMethod)
    {
        if (string.IsNullOrWhiteSpace(paymentMethod))
        {
            return;
        }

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

    private async void PosScanReceiptOcrButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isDialogOpen || XamlRoot is null)
        {
            return;
        }

        var dlg = new DocumentOcrDialog
        {
            XamlRoot = XamlRoot,
        };
        await ShowDialogSafelyAsync(dlg);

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
            PosFeedbackBar.Message = $"Pre-filled from OCR scan ({ocr.SourceName}). Verify values before recording.";
            PosFeedbackBar.IsOpen = true;
        }
        else if (dlg.RequestedAction == "verify" && !string.IsNullOrWhiteSpace(dlg.RequestedStudentToken) && App.MainWindowInstance is not null)
        {
            await App.MainWindowInstance.OpenWalkUpScanDialogAsync(dlg.RequestedStudentToken);
        }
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
            RefreshShiftStrip();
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

    // ── Student Account Lookup & Collapsible Switcher ───────────────────────

    private void SetStudentListExpanded(bool expanded)
    {
        _isStudentListExpanded = expanded;
        var hasStudents = _posStudents.Count > 0;
        var shouldShowList = expanded && hasStudents;
        PosStudentMatchesContainer.Visibility = shouldShowList ? Visibility.Visible : Visibility.Collapsed;

        var hasSelected = _selectedPosStudent is not null;
        PosToggleMatchesButton.Visibility = hasSelected && hasStudents ? Visibility.Visible : Visibility.Collapsed;
        PosScannerReadyText.Visibility = hasSelected ? Visibility.Collapsed : Visibility.Visible;
        PosToggleMatchesLabel.Text = shouldShowList ? "Hide list" : "Switch student";
        PosToggleMatchesGlyph.Glyph = shouldShowList ? "\uE70E" : "\uE70D";
    }

    private void PosToggleMatchesButton_Click(object sender, RoutedEventArgs e)
    {
        SetStudentListExpanded(!_isStudentListExpanded);
    }

    private void PosStudentSearchBox_GotFocus(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(PosStudentSearchBox.Text) && _posStudents.Count > 0)
        {
            SetStudentListExpanded(true);
        }
    }

    private async void PosStudentSearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput)
        {
            return;
        }

        SetStudentListExpanded(true);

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
            SelectPosStudent(exact, collapseMatches: true);
        }
        else
        {
            SetStudentListExpanded(_selectedPosStudent is null || !string.IsNullOrWhiteSpace(query) || _isStudentListExpanded);
        }
    }

    private void RenderPosStudentMatches()
    {
        PosStudentMatchesList.Items.Clear();
        var query = PosStudentSearchBox.Text.Trim();
        var mono = new FontFamily("Cascadia Mono, Consolas");
        var visibleCount = Math.Min(_posStudents.Count, 8);

        PosMatchesCountText.Text = visibleCount == 0
            ? "No matching student accounts found"
            : string.IsNullOrWhiteSpace(query)
                ? $"Showing {visibleCount} student accounts · click one to open"
                : $"{visibleCount} matching account{(visibleCount == 1 ? "" : "s")} for \"{query}\"";

        for (var i = 0; i < visibleCount; i++)
        {
            var student = _posStudents[i];
            var cleanName = CashierWorkflowHelper.CleanStudentDisplayName(student.FullName);
            var isSelected = _selectedPosStudent is not null && string.Equals(student.Id, _selectedPosStudent.Id, StringComparison.Ordinal);

            var row = new Grid
            {
                ColumnSpacing = 10,
                Padding = new Thickness(10, 6, 10, 6),
                Tag = i,
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var avatar = new PersonPicture { Width = 28, Height = 28, DisplayName = cleanName, VerticalAlignment = VerticalAlignment.Center };
            var info = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, cleanName, query, fontSize: 12.5, baseWeight: FontWeights.SemiBold));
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
            SelectPosStudent(_posStudents[idx], collapseMatches: true);
        }
    }

    private void SelectPosStudent(StudentItemDto student, bool collapseMatches = true)
    {
        _selectedPosStudent = student;
        _studentCashierContext = null;
        _tuitionAllocations.Clear();
        _tuitionAmountBoxes.Clear();
        _extraCharges.Clear();
        PosTenderedBox.Text = string.Empty;
        PosPostSuccessActions.Visibility = Visibility.Collapsed;
        PosFeedbackBar.IsOpen = false;
        PosPriorBalanceBanner.Visibility = Visibility.Collapsed;

        var cleanName = CashierWorkflowHelper.CleanStudentDisplayName(student.FullName);
        PosStudentAvatar.DisplayName = cleanName;
        PosStudentNameText.Text = cleanName;
        var programText = string.IsNullOrWhiteSpace(student.ProgramTitle) ? student.Program : student.ProgramTitle;
        PosStudentMetaText.Text = $"{student.StudentId} · {programText} · {student.YearLevel}";
        PosStudentQuickLinks.Visibility = Visibility.Visible;

        ApplyAccountStandingBadge(student);
        UpdateStudentFinancialTiles(student);

        RenderPosStudentMatches();
        RenderTuitionAllocationRows();
        RenderExtraCharges();
        SetStudentListExpanded(!collapseMatches);
        UpdateReceiptSummaryAndPreview();

        _ = LoadSelectedStudentCashierContextAsync(student);
        _ = LoadSelectedStudentHistoryAsync(student);
    }

    private void ApplyAccountStandingBadge(StudentItemDto student)
    {
        var standing = CashierWorkflowHelper.ResolveAccountStanding(student);
        var (bgKey, fgKey) = standing.Tone switch
        {
            "Success" => ("KoSuccessSoftBrush", "KoSuccessBrush"),
            "Danger" => ("KoDangerSoftBrush", "KoDangerBrush"),
            "Warning" => ("KoWarningSoftBrush", "KoWarningBrush"),
            "Info" => ("KoInfoSoftBrush", "KoInfoBrush"),
            _ => ("KoSurfaceSubtleBrush", "TextFillColorSecondaryBrush"),
        };

        PosClearanceText.Text = standing.Label;
        PosClearanceBadge.Background = BrushOf(bgKey);
        PosClearanceText.Foreground = BrushOf(fgKey);
        ToolTipService.SetToolTip(PosClearanceBadge, standing.Tooltip);
    }

    private void UpdateStudentFinancialTiles(StudentItemDto student)
    {
        var effectiveBalance = _studentCashierContext?.OutstandingBalance ?? student.Balance;
        PosTuitionText.Text = student.TuitionFormatted;
        PosPaidText.Text = student.PaidFormatted;
        PosBalanceText.Text = $"₱{effectiveBalance:N2}";
        PosBalanceText.Foreground = BrushOf(effectiveBalance > 0 ? "KoWarningBrush" : "KoSuccessBrush");
        PosPaymentProgressBar.Value = student.PaidPercent;
        PosPaidPercentText.Text = student.OverallTuition > 0
            ? $"{Math.Round(student.PaidPercent):0}% settled"
            : "No assessment";
    }

    // ── Multi-Term Tuition Balances & Additional Services ───────────────────

    private async Task LoadSelectedStudentCashierContextAsync(StudentItemDto student)
    {
        _cashierContextCts?.Cancel();
        _cashierContextCts = new CancellationTokenSource();
        var ct = _cashierContextCts.Token;

        PosTermsLoadingRing.IsActive = true;
        PosTermsLoadingRing.Visibility = Visibility.Visible;
        PosTermsLoadingSkeleton.Visibility = Visibility.Visible;
        PosTuitionEmptyBorder.Visibility = Visibility.Collapsed;
        PosTuitionRowsPanel.Visibility = Visibility.Collapsed;

        try
        {
            var res = await _workspaceService.GetStudentCashierContextAsync(student, ct);
            if (ct.IsCancellationRequested || _selectedPosStudent is null || !string.Equals(_selectedPosStudent.Id, student.Id, StringComparison.Ordinal))
            {
                return;
            }

            if (res.IsSuccess && res.Data is not null)
            {
                _studentCashierContext = res.Data;
                if (_studentCashierContext.PreviousTermsBalance > 0.005)
                {
                    PosPriorBalanceBannerText.Text =
                        $"Includes ₱{_studentCashierContext.PreviousTermsBalance:N2} from previous semester(s) · ₱{_studentCashierContext.CurrentTermBalance:N2} current term.";
                    PosPriorBalanceBanner.Visibility = Visibility.Visible;
                }
                else
                {
                    PosPriorBalanceBanner.Visibility = Visibility.Collapsed;
                }

                // Keep only valid allocations for terms that still have a balance
                var validTermIds = new HashSet<string>((_studentCashierContext.UnpaidTuitions ?? []).Select(t => t.Id), StringComparer.Ordinal);
                foreach (var staleKey in _tuitionAllocations.Keys.Where(k => !validTermIds.Contains(k)).ToList())
                {
                    _tuitionAllocations.Remove(staleKey);
                }

                UpdateStudentFinancialTiles(_selectedPosStudent);
                RenderTuitionAllocationRows();
                UpdateReceiptSummaryAndPreview();
            }
        }
        catch (TaskCanceledException)
        {
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                PosTermsLoadingRing.IsActive = false;
                PosTermsLoadingRing.Visibility = Visibility.Collapsed;
                PosTermsLoadingSkeleton.Visibility = Visibility.Collapsed;
                PosTuitionRowsPanel.Visibility = Visibility.Visible;
                if (PosTuitionRowsPanel.Children.Count == 0)
                {
                    PosTuitionEmptyBorder.Visibility = Visibility.Visible;
                }
            }
        }
    }

    private void RenderTuitionAllocationRows()
    {
        PosTuitionRowsPanel.Children.Clear();
        _tuitionAmountBoxes.Clear();

        if (_selectedPosStudent is null)
        {
            PosTuitionEmptyText.Text = "Select a student to load unpaid tuition balances across current and prior semesters.";
            PosTuitionEmptyBorder.Visibility = Visibility.Visible;
            PayAllArrearsButton.Visibility = Visibility.Collapsed;
            PayAllTuitionButton.IsEnabled = false;
            return;
        }

        var terms = _studentCashierContext?.UnpaidTuitions ?? [];
        var hasPrior = terms.Any(t => !t.IsCurrentTerm && t.Balance > 0.005);
        PayAllArrearsButton.Visibility = hasPrior ? Visibility.Visible : Visibility.Collapsed;
        PayAllTuitionButton.IsEnabled = terms.Count > 0;

        if (terms.Count == 0)
        {
            PosTuitionEmptyText.Text = _studentCashierContext is null
                ? "Loading student tuition balances..."
                : "No unpaid tuition balances — add any service or fee below to issue an Official Receipt.";
            PosTuitionEmptyBorder.Visibility = Visibility.Visible;
            return;
        }

        PosTuitionEmptyBorder.Visibility = Visibility.Collapsed;
        var mono = new FontFamily("Cascadia Mono, Consolas");

        foreach (var term in terms)
        {
            var captured = term;
            var isPrior = !term.IsCurrentTerm;
            _tuitionAllocations.TryGetValue(term.Id, out var currentAmt);

            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(116) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            // Left: Term label + Prior/Current pill + balance details
            var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            titleRow.Children.Add(new TextBlock
            {
                Text = term.TermLabel,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            titleRow.Children.Add(new Border
            {
                Padding = new Thickness(6, 1, 6, 2),
                CornerRadius = new CornerRadius(4),
                VerticalAlignment = VerticalAlignment.Center,
                Background = BrushOf(isPrior ? "KoWarningSoftBrush" : "KoSurfaceCardBrush"),
                Child = new TextBlock
                {
                    Text = isPrior ? "Prior Balance" : "Current Term",
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = BrushOf(isPrior ? "KoWarningBrush" : "TextFillColorSecondaryBrush"),
                },
            });
            info.Children.Add(titleRow);
            info.Children.Add(new TextBlock
            {
                Text = $"Balance ₱{term.Balance:N2}  ·  Assessed ₱{term.TotalAmount:N2}",
                FontSize = 11,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                FontFamily = mono,
            });

            // Middle: Inline amount box for this specific semester
            var amtBox = new TextBox
            {
                PlaceholderText = "0.00",
                FontFamily = mono,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Text = currentAmt > 0 ? currentAmt.ToString("0.00", CultureInfo.InvariantCulture) : string.Empty,
            };
            amtBox.TextChanged += (_, _) =>
            {
                var parsed = ParsePeso(amtBox.Text);
                if (parsed > 0)
                {
                    _tuitionAllocations[captured.Id] = parsed;
                }
                else
                {
                    _tuitionAllocations.Remove(captured.Id);
                }

                UpdateReceiptSummaryAndPreview();
            };
            _tuitionAmountBoxes[term.Id] = amtBox;

            // Right: 1-click Full & 50% chips
            var quickBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            var fullBtn = new Button
            {
                Content = "Full",
                Height = 30,
                Padding = new Thickness(9, 0, 9, 0),
                FontSize = 11,
            };
            fullBtn.Click += (_, _) =>
            {
                amtBox.Text = captured.Balance.ToString("0.00", CultureInfo.InvariantCulture);
            };
            var halfBtn = new Button
            {
                Content = "50%",
                Height = 30,
                Padding = new Thickness(7, 0, 7, 0),
                FontSize = 11,
                Style = (Style)Application.Current.Resources["KoSubtleButtonStyle"],
            };
            halfBtn.Click += (_, _) =>
            {
                amtBox.Text = Math.Round(captured.Balance / 2.0, 2).ToString("0.00", CultureInfo.InvariantCulture);
            };
            quickBtns.Children.Add(fullBtn);
            quickBtns.Children.Add(halfBtn);

            Grid.SetColumn(info, 0);
            Grid.SetColumn(amtBox, 1);
            Grid.SetColumn(quickBtns, 2);
            row.Children.Add(info);
            row.Children.Add(amtBox);
            row.Children.Add(quickBtns);

            PosTuitionRowsPanel.Children.Add(new Border
            {
                Padding = new Thickness(12, 9, 10, 9),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf(isPrior ? "KoWarningBrush" : "KoHairlineBorderBrush"),
                BorderThickness = new Thickness(isPrior ? 1.2 : 1),
                CornerRadius = new CornerRadius(6),
                Child = row,
            });
        }
    }

    private void PayAllArrearsButton_Click(object sender, RoutedEventArgs e)
    {
        var terms = _studentCashierContext?.UnpaidTuitions ?? [];
        foreach (var term in terms.Where(t => !t.IsCurrentTerm && t.Balance > 0))
        {
            if (_tuitionAmountBoxes.TryGetValue(term.Id, out var box))
            {
                box.Text = term.Balance.ToString("0.00", CultureInfo.InvariantCulture);
            }
            else
            {
                _tuitionAllocations[term.Id] = term.Balance;
            }
        }

        UpdateReceiptSummaryAndPreview();
    }

    private void PayAllTuitionButton_Click(object sender, RoutedEventArgs e)
    {
        var terms = _studentCashierContext?.UnpaidTuitions ?? [];
        foreach (var term in terms.Where(t => t.Balance > 0))
        {
            if (_tuitionAmountBoxes.TryGetValue(term.Id, out var box))
            {
                box.Text = term.Balance.ToString("0.00", CultureInfo.InvariantCulture);
            }
            else
            {
                _tuitionAllocations[term.Id] = term.Balance;
            }
        }

        UpdateReceiptSummaryAndPreview();
    }

    private void ClearChargesButton_Click(object sender, RoutedEventArgs e)
    {
        _tuitionAllocations.Clear();
        foreach (var box in _tuitionAmountBoxes.Values)
        {
            box.Text = string.Empty;
        }

        _extraCharges.Clear();
        PosTenderedBox.Text = string.Empty;
        RenderExtraCharges();
        UpdateReceiptSummaryAndPreview();
    }

    private void AddServiceChargeButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement anchor)
        {
            return;
        }

        var flyout = new MenuFlyout();
        var fees = _studentCashierContext?.FeeCatalog is { Count: > 0 } catalog
            ? catalog
            :
            [
                new CashierFeeOptionDto("transcript_of_records", "Transcript of Records"),
                new CashierFeeOptionDto("certification", "Certification"),
                new CashierFeeOptionDto("special_exam", "Special Exam"),
                new CashierFeeOptionDto("id_replacement", "ID Replacement"),
                new CashierFeeOptionDto("lace_replacement", "Lace Replacement"),
                new CashierFeeOptionDto("registration_fee", "Registration Fee"),
                new CashierFeeOptionDto("miscelanous_fee", "Miscellaneous Fee"),
                new CashierFeeOptionDto("diploma_or_certificate", "Diploma / Certificate"),
                new CashierFeeOptionDto("others", "Other Fee"),
            ];

        foreach (var fee in fees)
        {
            var capturedFee = fee;
            var item = new MenuFlyoutItem { Text = fee.Label };
            item.Click += (_, _) => AddFeeLineItem(capturedFee);
            flyout.Items.Add(item);
        }

        var inventory = _studentCashierContext?.InventoryItems ?? [];
        if (inventory.Count > 0)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            var storeSub = new MenuFlyoutSubItem { Text = $"Campus Store Items ({inventory.Count})" };
            foreach (var prod in inventory)
            {
                var capturedProd = prod;
                var item = new MenuFlyoutItem { Text = $"{prod.Name}  —  ₱{prod.Price:N2}" };
                item.Click += (_, _) => AddInventoryLineItem(capturedProd);
                storeSub.Items.Add(item);
            }

            flyout.Items.Add(storeSub);
        }

        flyout.ShowAt(anchor);
    }

    private void AddFeeLineItem(CashierFeeOptionDto fee)
    {
        var charge = new DraftExtraCharge
        {
            RowId = Guid.NewGuid().ToString("N"),
            Kind = "fee",
            FeeKey = fee.Key,
            Label = fee.Label,
            Amount = 0,
        };
        _extraCharges.Add(charge);
        RenderExtraCharges(focusRowId: charge.RowId);
        UpdateReceiptSummaryAndPreview();
    }

    private void AddInventoryLineItem(CashierInventoryItemDto product)
    {
        if (!long.TryParse(product.Id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var prodId))
        {
            return;
        }

        var existing = _extraCharges.FirstOrDefault(c => c.Kind == "item" && c.ProductId == prodId);
        if (existing is not null)
        {
            existing.Quantity = Math.Min(100, existing.Quantity + 1);
            existing.Amount = Math.Round(existing.UnitPrice * existing.Quantity, 2);
            RenderExtraCharges();
            UpdateReceiptSummaryAndPreview();
            return;
        }

        _extraCharges.Add(new DraftExtraCharge
        {
            RowId = Guid.NewGuid().ToString("N"),
            Kind = "item",
            ProductId = prodId,
            Label = product.Name,
            UnitPrice = product.Price,
            Quantity = 1,
            Amount = Math.Round(product.Price, 2),
        });
        RenderExtraCharges();
        UpdateReceiptSummaryAndPreview();
    }

    private void RenderExtraCharges(string? focusRowId = null)
    {
        PosExtraChargesPanel.Children.Clear();
        PosExtraChargesEmptyText.Visibility = _extraCharges.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var mono = new FontFamily("Cascadia Mono, Consolas");
        TextBox? boxToFocus = null;

        foreach (var charge in _extraCharges)
        {
            var captured = charge;
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(new TextBlock
            {
                Text = charge.Label,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            left.Children.Add(new TextBlock
            {
                Text = charge.Kind == "item"
                    ? $"Campus Item · ₱{charge.UnitPrice:N2} each"
                    : "School Service / Fee",
                FontSize = 11,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });
            Grid.SetColumn(left, 0);
            row.Children.Add(left);

            if (charge.Kind == "fee")
            {
                var amtBox = new TextBox
                {
                    Width = 116,
                    PlaceholderText = "0.00",
                    FontFamily = mono,
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center,
                    Text = charge.Amount > 0 ? charge.Amount.ToString("0.00", CultureInfo.InvariantCulture) : string.Empty,
                };
                amtBox.TextChanged += (_, _) =>
                {
                    captured.Amount = ParsePeso(amtBox.Text);
                    UpdateReceiptSummaryAndPreview();
                };
                if (focusRowId == charge.RowId)
                {
                    boxToFocus = amtBox;
                }

                Grid.SetColumn(amtBox, 1);
                row.Children.Add(amtBox);
            }
            else
            {
                var stepper = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
                var minusBtn = new Button { Content = "−", Width = 28, Height = 28, Padding = new Thickness(0) };
                var qtyText = new TextBlock
                {
                    Text = charge.Quantity.ToString(CultureInfo.InvariantCulture),
                    FontFamily = mono,
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center,
                    MinWidth = 20,
                    TextAlignment = TextAlignment.Center,
                };
                var plusBtn = new Button { Content = "+", Width = 28, Height = 28, Padding = new Thickness(0) };
                var lineTotal = new TextBlock
                {
                    Text = $"₱{charge.Amount:N2}",
                    FontFamily = mono,
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center,
                    MinWidth = 76,
                    TextAlignment = TextAlignment.Right,
                };

                minusBtn.Click += (_, _) =>
                {
                    if (captured.Quantity > 1)
                    {
                        captured.Quantity--;
                        captured.Amount = Math.Round(captured.UnitPrice * captured.Quantity, 2);
                        RenderExtraCharges();
                        UpdateReceiptSummaryAndPreview();
                    }
                };
                plusBtn.Click += (_, _) =>
                {
                    if (captured.Quantity < 100)
                    {
                        captured.Quantity++;
                        captured.Amount = Math.Round(captured.UnitPrice * captured.Quantity, 2);
                        RenderExtraCharges();
                        UpdateReceiptSummaryAndPreview();
                    }
                };

                stepper.Children.Add(minusBtn);
                stepper.Children.Add(qtyText);
                stepper.Children.Add(plusBtn);
                stepper.Children.Add(lineTotal);
                Grid.SetColumn(stepper, 1);
                row.Children.Add(stepper);
            }

            var removeBtn = new Button
            {
                Width = 28,
                Height = 28,
                Padding = new Thickness(0),
                Style = (Style)Application.Current.Resources["KoIconButtonStyle"],
                Content = new FontIcon { Glyph = "\uE711", FontSize = 10.5 },
            };
            ToolTipService.SetToolTip(removeBtn, $"Remove {charge.Label}");
            removeBtn.Click += (_, _) =>
            {
                _extraCharges.RemoveAll(c => c.RowId == captured.RowId);
                RenderExtraCharges();
                UpdateReceiptSummaryAndPreview();
            };
            Grid.SetColumn(removeBtn, 2);
            row.Children.Add(removeBtn);

            PosExtraChargesPanel.Children.Add(new Border
            {
                Padding = new Thickness(12, 8, 8, 8),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Child = row,
            });
        }

        if (boxToFocus is not null)
        {
            DispatcherQueue.TryEnqueue(() => boxToFocus.Focus(FocusState.Programmatic));
        }
    }

    private (double TuitionTotal, double ServicesTotal, double GrandTotal, List<ReceiptLineItem> ReceiptLines, List<RecordPaymentItemRequest> ApiItems, bool UseLegacyFlatPayload, string? AllocationError)
        BuildCurrentChargeBreakdown()
    {
        var terms = _studentCashierContext?.UnpaidTuitions ?? [];
        var receiptLines = new List<ReceiptLineItem>();
        var apiItems = new List<RecordPaymentItemRequest>();
        var tuitionTotal = 0.0;
        var servicesTotal = 0.0;
        var hasLegacyFallbackTerm = false;

        foreach (var term in terms)
        {
            if (!_tuitionAllocations.TryGetValue(term.Id, out var amt) || amt <= 0)
            {
                continue;
            }

            if (amt > term.Balance + 0.005)
            {
                return (0, 0, 0, [], [], false, $"Amount for {term.TermLabel} (₱{amt:N2}) exceeds its balance of ₱{term.Balance:N2}.");
            }

            tuitionTotal = Math.Round(tuitionTotal + amt, 2);
            receiptLines.Add(new ReceiptLineItem($"Tuition · {term.TermLabel}", amt));

            if (long.TryParse(term.Id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numericId) && numericId > 0)
            {
                apiItems.Add(new RecordPaymentItemRequest(Type: "tuition", TuitionId: numericId, Amount: amt));
            }
            else
            {
                hasLegacyFallbackTerm = true;
            }
        }

        foreach (var charge in _extraCharges)
        {
            if (charge.Kind == "fee" && charge.Amount > 0 && !string.IsNullOrWhiteSpace(charge.FeeKey))
            {
                var amt = Math.Round(charge.Amount, 2);
                servicesTotal = Math.Round(servicesTotal + amt, 2);
                receiptLines.Add(new ReceiptLineItem(charge.Label, amt));
                apiItems.Add(new RecordPaymentItemRequest(Type: "fee", FeeKey: charge.FeeKey, Amount: amt));
            }
            else if (charge.Kind == "item" && charge.ProductId is > 0 && charge.Quantity > 0)
            {
                var amt = Math.Round(charge.UnitPrice * charge.Quantity, 2);
                servicesTotal = Math.Round(servicesTotal + amt, 2);
                var label = charge.Quantity > 1 ? $"{charge.Label} × {charge.Quantity}" : charge.Label;
                receiptLines.Add(new ReceiptLineItem(label, amt));
                apiItems.Add(new RecordPaymentItemRequest(Type: "item", Id: charge.ProductId, Quantity: charge.Quantity));
            }
        }

        var grandTotal = Math.Round(tuitionTotal + servicesTotal, 2);
        var useLegacyFlat = hasLegacyFallbackTerm && apiItems.Count == 0 && servicesTotal <= 0;
        return (tuitionTotal, servicesTotal, grandTotal, receiptLines, apiItems, useLegacyFlat, null);
    }

    // ── Student Payment History & Quick Institutional Links ─────────────────

    private async Task LoadSelectedStudentHistoryAsync(StudentItemDto student)
    {
        _studentHistoryCts?.Cancel();
        _studentHistoryCts = new CancellationTokenSource();
        var ct = _studentHistoryCts.Token;

        PosHistoryLoadingRing.IsActive = true;
        PosHistoryLoadingRing.Visibility = Visibility.Visible;
        PosHistoryLoadingSkeleton.Visibility = Visibility.Visible;
        PosHistoryEmptyText.Visibility = Visibility.Collapsed;
        PosHistoryRowsPanel.Visibility = Visibility.Collapsed;

        try
        {
            var res = await _workspaceService.GetPaymentsAsync(student.StudentId, ct);
            if (ct.IsCancellationRequested || _selectedPosStudent is null || !string.Equals(_selectedPosStudent.Id, student.Id, StringComparison.Ordinal))
            {
                return;
            }

            var remote = res.IsSuccess && res.Data is not null
                ? res.Data.Where(p => string.Equals(p.StudentId, student.StudentId, StringComparison.OrdinalIgnoreCase)).ToList()
                : [];

            var merged = new List<PaymentItemDto>(remote);
            foreach (var sessionEntry in _shiftService.Entries.Where(e => string.Equals(e.StudentId, student.StudentId, StringComparison.OrdinalIgnoreCase)))
            {
                if (!merged.Any(m => string.Equals(m.ReceiptNumber, sessionEntry.ReceiptNumber, StringComparison.OrdinalIgnoreCase)))
                {
                    merged.Insert(0, new PaymentItemDto(
                        Id: sessionEntry.ReceiptNumber,
                        StudentName: sessionEntry.StudentName,
                        StudentId: sessionEntry.StudentId,
                        ReceiptNumber: sessionEntry.ReceiptNumber,
                        PaymentMethod: sessionEntry.PaymentMethod,
                        Amount: sessionEntry.Amount,
                        Status: "Paid",
                        PaidAt: sessionEntry.Timestamp.ToLocalTime().ToString("MMM dd, h:mm tt", CultureInfo.InvariantCulture),
                        CashierName: ResolveEffectiveCashierSignature(),
                        PrimaryCategoryLabel: "Payment",
                        Description: sessionEntry.ReferenceNumber is { Length: > 0 } r ? $"Ref: {r}" : "Recorded this session"));
                }
            }

            _selectedStudentPayments = merged;
            RenderStudentHistory();
        }
        catch (TaskCanceledException)
        {
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                PosHistoryLoadingRing.IsActive = false;
                PosHistoryLoadingRing.Visibility = Visibility.Collapsed;
                PosHistoryLoadingSkeleton.Visibility = Visibility.Collapsed;
                PosHistoryRowsPanel.Visibility = Visibility.Visible;
                if (_selectedStudentPayments.Count == 0)
                {
                    PosHistoryEmptyText.Visibility = Visibility.Visible;
                }
            }
        }
    }

    private void RenderStudentHistory()
    {
        PosHistoryRowsPanel.Children.Clear();
        PosHistoryCountText.Text = _selectedStudentPayments.Count.ToString(CultureInfo.InvariantCulture);

        if (_selectedPosStudent is null)
        {
            PosHistoryEmptyText.Text = "Select a student to view prior receipts and payment history.";
            PosHistoryEmptyText.Visibility = Visibility.Visible;
            return;
        }

        if (_selectedStudentPayments.Count == 0)
        {
            PosHistoryEmptyText.Text = "No recorded payments for this student yet.";
            PosHistoryEmptyText.Visibility = Visibility.Visible;
            return;
        }

        PosHistoryEmptyText.Visibility = Visibility.Collapsed;
        var mono = new FontFamily("Cascadia Mono, Consolas");

        foreach (var pay in _selectedStudentPayments.Take(6))
        {
            var capturedPay = pay;
            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(new TextBlock
            {
                Text = pay.ReceiptNumber,
                FontFamily = mono,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            left.Children.Add(new TextBlock
            {
                Text = $"{pay.PaymentMethod} · {pay.PaidAt}",
                FontSize = 11,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            var amt = new TextBlock
            {
                Text = pay.AmountFormatted,
                FontFamily = mono,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = BrushOf("KoSuccessBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            };

            var openReceiptBtn = new Button
            {
                Width = 30,
                Height = 30,
                Padding = new Thickness(0),
                Style = (Style)Application.Current.Resources["KoIconButtonStyle"],
                Content = new FontIcon { Glyph = "\uE8A5", FontSize = 12.5 },
            };
            ToolTipService.SetToolTip(openReceiptBtn, $"Open Official Receipt PDF ({pay.ReceiptNumber})");
            openReceiptBtn.Click += async (_, _) => await OpenOfficialReceiptPdfAsync(BuildReceiptPayloadFromLedgerPayment(capturedPay));

            Grid.SetColumn(left, 0);
            Grid.SetColumn(amt, 1);
            Grid.SetColumn(openReceiptBtn, 2);
            row.Children.Add(left);
            row.Children.Add(amt);
            row.Children.Add(openReceiptBtn);

            PosHistoryRowsPanel.Children.Add(new Border
            {
                Padding = new Thickness(10, 7, 6, 7),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Child = row,
            });
        }
    }

    private void PosOpenProfileButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedPosStudent is null)
        {
            return;
        }

        var cleanName = CashierWorkflowHelper.CleanStudentDisplayName(_selectedPosStudent.FullName);
        var navArgs = new StudentDetailNavArgs(_selectedPosStudent.Id, [_selectedPosStudent.Id]);
        if (App.MainWindowInstance is not null)
        {
            App.MainWindowInstance.OpenPageInTab("students", typeof(StudentDetailPage), navArgs, cleanName, "\uE77B");
        }
        else
        {
            Frame?.Navigate(typeof(StudentDetailPage), navArgs);
        }
    }

    private async void PosViewSoaButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedPosStudent is null || _isDialogOpen || XamlRoot is null)
        {
            return;
        }

        var student = _selectedPosStudent;
        var cleanName = CashierWorkflowHelper.CleanStudentDisplayName(student.FullName);
        await ActionModalHelper.RunButtonBusyAsync(PosViewSoaButton, "Loading SOA...", async () =>
        {
            var doc = await _documentService.FetchDocumentAsync(
                $"/api/v1/admin/students/{Uri.EscapeDataString(student.Id)}/soa",
                $"SOA_{student.StudentId}.pdf",
                $"Statement of Account — {cleanName}",
                previewSubtitle: $"{student.StudentId} · {student.Program} · {student.YearLevel}",
                previewLines:
                [
                    "STATEMENT OF ACCOUNT",
                    $"Student: {cleanName} ({student.StudentId})",
                    $"Assessed Tuition: {student.TuitionFormatted}",
                    $"Total Paid: {student.PaidFormatted}",
                    $"Remaining Balance: {student.BalanceFormatted}",
                ]);

            if (!doc.IsSuccess)
            {
                ShowPosFeedback(doc.ErrorMessage ?? "Could not load Statement of Account.", InfoBarSeverity.Warning);
                return;
            }

            await ShowDialogSafelyAsync(new DocumentPreviewDialog(doc) { XamlRoot = XamlRoot });
        });
    }

    // ── Payment Method, Optional Change Calculator & Summary ────────────────

    private void CashBillChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag)
        {
            return;
        }

        if (tag == "exact")
        {
            var (_, _, total, _, _, _, _) = BuildCurrentChargeBreakdown();
            PosTenderedBox.Text = total > 0 ? total.ToString("0.00", CultureInfo.InvariantCulture) : string.Empty;
        }
        else if (double.TryParse(tag, NumberStyles.Float, CultureInfo.InvariantCulture, out var bill))
        {
            PosTenderedBox.Text = bill.ToString("0.00", CultureInfo.InvariantCulture);
        }

        UpdateReceiptSummaryAndPreview();
    }

    private void QuickParticularChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string text)
        {
            PosRemarksBox.Text = text;
            UpdateReceiptSummaryAndPreview();
        }
    }

    private void PosPaymentMethodComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        UpdatePaymentMethodContextUi();
        UpdateReceiptSummaryAndPreview();
    }

    private void PosAmountOrTender_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateReceiptSummaryAndPreview();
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

    private void UpdateReceiptSummaryAndPreview()
    {
        var (tuitionTotal, servicesTotal, grandTotal, receiptLines, _, _, allocationError) = BuildCurrentChargeBreakdown();
        var method = GetSelectedPaymentMethod();
        var isCash = string.Equals(method, "Cash", StringComparison.OrdinalIgnoreCase);
        var tendered = isCash && _isChangeCalcExpanded ? ParsePeso(PosTenderedBox.Text) : 0;

        PosReceiptTotalText.Text = $"₱{grandTotal:N2}";

        if (allocationError is not null)
        {
            PosReceiptLinesBreakdownText.Text = allocationError;
            PosReceiptLinesBreakdownText.Foreground = BrushOf("KoDangerBrush");
            PosReceiptTotalCard.BorderBrush = BrushOf("KoDangerBrush");
        }
        else if (receiptLines.Count == 0)
        {
            PosReceiptLinesBreakdownText.Text = "Enter a tuition amount or add a service above";
            PosReceiptLinesBreakdownText.Foreground = BrushOf("TextFillColorSecondaryBrush");
            PosReceiptTotalCard.BorderBrush = BrushOf("KoHairlineBorderBrush");
        }
        else
        {
            var parts = new List<string> { $"{receiptLines.Count} {(receiptLines.Count == 1 ? "line" : "lines")}" };
            if (tuitionTotal > 0) parts.Add($"Tuition ₱{tuitionTotal:N2}");
            if (servicesTotal > 0) parts.Add($"Services ₱{servicesTotal:N2}");
            parts.Add(method);
            PosReceiptLinesBreakdownText.Text = string.Join(" · ", parts);
            PosReceiptLinesBreakdownText.Foreground = BrushOf("TextFillColorSecondaryBrush");
            PosReceiptTotalCard.BorderBrush = BrushOf("KoHairlineBorderBrush");
        }

        if (isCash && tendered > 0)
        {
            var diff = Math.Round(tendered - grandTotal, 2);
            if (diff < 0)
            {
                PosChangeLabel.Text = "SHORT BY";
                PosChangeAmountText.Text = $"₱{Math.Abs(diff):N2}";
                PosChangeAmountText.Foreground = BrushOf("KoDangerBrush");
                PosCashTenderSection.BorderBrush = BrushOf("KoDangerBrush");
            }
            else
            {
                PosChangeLabel.Text = "CHANGE DUE";
                PosChangeAmountText.Text = $"₱{diff:N2}";
                PosChangeAmountText.Foreground = BrushOf("KoSuccessBrush");
                PosCashTenderSection.BorderBrush = BrushOf("KoSuccessBrush");
            }
        }
        else
        {
            PosChangeLabel.Text = "EXACT CASH";
            PosChangeAmountText.Text = "₱0.00";
            PosChangeAmountText.Foreground = BrushOf("TextFillColorPrimaryBrush");
            PosCashTenderSection.BorderBrush = BrushOf("KoHairlineBorderBrush");
        }

        var currentOutstanding = _studentCashierContext?.OutstandingBalance ?? _selectedPosStudent?.Balance ?? 0;
        var balAfter = _selectedPosStudent is not null
            ? Math.Max(0, Math.Round(currentOutstanding - tuitionTotal, 2))
            : 0;

        if (_selectedPosStudent is not null && tuitionTotal > 0 && balAfter <= 0)
        {
            PosBalanceAfterLabel.Text = "Tuition:";
            PosBalanceAfterText.Text = "Full settlement";
            PosBalanceAfterText.Foreground = BrushOf("KoSuccessBrush");
            PosBalanceAfterPill.Background = BrushOf("KoSuccessSoftBrush");
        }
        else
        {
            PosBalanceAfterLabel.Text = "Tuition after:";
            PosBalanceAfterText.Text = $"₱{balAfter:N2}";
            PosBalanceAfterText.Foreground = BrushOf("TextFillColorPrimaryBrush");
            PosBalanceAfterPill.Background = BrushOf("KoSurfaceCardBrush");
        }

        if (_deskSettings.Mode == CashierWorkflowMode.ThermalPos)
        {
            if (_selectedPosStudent is not null && grandTotal > 0)
            {
                var composed = CashierWorkflowHelper.ComposePaymentMetadata(
                    _deskSettings,
                    method,
                    PosPaperOrBox.Text,
                    PosReferenceBox.Text,
                    PosRemarksBox.Text,
                    string.Empty);
                var previewPayload = BuildReceiptPayload(
                    receiptNumber: "OR-PREVIEW",
                    student: _selectedPosStudent,
                    amount: grandTotal,
                    method: method,
                    referenceNumber: composed.ReferenceNumber,
                    remarks: ReadOptionalPosText(PosRemarksBox.Text),
                    tendered: isCash && tendered > 0 ? tendered : null,
                    changeDue: isCash && tendered >= grandTotal && tendered > 0 ? Math.Round(tendered - grandTotal, 2) : null,
                    balanceAfter: balAfter,
                    lineItems: receiptLines);
                PosReceiptPreviewText.Text = _directPrintService.BuildReceiptTextPreview(previewPayload);
            }
            else
            {
                PosReceiptPreviewText.Text = "Select a student and add charge amounts to preview the thermal slip...";
            }
        }
    }

    private ReceiptPrintPayload BuildReceiptPayload(
        string receiptNumber,
        StudentItemDto student,
        double amount,
        string method,
        string? referenceNumber,
        string? remarks,
        double? tendered,
        double? changeDue,
        double balanceAfter,
        IReadOnlyList<ReceiptLineItem>? lineItems = null) =>
        new(
            InstitutionName: _brandingService.CurrentAppName,
            CampusName: _session.ActiveSchoolDisplay,
            TermLabel: _session.ActiveTermDisplay,
            ReceiptNumber: receiptNumber,
            PaidAt: DateTimeOffset.Now,
            CashierName: ResolveEffectiveCashierSignature(),
            StudentName: CashierWorkflowHelper.CleanStudentDisplayName(student.FullName),
            StudentId: student.StudentId,
            Program: $"{student.Program} · {student.YearLevel}",
            PaymentMethod: method,
            ReferenceNumber: referenceNumber,
            AmountPaid: amount,
            CashTendered: tendered,
            ChangeDue: changeDue,
            BalanceAfter: balanceAfter,
            Remarks: remarks,
            LineItems: lineItems is { Count: > 0 } ? new List<ReceiptLineItem>(lineItems) : null);

    private ReceiptPrintPayload BuildReceiptPayloadFromLedgerPayment(PaymentItemDto pay) =>
        new(
            InstitutionName: _brandingService.CurrentAppName,
            CampusName: _session.ActiveSchoolDisplay,
            TermLabel: _session.ActiveTermDisplay,
            ReceiptNumber: pay.ReceiptNumber,
            PaidAt: DateTimeOffset.Now,
            CashierName: string.IsNullOrWhiteSpace(pay.CashierName) ? ResolveEffectiveCashierSignature() : pay.CashierName,
            StudentName: CashierWorkflowHelper.CleanStudentDisplayName(pay.StudentName),
            StudentId: pay.StudentId,
            Program: pay.PrimaryCategoryLabel,
            PaymentMethod: pay.PaymentMethod,
            ReferenceNumber: pay.ReceiptNumber,
            AmountPaid: pay.Amount,
            CashTendered: null,
            ChangeDue: null,
            BalanceAfter: null,
            Remarks: string.IsNullOrWhiteSpace(pay.Description) ? pay.PrimaryCategoryLabel : pay.Description);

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

    private async void RefreshAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        await RefreshCurrentViewAsync();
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
            ShowPosFeedback("Select or scan a student account before recording a payment.", InfoBarSeverity.Warning);
            return;
        }

        var (tuitionTotal, _, grandTotal, receiptLines, apiItems, useLegacyFlat, allocationError) = BuildCurrentChargeBreakdown();
        if (allocationError is not null)
        {
            ShowPosFeedback(allocationError, InfoBarSeverity.Warning);
            return;
        }

        if (grandTotal <= 0 || receiptLines.Count == 0)
        {
            ShowPosFeedback("Enter a tuition amount or add a service / fee before recording.", InfoBarSeverity.Warning);
            return;
        }

        _isPostingPayment = true;
        try
        {
            await ExecutePosPaymentBodyAsync(grandTotal, tuitionTotal, receiptLines, apiItems, useLegacyFlat);
        }
        finally
        {
            _isPostingPayment = false;
        }
    }

    private async Task ExecutePosPaymentBodyAsync(
        double grandTotal,
        double tuitionTotal,
        List<ReceiptLineItem> receiptLines,
        List<RecordPaymentItemRequest> apiItems,
        bool useLegacyFlat)
    {
        if (_selectedPosStudent is not { } posStudent)
        {
            ShowPosFeedback("Select or scan a student account before recording a payment.", InfoBarSeverity.Warning);
            return;
        }

        var method = GetSelectedPaymentMethod();
        var isCash = string.Equals(method, "Cash", StringComparison.OrdinalIgnoreCase);
        var tendered = isCash && _isChangeCalcExpanded ? ParsePeso(PosTenderedBox.Text) : 0;
        if (isCash && tendered > 0 && tendered < grandTotal)
        {
            ShowPosFeedback($"Cash handed (₱{tendered:N2}) is less than the receipt total (₱{grandTotal:N2}).", InfoBarSeverity.Error);
            return;
        }

        var settingsSnapshot = _deskSettings;
        var paperOrInput = ReadOptionalPosText(PosPaperOrBox.Text);
        var composed = CashierWorkflowHelper.ComposePaymentMetadata(
            settingsSnapshot,
            method,
            paperOrInput,
            PosReferenceBox.Text,
            PosRemarksBox.Text,
            string.Empty);

        if (composed.ValidationError is not null)
        {
            ShowPosFeedback(composed.ValidationError, InfoBarSeverity.Warning);
            PosPaperOrBox.Focus(FocusState.Programmatic);
            return;
        }

        var currentOutstanding = _studentCashierContext?.OutstandingBalance ?? posStudent.Balance;
        PosPostPaymentButton.IsEnabled = false;
        PosPostSpinner.IsActive = true;
        PosPostSpinner.Visibility = Visibility.Visible;
        PosPostButtonLabel.Text = "Recording Payment...";

        ReceiptPrintPayload? pdfPreviewToOpen = null;
        try
        {
            var postingContext = _session.Context;
            var isDemo = _session.IsDemoPreview;
            var draft = BuildReceiptPayload(
                receiptNumber: "OR-PREVIEW",
                student: posStudent,
                amount: grandTotal,
                method: method,
                referenceNumber: composed.ReferenceNumber,
                remarks: string.IsNullOrWhiteSpace(composed.Remarks) ? null : composed.Remarks,
                tendered: isCash && tendered > 0 ? tendered : null,
                changeDue: null,
                balanceAfter: Math.Max(0, Math.Round(currentOutstanding - tuitionTotal, 2)),
                lineItems: receiptLines);

            var isThermalMode = settingsSnapshot.Mode == CashierWorkflowMode.ThermalPos;
            var submission = new PosPaymentReceiptSubmission(
                posStudent.Id,
                draft,
                AutoPrint: isThermalMode && PosAutoPrintCheckBox.IsChecked == true,
                KickDrawer: isThermalMode && PosKickDrawerCheckBox.IsChecked == true);

            var req = new RecordPaymentRequest(
                StudentQuery: submission.Draft.StudentId,
                Amount: submission.Draft.AmountPaid,
                PaymentMethod: submission.Draft.PaymentMethod,
                ReferenceNumber: submission.Draft.ReferenceNumber,
                Remarks: submission.Draft.Remarks,
                Items: useLegacyFlat || apiItems.Count == 0 ? null : apiItems);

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
                CashierWorkflowHelper.CleanStudentDisplayName(recorded.StudentName),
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

            if (updateCurrentStudent && isThermalMode)
            {
                PosReceiptPreviewText.Text = _directPrintService.BuildReceiptTextPreview(postedReceipt);
            }

            PosPostSuccessActions.Visibility = Visibility.Visible;

            App.Services.GetRequiredService<WorkstationActivityService>().Record(
                category: "payment",
                title: $"Collected ₱{recorded.Amount:N2} · {recorded.ReceiptNumber}",
                subtitle: $"{CashierWorkflowHelper.CleanStudentDisplayName(recorded.StudentName)} ({recorded.StudentId}) · {recorded.PaymentMethod}",
                routeTag: "finance",
                receiptPayload: postedReceipt);

            if (settingsSnapshot.Mode == CashierWorkflowMode.PaperBooklet
                && settingsSnapshot.AutoIncrementPaperOr
                && !string.IsNullOrWhiteSpace(paperOrInput))
            {
                var nextOr = CashierWorkflowHelper.IncrementOrNumber(paperOrInput);
                if (!string.IsNullOrWhiteSpace(nextOr) && !string.Equals(nextOr, paperOrInput, StringComparison.Ordinal))
                {
                    PosPaperOrBox.Text = nextOr;
                    _deskSettings = _deskSettings with { NextPaperOrNumber = nextOr };
                    _profileService.SetCashierDeskSettings(CashierSettingsScope, _deskSettings);
                }
            }

            var receiptNote = string.Empty;
            var shouldOpenPdfPreview = false;

            if (!sameStudent)
            {
                receiptNote = " · Server returned a different student ID. Verify the posted receipt before printing.";
            }
            else if (settingsSnapshot.Mode == CashierWorkflowMode.ThermalPos)
            {
                if (submission.AutoPrint && _directPrintService.HasDefaultReceiptPrinter)
                {
                    var shouldKick = submission.ShouldKickDrawer(recorded);
                    var printRes = await Task.Run(() => _directPrintService.PrintThermalReceipt(
                        postedReceipt,
                        kickCashDrawer: shouldKick));
                    receiptNote = printRes.IsSuccess
                        ? $" · Printed to {printRes.PrinterName}"
                        : $" · Print warning: {printRes.Message}";
                }
                else if (submission.ShouldKickDrawer(recorded) && _directPrintService.HasDefaultReceiptPrinter)
                {
                    _ = Task.Run(() => _directPrintService.KickCashDrawer());
                }
            }
            else if (settingsSnapshot.Mode == CashierWorkflowMode.StandardPdf && settingsSnapshot.OpenReceiptAfterPost)
            {
                if (_directPrintService.HasDefaultDocumentPrinter && _profileService.Preferences.SilentPrintDocuments)
                {
                    var pdfResult = await _documentService.RenderCashierReceiptAsync(postedReceipt);
                    if (pdfResult.IsSuccess && pdfResult.Bytes.Length > 0)
                    {
                        var printRes = await _directPrintService.PrintPdfSilentlyAsync(pdfResult.Bytes, pdfResult.Title);
                        receiptNote = printRes.IsSuccess
                            ? $" · Printed Official Receipt PDF to {printRes.PrinterName}"
                            : $" · Print warning: {printRes.Message}";
                    }
                }
                else
                {
                    shouldOpenPdfPreview = true;
                }
            }
            else if (settingsSnapshot.Mode == CashierWorkflowMode.PaperBooklet && !string.IsNullOrWhiteSpace(paperOrInput))
            {
                receiptNote = $" · Paper O.R. {paperOrInput} logged";
            }

            if (updateCurrentStudent && currentStudent is not null)
            {
                var updated = currentStudent with { Balance = recorded.BalanceAfter };
                _selectedPosStudent = updated;
                _tuitionAllocations.Clear();
                _extraCharges.Clear();
                PosTenderedBox.Text = string.Empty;
                PosReferenceBox.Text = string.Empty;
                PosRemarksBox.Text = string.Empty;

                UpdateStudentFinancialTiles(updated);
                ApplyAccountStandingBadge(updated);
                RenderExtraCharges();
                UpdateReceiptSummaryAndPreview();

                _ = LoadSelectedStudentCashierContextAsync(updated);
                _ = LoadSelectedStudentHistoryAsync(updated);
            }

            if (sameContext)
            {
                PatchPosStudentBalanceOptimistically(recorded.StudentId, recorded.BalanceAfter);
            }

            var linesSummary = receiptLines.Count == 1
                ? receiptLines[0].Label
                : $"{receiptLines.Count} items";
            ShowPosFeedback(
                $"Recorded {recorded.ReceiptNumber} ({linesSummary}) for {recorded.StudentId} · ₱{recorded.Amount:N2} ({recorded.PaymentMethod}). Remaining tuition: ₱{recorded.BalanceAfter:N2}{receiptNote}",
                sameStudent ? InfoBarSeverity.Success : InfoBarSeverity.Warning);

            if (updateCurrentStudent)
            {
                var refreshQuery = PosStudentSearchBox.Text.Trim();
                _ = LoadPosStudentsAsync(refreshQuery, autoSelectFirst: false);
            }

            if (shouldOpenPdfPreview && XamlRoot is not null)
            {
                pdfPreviewToOpen = postedReceipt;
            }
        }
        finally
        {
            PosPostSpinner.IsActive = false;
            PosPostSpinner.Visibility = Visibility.Collapsed;
            var desc = CashierWorkflowHelper.Describe(
                _deskSettings.Mode,
                _directPrintService.HasDefaultDocumentPrinter,
                _profileService.Preferences.SilentPrintDocuments);
            PosPostButtonLabel.Text = desc.PrimaryActionLabel;
            PosPostButtonGlyph.Glyph = desc.PrimaryActionGlyph;
            PosPostPaymentButton.IsEnabled = true;
        }

        if (pdfPreviewToOpen is not null)
        {
            await OpenOfficialReceiptPdfAsync(pdfPreviewToOpen);
        }
    }

    private async Task OpenOfficialReceiptPdfAsync(ReceiptPrintPayload receipt)
    {
        if (_isDialogOpen || XamlRoot is null)
        {
            return;
        }

        try
        {
            var pdf = await _documentService.RenderCashierReceiptAsync(receipt);
            if (!pdf.IsSuccess)
            {
                ShowPosFeedback(pdf.ErrorMessage ?? "Could not generate Official Receipt PDF.", InfoBarSeverity.Warning);
                return;
            }

            await ShowDialogSafelyAsync(new DocumentPreviewDialog(pdf) { XamlRoot = XamlRoot });
        }
        catch (Exception ex)
        {
            ShowPosFeedback($"Could not render Official Receipt PDF: {ex.Message}", InfoBarSeverity.Error);
        }
    }

    private async void PosViewPdfReceiptButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastPrintedReceipt is null)
        {
            return;
        }

        await OpenOfficialReceiptPdfAsync(_lastPrintedReceipt);
    }

    private void PosCopyOrNumberButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastPrintedReceipt is null)
        {
            return;
        }

        var dp = new DataPackage();
        dp.SetText(_lastPrintedReceipt.ReceiptNumber);
        Clipboard.SetContent(dp);
        ShowPosFeedback($"Copied {_lastPrintedReceipt.ReceiptNumber} to clipboard.", InfoBarSeverity.Informational);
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
        _studentCashierContext = null;
        _selectedStudentPayments = [];
        _tuitionAllocations.Clear();
        _tuitionAmountBoxes.Clear();
        _extraCharges.Clear();
        PosStudentSearchBox.Text = string.Empty;
        PosTenderedBox.Text = string.Empty;
        PosReferenceBox.Text = string.Empty;
        PosRemarksBox.Text = string.Empty;
        PosPostSuccessActions.Visibility = Visibility.Collapsed;
        PosFeedbackBar.IsOpen = false;
        PosStudentQuickLinks.Visibility = Visibility.Collapsed;
        PosPriorBalanceBanner.Visibility = Visibility.Collapsed;
        PosStudentNameText.Text = "Select a student to begin";
        PosStudentMetaText.Text = "Search by student ID or name above";
        PosClearanceText.Text = "Ready";
        PosClearanceBadge.Background = BrushOf("KoSurfaceSubtleBrush");
        PosClearanceText.Foreground = BrushOf("TextFillColorSecondaryBrush");
        PosTuitionText.Text = "₱0.00";
        PosPaidText.Text = "₱0.00";
        PosBalanceText.Text = "₱0.00";
        PosPaymentProgressBar.Value = 0;
        PosPaidPercentText.Text = "0% settled";
        RenderTuitionAllocationRows();
        RenderExtraCharges();
        RenderStudentHistory();
        RenderPosStudentMatches();
        SetStudentListExpanded(true);
        UpdateReceiptSummaryAndPreview();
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
            InfoBarSeverity.Success => "Payment Recorded",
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
        if (_isDialogOpen || XamlRoot is null)
        {
            return;
        }

        var mono = new FontFamily("Cascadia Mono, Consolas");
        var initialText = string.Empty;
        try
        {
            var clip = Clipboard.GetContent();
            if (clip.Contains(StandardDataFormats.Text))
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
        foreach (var item in new[] { "Bank Transfer", "GCash", "Maya", "Cash", "Check", "Credit Card", "Debit Card", "Online Payment" })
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
                        Remarks: row.Remarks ?? $"Batch payment import via {BrandConfig.AppName}");

                    var res = await _workspaceService.RecordPaymentAsync(req);
                    batchProgressBar.Value = i + 1;

                    if (res.IsSuccess && res.Data is { } recorded)
                    {
                        postedCount++;
                        postedTotal = Math.Round(postedTotal + recorded.Amount, 2);

                        _shiftService.RecordTransaction(
                            recorded.ReceiptNumber,
                            CashierWorkflowHelper.CleanStudentDisplayName(recorded.StudentName),
                            recorded.StudentId,
                            recorded.PaymentMethod,
                            recorded.Amount,
                            req.ReferenceNumber);

                        activityService.Record(
                            category: "payment",
                            title: $"Batch ₱{recorded.Amount:N2} · {recorded.ReceiptNumber}",
                            subtitle: $"{CashierWorkflowHelper.CleanStudentDisplayName(recorded.StudentName)} ({recorded.StudentId}) · {recorded.PaymentMethod}",
                            routeTag: "finance");

                        if (ReferenceEquals(postingContext, _session.Context))
                        {
                            PatchPosStudentBalanceOptimistically(recorded.StudentId, recorded.BalanceAfter);
                            if (_selectedPosStudent is not null
                                && string.Equals(_selectedPosStudent.StudentId, recorded.StudentId, StringComparison.OrdinalIgnoreCase))
                            {
                                var updated = _selectedPosStudent with { Balance = recorded.BalanceAfter };
                                _selectedPosStudent = updated;
                                UpdateStudentFinancialTiles(updated);
                                ApplyAccountStandingBadge(updated);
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

        await ShowDialogSafelyAsync(dialog);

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
                if (_selectedPosStudent is not null)
                {
                    _ = LoadSelectedStudentCashierContextAsync(_selectedPosStudent);
                    _ = LoadSelectedStudentHistoryAsync(_selectedPosStudent);
                }
            }
            else
            {
                _ = LoadDataAsync(isSoftRefresh: true);
            }
        }
    }

    // ── Fluent 2 Collection Summary / Shift Reconciliation Dialog ───────────

    private async void ShiftXReadingButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isDialogOpen || XamlRoot is null)
        {
            return;
        }

        var isThermal = _deskSettings.Mode == CashierWorkflowMode.ThermalPos;
        var xText = _shiftService.BuildXReadingText(
            _brandingService.CurrentAppName,
            ResolveEffectiveCashierSignature(),
            _session.ActiveTermDisplay,
            _profileService.Preferences.ReceiptPaperWidthMm);

        var mono = new FontFamily("Cascadia Mono, Consolas");
        var entries = _shiftService.Entries;
        var byMethod = entries
            .GroupBy(x => x.PaymentMethod, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Sum(x => x.Amount))
            .ToList();

        var body = new StackPanel { Spacing = 14, MinWidth = 460 };

        body.Children.Add(new TextBlock
        {
            Text = $"Operator: {ResolveEffectiveCashierSignature()} · Started {_shiftService.ShiftStartedAt.ToLocalTime():h:mm tt} · {_session.ActiveTermDisplay}",
            FontSize = 11.5,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
        });

        var kpiGrid = new Grid { ColumnSpacing = 10 };
        kpiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        kpiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        kpiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        Border MakeTile(string label, string value, string? fgKey = null) => new()
        {
            Padding = new Thickness(12, 9, 12, 9),
            CornerRadius = new CornerRadius(6),
            Background = BrushOf("KoSurfaceSubtleBrush"),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
            Child = new StackPanel
            {
                Spacing = 2,
                Children =
                {
                    new TextBlock { Text = label, FontSize = 10, Foreground = BrushOf("TextFillColorSecondaryBrush") },
                    new TextBlock
                    {
                        Text = value,
                        FontFamily = mono,
                        FontSize = 15,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = fgKey is not null ? BrushOf(fgKey) : BrushOf("TextFillColorPrimaryBrush"),
                    },
                },
            },
        };

        var t1 = MakeTile("RECEIPTS", entries.Count.ToString(CultureInfo.InvariantCulture));
        var t2 = MakeTile(isThermal ? "CASH DRAWER" : "CASH COLLECTED", $"₱{_shiftService.CashTotal:N2}", "KoSuccessBrush");
        var t3 = MakeTile("TOTAL COLLECTED", $"₱{_shiftService.GrandTotal:N2}");
        Grid.SetColumn(t1, 0);
        Grid.SetColumn(t2, 1);
        Grid.SetColumn(t3, 2);
        kpiGrid.Children.Add(t1);
        kpiGrid.Children.Add(t2);
        kpiGrid.Children.Add(t3);
        body.Children.Add(kpiGrid);

        var breakdownStack = new StackPanel { Spacing = 6 };
        breakdownStack.Children.Add(new TextBlock
        {
            Text = "COLLECTION BY PAYMENT METHOD",
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
        });

        if (byMethod.Count == 0)
        {
            breakdownStack.Children.Add(new TextBlock
            {
                Text = "No receipts posted in this workstation session yet.",
                FontSize = 12,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });
        }
        else
        {
            foreach (var grp in byMethod)
            {
                var row = new Grid();
                row.Children.Add(new TextBlock
                {
                    Text = $"{grp.Key} ({grp.Count()})",
                    FontSize = 12.5,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                row.Children.Add(new TextBlock
                {
                    Text = $"₱{grp.Sum(x => x.Amount):N2}",
                    FontFamily = mono,
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                breakdownStack.Children.Add(new Border
                {
                    Padding = new Thickness(10, 7, 10, 7),
                    CornerRadius = new CornerRadius(5),
                    Background = BrushOf("KoSurfaceSubtleBrush"),
                    Child = row,
                });
            }
        }
        body.Children.Add(breakdownStack);

        if (entries.Count > 0)
        {
            var recentStack = new StackPanel { Spacing = 4 };
            recentStack.Children.Add(new TextBlock
            {
                Text = "SESSION RECEIPTS",
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });
            foreach (var item in entries.Take(8))
            {
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Children.Add(new TextBlock
                {
                    Text = $"{item.ReceiptNumber} · {item.StudentName} ({item.PaymentMethod})",
                    FontSize = 11.5,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
                var amtTb = new TextBlock
                {
                    Text = $"₱{item.Amount:N2}",
                    FontFamily = mono,
                    FontSize = 11.5,
                    FontWeight = FontWeights.SemiBold,
                };
                Grid.SetColumn(amtTb, 1);
                row.Children.Add(amtTb);
                recentStack.Children.Add(row);
            }
            body.Children.Add(recentStack);
        }

        var canThermalPrint = isThermal && _directPrintService.HasDefaultReceiptPrinter;
        var dialog = new ContentDialog
        {
            Title = isThermal ? "Cashier Shift Reconciliation (X-Reading)" : "Session Collection Summary",
            Content = new ScrollViewer
            {
                MaxHeight = 460,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = body,
            },
            PrimaryButtonText = canThermalPrint ? "Print X-Reading Slip" : "Copy Summary",
            SecondaryButtonText = "Reset Session",
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close,
            RequestedTheme = ActualTheme,
            XamlRoot = XamlRoot,
        };

        var result = await ShowDialogSafelyAsync(dialog);
        if (result == ContentDialogResult.Primary)
        {
            if (canThermalPrint)
            {
                var printRes = _directPrintService.PrintRawTextSlip("Cashier Shift X-Reading", xText);
                ShowPosFeedback(printRes.Message, printRes.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
            }
            else
            {
                var dp = new DataPackage();
                dp.SetText(xText);
                Clipboard.SetContent(dp);
                ShowPosFeedback("Copied collection summary to clipboard.", InfoBarSeverity.Informational);
            }
        }
        else if (result == ContentDialogResult.Secondary)
        {
            if (await ActionModalHelper.ConfirmAsync(
                XamlRoot,
                "Reset Session Totals?",
                "Reset local session collection counters and receipt totals to ₱0.00? Server payment records are unaffected.",
                "Reset Session",
                consequenceNote: "Copy or print your summary first if you need a reconciliation copy.",
                isDanger: true))
            {
                _shiftService.ResetShift();
                ShowPosFeedback("Session collection counters reset.", InfoBarSeverity.Informational);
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
            RefreshShiftStrip();
            return;
        }

        if (isSoftRefresh)
        {
            SearchProgressBar.Visibility = Visibility.Visible;
            FinanceListView.Opacity = 0.62;
        }
        else
        {
            LoadingSkeleton.Visibility = Visibility.Visible;
            FinanceListView.Visibility = Visibility.Collapsed;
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
        LoadingSkeleton.Visibility = Visibility.Collapsed;
        FinanceListView.Visibility = Visibility.Visible;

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
                var cleanName = CashierWorkflowHelper.CleanStudentDisplayName(req.StudentName);
                var row = BuildRow(cleanName, req.StudentId, req.Subtitle, req.AmountFormatted, FormatStatus(req.Status), isWarning: true, query: query);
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
                var cleanName = CashierWorkflowHelper.CleanStudentDisplayName(pay.StudentName);
                var row = BuildRow(cleanName, pay.StudentId, pay.Subtitle, pay.AmountFormatted, pay.Status, isWarning: false, query: query);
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
        var cleanName = CashierWorkflowHelper.CleanStudentDisplayName(req.StudentName);
        DetailAvatar.DisplayName = cleanName;
        DetailTitleText.Text = cleanName;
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
        var cleanName = CashierWorkflowHelper.CleanStudentDisplayName(pay.StudentName);
        DetailAvatar.DisplayName = cleanName;
        DetailTitleText.Text = cleanName;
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
        ReprintLedgerReceiptButton.Visibility = (_deskSettings.Mode == CashierWorkflowMode.ThermalPos || _directPrintService.HasDefaultReceiptPrinter)
            ? Visibility.Visible
            : Visibility.Collapsed;
        FinanceSplitView.IsPaneOpen = true;
    }

    private async void ViewLedgerPdfReceiptButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedPayment is null)
        {
            return;
        }

        await OpenOfficialReceiptPdfAsync(BuildReceiptPayloadFromLedgerPayment(_selectedPayment));
    }

    private async void ReprintLedgerReceiptButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedPayment is null)
        {
            return;
        }

        var receipt = BuildReceiptPayloadFromLedgerPayment(_selectedPayment) with
        {
            Remarks = $"REPRINT · {_selectedPayment.Description}",
        };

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
                RequestedTheme = ActualTheme,
                XamlRoot = XamlRoot,
            };
            await ShowDialogSafelyAsync(dlg);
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
        await RefreshCurrentViewAsync();
    }

    private async Task RefreshCurrentViewAsync()
    {
        if (_activeMode == "pos")
        {
            await LoadPosStudentsAsync(PosStudentSearchBox.Text.Trim(), autoSelectFirst: false);
            if (_selectedPosStudent is not null)
            {
                await LoadSelectedStudentCashierContextAsync(_selectedPosStudent);
                await LoadSelectedStudentHistoryAsync(_selectedPosStudent);
            }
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
