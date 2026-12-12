using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Documents;
using KoAkademyDesktop.Services.Hardware;
using KoAkademyDesktop.Services.Notifications;
using KoAkademyDesktop.Services.Theming;
using KoAkademyDesktop.Views.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace KoAkademyDesktop.Views.Students;

public sealed partial class StudentDocumentsHubPage : Page
{
    private readonly StudentManagementService _studentService;
    private readonly DesktopDocumentService _documentService;
    private readonly AppFeedbackService _feedback;

    private StudentOptionsDto? _options;
    private StudentDocumentsHubDto? _hub;
    private readonly HashSet<string> _selectedStudentIds = new(StringComparer.OrdinalIgnoreCase);

    private string _complianceScope = "all";
    private int _page = 1;
    private bool _isSplitMode;
    private string? _activeSplitStudentId;
    private string? _activeSplitSlotKey;
    private bool _suppressFilterEvents;
    private bool _isLoading;
    private HubQuery? _displayedQuery;
    private bool _isSendingReminder;
    private const string LegacyReminderWarning = "Document status may be incomplete because the server does not support the current Hub. Reminders are unavailable from this view.";

    private sealed record HubQuery(string? Search, string Compliance, string? MissingDoc, string? StudentType, string? CourseId, int Page);

    private HubQuery ReadHubQuery() => new(
        string.IsNullOrWhiteSpace(SearchBox.Text) ? null : SearchBox.Text.Trim(),
        _complianceScope,
        (MissingDocFilterCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(),
        (CategoryFilterCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(),
        (ProgramFilterCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(),
        _page);

    private static readonly string[] AllowedDocExtensions = [".pdf", ".jpg", ".jpeg", ".png", ".webp"];
    private Border? _activeStageDropBorder;

    public StudentDocumentsHubPage()
    {
        InitializeComponent();
        _studentService = App.Services.GetRequiredService<StudentManagementService>();
        _documentService = App.Services.GetRequiredService<DesktopDocumentService>();
        _feedback = App.Services.GetRequiredService<AppFeedbackService>();
        ModeSplitButton.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

        PreviewKeyDown += StudentDocumentsHubPage_PreviewKeyDown;
        ActualThemeChanged += (_, _) =>
        {
            if (_hub is not null) RenderHub(_hub);
        };
    }

    private async void AccelRefresh_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        await LoadHubAsync();
    }

    private async void StudentDocumentsHubPage_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (KeyboardTriageHelper.ShouldIgnoreTriageKey(XamlRoot))
        {
            return;
        }

        // `/` focuses search box in both modes
        if (e.Key == (VirtualKey)191)
        {
            SearchBox.Focus(FocusState.Programmatic);
            e.Handled = true;
            return;
        }

        if (!_isSplitMode || _hub is null || _hub.Students.Count == 0)
        {
            return;
        }

        var altDown = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        if (altDown && (e.Key == VirtualKey.Left || e.Key == VirtualKey.Up))
        {
            SplitPrev_Click(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }
        if (altDown && (e.Key == VirtualKey.Right || e.Key == VirtualKey.Down))
        {
            SplitNext_Click(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }

        switch (e.Key)
        {
            case VirtualKey.V:
                e.Handled = true;
                await ExecuteActiveSplitDecisionAsync("verify");
                break;
            case VirtualKey.R:
                e.Handled = true;
                await OpenActiveSplitRejectOrWaiveAsync(isReject: true);
                break;
            case VirtualKey.P:
                e.Handled = true;
                await ExecuteActiveSplitDecisionAsync("physical");
                break;
            case VirtualKey.W:
                e.Handled = true;
                await OpenActiveSplitRejectOrWaiveAsync(isReject: false);
                break;
            case VirtualKey.Space:
            case VirtualKey.Enter:
                e.Handled = true;
                SplitOpenLightbox_Click(this, new RoutedEventArgs());
                break;
            case VirtualKey.J:
            case VirtualKey.Down:
                StepSplitSlot(+1);
                e.Handled = true;
                break;
            case VirtualKey.K:
            case VirtualKey.Up:
                StepSplitSlot(-1);
                e.Handled = true;
                break;
        }
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await EnsureOptionsAsync();
        await LoadHubAsync();
    }

    private async Task EnsureOptionsAsync()
    {
        if (_options is not null) return;
        var res = await _studentService.GetOptionsAsync();
        if (!res.IsSuccess || res.Data is null) return;

        _options = res.Data;
        _suppressFilterEvents = true;

        ProgramFilterCombo.Items.Clear();
        ProgramFilterCombo.Items.Add(new ComboBoxItem { Content = "All Programs", Tag = "all" });
        foreach (var c in _options.Courses ?? [])
        {
            ProgramFilterCombo.Items.Add(new ComboBoxItem { Content = c.DisplayLabel, Tag = c.Id });
        }
        ProgramFilterCombo.SelectedIndex = 0;

        CategoryFilterCombo.Items.Clear();
        CategoryFilterCombo.Items.Add(new ComboBoxItem { Content = "All Categories", Tag = "all" });
        foreach (var t in _options.StudentTypes ?? [])
        {
            CategoryFilterCombo.Items.Add(new ComboBoxItem { Content = t.Label, Tag = t.Value });
        }
        CategoryFilterCombo.SelectedIndex = 0;

        MissingDocFilterCombo.Items.Clear();
        MissingDocFilterCombo.Items.Add(new ComboBoxItem { Content = "Any Document", Tag = "all" });
        MissingDocFilterCombo.SelectedIndex = 0;

        _suppressFilterEvents = false;
    }

    private async Task LoadHubAsync()
    {
        if (_isLoading) return;
        _isLoading = true;
        LoadingRing.IsActive = true;
        LoadingRing.Visibility = Visibility.Visible;

        try
        {
            var query = ReadHubQuery();
            var res = await _studentService.GetDocumentsHubAsync(
                search: query.Search,
                compliance: query.Compliance,
                missingDoc: query.MissingDoc,
                studentType: query.StudentType,
                courseId: query.CourseId,
                page: query.Page,
                perPage: 25);

            if (res.IsSuccess && res.Data is not null)
            {
                _hub = res.Data;
                _displayedQuery = query;
                if (_hub.UsesLegacyFallback)
                {
                    _selectedStudentIds.Clear();
                    SetLocalBanner(InfoBarSeverity.Warning, LegacyReminderWarning);
                }
                else if (PageInfoBar.Message == LegacyReminderWarning)
                {
                    PageInfoBar.IsOpen = false;
                }
                SyncMissingDocOptions(_hub.MatrixColumns);
                RenderHub(_hub);
            }
            else
            {
                ShowBanner(InfoBarSeverity.Error, res.ErrorMessage ?? "Could not load Documents Compliance Hub.");
            }
        }
        finally
        {
            _isLoading = false;
            LoadingRing.IsActive = false;
            LoadingRing.Visibility = Visibility.Collapsed;
        }
    }

    private void SyncMissingDocOptions(List<StudentMatrixColumnDto> cols)
    {
        if (MissingDocFilterCombo.Items.Count > 1 || cols.Count == 0) return;
        _suppressFilterEvents = true;
        foreach (var col in cols)
        {
            MissingDocFilterCombo.Items.Add(new ComboBoxItem { Content = $"Missing: {col.ShortLabel}", Tag = col.Key });
        }
        _suppressFilterEvents = false;
    }

    private void RenderHub(StudentDocumentsHubDto hub)
    {
        KpiTotalText.Text = hub.Kpis.TotalStudents.ToString();
        KpiCompliantText.Text = hub.Kpis.FullyCompliant.ToString();
        KpiPendingText.Text = hub.Kpis.PendingReview.ToString();
        KpiMissingText.Text = (hub.Kpis.MissingRequired + hub.Kpis.RejectedCount).ToString();

        HeaderPendingChip.Visibility = hub.Kpis.PendingReview > 0 ? Visibility.Visible : Visibility.Collapsed;
        HeaderPendingChipText.Text = hub.Kpis.PendingReview.ToString();

        HighlightKpiCard(KpiAllBtn, _complianceScope == "all", "KoBrandAccentBrush", "KoBrandAccentSoftBrush");
        HighlightKpiCard(KpiCompliantBtn, _complianceScope == "complete", "KoSuccessBrush", "KoSuccessSoftBrush");
        HighlightKpiCard(KpiPendingBtn, _complianceScope == "pending_review", "KoWarningBrush", "KoWarningSoftBrush");
        HighlightKpiCard(KpiMissingBtn, _complianceScope == "missing", "KoDangerBrush", "KoDangerSoftBrush");

        UpdateSelectionBar();
        RenderColumnStats(hub);
        RenderMatrixRows(hub.Students, hub.MatrixColumns);
        RenderSplitReviewer(hub.Students);

        PaginationInfoText.Text = $"Showing {hub.Students.Count} of {hub.Meta.Total} student(s) · Page {hub.Meta.CurrentPage} of {Math.Max(1, hub.Meta.LastPage)}";
        PrevPageBtn.IsEnabled = hub.Meta.CurrentPage > 1;
        NextPageBtn.IsEnabled = hub.Meta.CurrentPage < hub.Meta.LastPage;
    }

    private void RenderColumnStats(StudentDocumentsHubDto hub)
    {
        ColumnStatsPanel.Children.Clear();
        foreach (var st in hub.ColumnStats)
        {
            var card = new Border
            {
                Width = 176,
                Padding = new Thickness(12, 8, 12, 8),
                Style = (Style)Application.Current.Resources["KoCardBorderStyle"],
            };
            var sp = new StackPanel { Spacing = 4 };
            var head = new Grid();
            head.Children.Add(new TextBlock { Text = st.ShortLabel, FontSize = 12, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            head.Children.Add(new TextBlock { Text = $"{st.CompliancePercent}%", FontSize = 11.5, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Right, Foreground = BrushOf(st.CompliancePercent >= 80 ? "KoSuccessBrush" : "KoWarningBrush") });
            sp.Children.Add(head);

            sp.Children.Add(new ProgressBar { Height = 5, CornerRadius = new CornerRadius(3), Maximum = 100, Value = st.CompliancePercent });

            var sub = new Grid();
            sub.Children.Add(new TextBlock { Text = $"{st.Missing} miss · {st.PendingReview} pend", FontSize = 10.5, VerticalAlignment = VerticalAlignment.Center, Foreground = BrushOf("TextFillColorSecondaryBrush") });
            var recipients = DocumentReminderRecipients.ForVisibleRows(hub, st.Key);
            if (recipients.Count > 0)
            {
                var remBtn = new Button
                {
                    Height = 22,
                    Padding = new Thickness(6, 0, 6, 0),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Content = SemanticIconHelper.CreateActionContent("Remind", "\uEA8F", SemanticIconTone.Amber, 10, 10.5, spacing: 4),
                };
                ToolTipService.SetToolTip(remBtn, $"Remind {recipients.Count} eligible student(s) on this page only");
                remBtn.Click += async (_, _) => await RemindVisibleColumnAsync(hub, st, recipients, remBtn);
                sub.Children.Add(remBtn);
            }
            sp.Children.Add(sub);
            card.Child = sp;
            ColumnStatsPanel.Children.Add(card);
        }
    }

    private async Task RemindVisibleColumnAsync(
        StudentDocumentsHubDto renderedHub,
        StudentMatrixColumnStatDto column,
        List<int> recipients,
        Button button)
    {
        if (_isSendingReminder) return;

        bool IsCurrentPage() => DocumentReminderRecipients.SupportsReminders(_hub)
            && !_isLoading && ReferenceEquals(_hub, renderedHub) && _displayedQuery == ReadHubQuery();
        if (!IsCurrentPage())
        {
            ShowBanner(InfoBarSeverity.Warning, "Refresh the current results before sending reminders.");
            return;
        }

        _isSendingReminder = true;
        try
        {
            if (!await ActionModalHelper.ConfirmAsync(
                XamlRoot,
                $"Send {column.ShortLabel} reminders?",
                $"Send reminders to up to {recipients.Count} student(s) on this page with this required document missing or rejected? No other pages or documents are included.",
                "Send Reminders"))
            {
                return;
            }

            if (!IsCurrentPage())
            {
                ShowBanner(InfoBarSeverity.Warning, "The displayed results changed. Review this page again before sending reminders.");
                return;
            }

            await ActionModalHelper.RunButtonBusyAsync(button, "Sending...", async () =>
            {
                var result = await _studentService.SendBulkDocumentRemindersAsync(recipients, column.Key);
                ShowBanner(
                    result.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error,
                    result.IsSuccess ? result.Data ?? "Reminder request completed." : result.ErrorMessage ?? "Could not send reminders.");
            });
        }
        finally
        {
            _isSendingReminder = false;
        }
    }

    private void RenderMatrixRows(List<StudentDocumentMatrixRowDto> students, List<StudentMatrixColumnDto> columns)
    {
        MatrixRowsPanel.Children.Clear();
        if (students.Count == 0)
        {
            MatrixRowsPanel.Children.Add(new TextBlock { Text = "No students match the current document compliance filters.", FontSize = 13, Foreground = BrushOf("TextFillColorSecondaryBrush"), Margin = new Thickness(4, 16, 4, 16) });
            return;
        }

        foreach (var row in students)
        {
            var card = new Border
            {
                Padding = new Thickness(12, 10, 12, 10),
                Style = (Style)Application.Current.Resources["KoCardBorderStyle"],
                ContextFlyout = BuildStudentHubContextMenu(row),
            };

            var g = new Grid { ColumnSpacing = 12 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(240) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(116) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var chk = new CheckBox
            {
                MinWidth = 28,
                IsChecked = _selectedStudentIds.Contains(row.Id),
                IsEnabled = DocumentReminderRecipients.SupportsReminders(_hub),
                VerticalAlignment = VerticalAlignment.Center,
            };
            chk.Checked += (_, _) => { _selectedStudentIds.Add(row.Id); UpdateSelectionBar(); };
            chk.Unchecked += (_, _) => { _selectedStudentIds.Remove(row.Id); UpdateSelectionBar(); };
            Grid.SetColumn(chk, 0);
            g.Children.Add(chk);

            // Student Identity
            var ident = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            var nameLink = new HyperlinkButton { Padding = new Thickness(0), Content = new TextBlock { Text = row.FullName, FontSize = 13, FontWeight = FontWeights.SemiBold } };
            nameLink.Click += (_, _) => Frame.Navigate(typeof(StudentDocumentsPage), new StudentDocumentsNavArgs(row.Id));
            ident.Children.Add(nameLink);
            ident.Children.Add(new TextBlock { Text = $"{row.StudentId} · {row.CourseCode} · {row.AcademicYear}", FontSize = 11, Foreground = BrushOf("TextFillColorSecondaryBrush"), TextTrimming = TextTrimming.CharacterEllipsis });
            Grid.SetColumn(ident, 1);
            g.Children.Add(ident);

            // Compliance Progress
            var prog = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            prog.Children.Add(new TextBlock
            {
                Text = $"{row.Summary.CompliantCount}/{row.Summary.RequiredTotal} ({row.Summary.CompliancePercent}%)",
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = BrushOf(row.Summary.IsComplete ? "KoSuccessBrush" : "TextFillColorPrimaryBrush"),
            });
            prog.Children.Add(new ProgressBar { Height = 5, CornerRadius = new CornerRadius(3), Maximum = 100, Value = row.Summary.CompliancePercent });
            Grid.SetColumn(prog, 2);
            g.Children.Add(prog);

            // Interactive Document Slot Chips
            var slotPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            foreach (var col in columns)
            {
                var slot = row.Slots.FirstOrDefault(s => string.Equals(s.Key, col.Key, StringComparison.OrdinalIgnoreCase));
                if (slot is null) continue;
                slotPanel.Children.Add(BuildSlotChip(row, slot));
            }
            var chipScroller = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = slotPanel,
            };
            Grid.SetColumn(chipScroller, 3);
            g.Children.Add(chipScroller);

            // Open Studio Button
            var studioBtn = new Button
            {
                Height = 28,
                Padding = new Thickness(10, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Content = SemanticIconHelper.CreateActionContent("Studio", "\uE8A5", SemanticIconTone.Purple, 11, 11.5, spacing: 5),
            };
            studioBtn.Click += (_, _) => Frame.Navigate(typeof(StudentDocumentsPage), new StudentDocumentsNavArgs(row.Id));
            Grid.SetColumn(studioBtn, 4);
            g.Children.Add(studioBtn);

            card.Child = g;
            MatrixRowsPanel.Children.Add(card);
        }
    }

    private Button BuildSlotChip(StudentDocumentMatrixRowDto student, StudentDocumentSlotDto slot)
    {
        var (symbol, bg, fg) = slot.Status switch
        {
            "verified" => ("✓", BrushOf("KoSuccessSoftBrush"), BrushOf("KoSuccessBrush")),
            "physical_on_file" => ("▣", BrushOf("KoSuccessSoftBrush"), BrushOf("KoSuccessBrush")),
            "waived" => ("W", BrushOf("KoInfoSoftBrush"), BrushOf("KoInfoBrush")),
            "pending_review" => ("●", BrushOf("KoWarningSoftBrush"), BrushOf("KoWarningBrush")),
            "rejected" => ("✕", BrushOf("KoDangerSoftBrush"), BrushOf("KoDangerBrush")),
            _ => ("—", BrushOf("KoSurfaceSubtleBrush"), BrushOf("TextFillColorTertiaryBrush")),
        };

        var btn = new Button
        {
            Height = 28,
            Padding = new Thickness(8, 0, 8, 0),
            Background = bg,
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            AllowDrop = true,
            Content = new TextBlock { Text = $"{symbol} {slot.ShortLabel}", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = fg },
        };
        ToolTipService.SetToolTip(btn, $"{slot.Label}: {StudentManagementService.FormatDocStatus(slot.Status)} — Click to review, or drop a file from Explorer to upload");
        btn.Click += async (_, _) => await OpenQuickSlotReviewDialogAsync(student, slot);
        btn.DragOver += (_, args) =>
        {
            if (args.DataView.Contains(StandardDataFormats.StorageItems))
            {
                args.AcceptedOperation = DataPackageOperation.Copy;
                args.DragUIOverride.Caption = $"Upload to {slot.ShortLabel} ({student.FullName})";
                args.DragUIOverride.IsCaptionVisible = true;
                btn.BorderBrush = BrushOf("KoBrandAccentBrush");
                btn.BorderThickness = new Thickness(1.5);
            }
        };
        btn.DragLeave += (_, _) =>
        {
            btn.BorderBrush = BrushOf("KoHairlineBorderBrush");
            btn.BorderThickness = new Thickness(1);
        };
        btn.Drop += async (_, args) =>
        {
            btn.BorderBrush = BrushOf("KoHairlineBorderBrush");
            btn.BorderThickness = new Thickness(1);
            await HandleStorageDropForSlotAsync(args, student.Id, slot.Key, slot.Label);
        };
        return btn;
    }

    private MenuFlyout BuildStudentHubContextMenu(StudentDocumentMatrixRowDto student)
    {
        var flyout = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };

        var studioItem = SemanticIconHelper.CreateMenuItem("Open Full Document Studio", "\uE8A5", SemanticIconTone.Purple);
        studioItem.Click += (_, _) => Frame.Navigate(typeof(StudentDocumentsPage), new StudentDocumentsNavArgs(student.Id));

        var profileItem = SemanticIconHelper.CreateMenuItem("Open Full Student Profile", "\uE77B", SemanticIconTone.Teal);
        profileItem.Click += (_, _) => Frame.Navigate(typeof(StudentDetailPage), new StudentDetailNavArgs(student.Id));

        var newTabItem = SemanticIconHelper.CreateMenuItem("Open Student in New Tab", "\uE8A7", SemanticIconTone.Orange);
        newTabItem.Click += (_, _) => OpenStudentInNewTab(student.Id, student.FullName);

        var remindItem = SemanticIconHelper.CreateMenuItem("Send Missing-Doc Reminder", "\uE715", SemanticIconTone.Amber);
        remindItem.IsEnabled = DocumentReminderRecipients.SupportsReminders(_hub);
        remindItem.Click += async (_, _) =>
        {
            if (!DocumentReminderRecipients.SupportsReminders(_hub)) return;
            if (!int.TryParse(student.Id, out var numId) || numId <= 0)
            {
                ShowBanner(InfoBarSeverity.Error, $"Cannot send reminder for {student.FullName}: invalid student ID.");
                return;
            }
            using var progress = _feedback.BeginProgress("Sending Reminder", $"Sending missing-document reminder to {student.FullName}...");
            var res = await _studentService.SendBulkDocumentRemindersAsync([numId]);
            if (res.IsSuccess)
            {
                var ok = res.Data ?? $"Reminder sent to {student.FullName}.";
                progress.CompleteSuccess("Reminder Sent", ok);
                SetLocalBanner(InfoBarSeverity.Success, ok);
            }
            else
            {
                var err = res.ErrorMessage ?? "Could not send reminder.";
                progress.CompleteError("Reminder Failed", err);
                SetLocalBanner(InfoBarSeverity.Error, err);
            }
        };

        flyout.Items.Add(studioItem);
        flyout.Items.Add(profileItem);
        flyout.Items.Add(newTabItem);
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(remindItem);
        return flyout;
    }

    private void OpenStudentInNewTab(string studentId, string fullName)
    {
        if (App.MainWindowInstance is not null)
        {
            App.MainWindowInstance.OpenPageInTab("students", typeof(StudentDetailPage), new StudentDetailNavArgs(studentId), fullName, "\uE77B");
        }
        else
        {
            Frame.Navigate(typeof(StudentDetailPage), new StudentDetailNavArgs(studentId));
        }
    }

    // =========================================================================
    // 3-PANE SPLIT REVIEWER WORKBENCH (Exact parity with web documents/list.tsx)
    // =========================================================================

    private void RenderSplitReviewer(List<StudentDocumentMatrixRowDto> students)
    {
        SplitQueueListPanel.Children.Clear();
        SplitDetailPanel.Children.Clear();
        SplitPreviewStagePanel.Children.Clear();

        if (students.Count == 0)
        {
            SplitQueueHeaderText.Text = "Queue (0)";
            SplitStudentNameText.Text = "—";
            SplitStudentProgressText.Text = "0/0 Ready";
            SplitStudentProgressBar.Value = 0;
            SplitPreviewTitleText.Text = "No students in current filter queue";
            SplitPreviewMetaText.Text = "Adjust search or compliance filters to review documents.";
            SplitOpenLightboxBtn.IsEnabled = false;
            return;
        }

        var activeIdx = students.FindIndex(s => s.Id == _activeSplitStudentId);
        if (activeIdx < 0)
        {
            activeIdx = 0;
            _activeSplitStudentId = students[0].Id;
            _activeSplitSlotKey = null;
        }

        SplitQueueHeaderText.Text = $"Queue ({activeIdx + 1} / {students.Count})";
        SplitPrevBtn.IsEnabled = activeIdx > 0;
        SplitNextBtn.IsEnabled = activeIdx < students.Count - 1;

        foreach (var s in students)
        {
            var isSelected = s.Id == _activeSplitStudentId;
            var itemBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(9, 7, 9, 7),
                Background = isSelected ? BrushOf("KoBrandAccentSoftBrush") : BrushOf("KoSurfaceCardBrush"),
                BorderBrush = isSelected ? BrushOf("KoBrandAccentBrush") : BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(isSelected ? 1.5 : 1),
                ContextFlyout = BuildStudentHubContextMenu(s),
            };
            var sp = new StackPanel { Spacing = 2 };
            var top = new Grid();
            top.Children.Add(new TextBlock { Text = s.FullName, FontSize = 12, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            top.Children.Add(new TextBlock
            {
                Text = $"{s.Summary.CompliantCount}/{s.Summary.RequiredTotal}",
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Right,
                Foreground = BrushOf(s.Summary.IsComplete ? "KoSuccessBrush" : "KoWarningBrush"),
            });
            sp.Children.Add(top);
            sp.Children.Add(new TextBlock { Text = $"{s.StudentId} · {s.CourseCode}", FontSize = 10.5, Foreground = BrushOf("TextFillColorSecondaryBrush"), TextTrimming = TextTrimming.CharacterEllipsis });
            itemBtn.Content = sp;
            itemBtn.Click += (_, _) =>
            {
                _activeSplitStudentId = s.Id;
                _activeSplitSlotKey = null;
                RenderSplitReviewer(students);
            };
            SplitQueueListPanel.Children.Add(itemBtn);
        }

        var active = students[activeIdx];
        SplitStudentNameText.Text = active.FullName;
        SplitStudentProgressText.Text = $"{active.Summary.CompliantCount}/{active.Summary.RequiredTotal} Ready ({active.Summary.CompliancePercent}%) · {active.StudentId}";
        SplitStudentProgressBar.Value = active.Summary.CompliancePercent;

        // Auto-select first pending_review slot, else first slot with file, else slot 0 (matching web documents/list.tsx!)
        var selectedSlot = active.Slots.FirstOrDefault(sl => string.Equals(sl.Key, _activeSplitSlotKey, StringComparison.OrdinalIgnoreCase))
            ?? active.Slots.FirstOrDefault(sl => string.Equals(sl.Status, "pending_review", StringComparison.OrdinalIgnoreCase))
            ?? active.Slots.FirstOrDefault(sl => sl.HasFile)
            ?? active.Slots.FirstOrDefault();
        _activeSplitSlotKey = selectedSlot?.Key;

        // Render Center Live Preview Stage
        RenderSplitPreviewStage(active, selectedSlot);

        // Update Sticky Keyboard Triage Bar enabled states
        var hasSlot = selectedSlot is not null;
        TriageVerifyBtn.IsEnabled = hasSlot && selectedSlot!.Status != "verified";
        TriageRejectBtn.IsEnabled = hasSlot;
        TriagePhysicalBtn.IsEnabled = hasSlot && selectedSlot!.Status != "physical_on_file";
        TriageWaiveBtn.IsEnabled = hasSlot && selectedSlot!.Status != "waived";
        SplitUploadBtn.IsEnabled = hasSlot;

        // Render Right Rapid Decision Checklist Rail (each card supports Explorer Drag-and-Drop)
        foreach (var slot in active.Slots)
        {
            var capturedSlot = slot;
            var isSlotSelected = selectedSlot is not null && string.Equals(slot.Key, selectedSlot.Key, StringComparison.OrdinalIgnoreCase);
            var card = new Border
            {
                Padding = new Thickness(10, 8, 10, 8),
                CornerRadius = new CornerRadius(6),
                Background = isSlotSelected ? BrushOf("KoSurfaceCardBrush") : BrushOf("KoWorkspaceSurfaceBrush"),
                BorderBrush = isSlotSelected ? BrushOf("KoBrandAccentBrush") : BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(isSlotSelected ? 1.5 : 1),
                AllowDrop = true,
            };
            card.DragOver += (_, args) =>
            {
                if (args.DataView.Contains(StandardDataFormats.StorageItems))
                {
                    args.AcceptedOperation = DataPackageOperation.Copy;
                    args.DragUIOverride.Caption = $"Drop to upload {capturedSlot.Label}";
                    args.DragUIOverride.IsCaptionVisible = true;
                    card.BorderBrush = BrushOf("KoBrandAccentBrush");
                    card.BorderThickness = new Thickness(2);
                }
            };
            card.DragLeave += (_, _) =>
            {
                card.BorderBrush = isSlotSelected ? BrushOf("KoBrandAccentBrush") : BrushOf("KoHairlineBorderBrush");
                card.BorderThickness = new Thickness(isSlotSelected ? 1.5 : 1);
            };
            card.Drop += async (_, args) =>
            {
                card.BorderBrush = isSlotSelected ? BrushOf("KoBrandAccentBrush") : BrushOf("KoHairlineBorderBrush");
                card.BorderThickness = new Thickness(isSlotSelected ? 1.5 : 1);
                await HandleStorageDropForSlotAsync(args, active.Id, capturedSlot.Key, capturedSlot.Label);
            };

            var sp = new StackPanel { Spacing = 5 };
            var head = new Grid { ColumnSpacing = 6 };
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var selectBtn = new HyperlinkButton
            {
                Padding = new Thickness(0),
                Content = new TextBlock { Text = slot.Label, FontSize = 12, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
            };
            selectBtn.Click += (_, _) =>
            {
                _activeSplitSlotKey = slot.Key;
                RenderSplitReviewer(students);
            };
            head.Children.Add(selectBtn);

            var (bg, fg) = GetDocStatusBrushes(slot.Status);
            var pill = new Border
            {
                Background = bg,
                Style = (Style)Application.Current.Resources["KoPillBadgeStyle"],
                Child = new TextBlock { Text = StudentManagementService.FormatDocStatus(slot.Status), FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = fg },
            };
            Grid.SetColumn(pill, 1);
            head.Children.Add(pill);
            sp.Children.Add(head);

            sp.Children.Add(new TextBlock
            {
                Text = slot.HasFile ? (slot.FileName ?? "Uploaded file") : "No digital file attached",
                FontSize = 11,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            if (isSlotSelected)
            {
                var acts = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Margin = new Thickness(0, 2, 0, 0) };
                if (slot.Status != "verified")
                {
                    var verifyBtn = new Button { Height = 26, Padding = new Thickness(8, 0, 8, 0), Style = (Style)Application.Current.Resources["KoPrimaryButtonStyle"], Content = new TextBlock { Text = "Verify", FontSize = 11 } };
                    verifyBtn.Click += async (_, _) => await PerformSlotActionAsync(active.Id, slot, "verify", null, true);
                    acts.Children.Add(verifyBtn);
                }
                if (!slot.HasFile && slot.Status != "physical_on_file")
                {
                    var physBtn = new Button { Height = 26, Padding = new Thickness(8, 0, 8, 0), Content = new TextBlock { Text = "Physical", FontSize = 11 } };
                    physBtn.Click += async (_, _) => await PerformSlotActionAsync(active.Id, slot, "physical", null, false);
                    acts.Children.Add(physBtn);
                }
                var revBtn = new Button { Height = 26, Padding = new Thickness(8, 0, 8, 0), Content = new TextBlock { Text = "Reject / More", FontSize = 11 } };
                revBtn.Click += async (_, _) => await OpenQuickSlotReviewDialogAsync(active, slot);
                acts.Children.Add(revBtn);
                sp.Children.Add(acts);
            }

            card.Child = sp;
            SplitDetailPanel.Children.Add(card);
        }
    }

    private void RenderSplitPreviewStage(StudentDocumentMatrixRowDto student, StudentDocumentSlotDto? slot)
    {
        SplitPreviewStagePanel.Children.Clear();
        if (slot is null)
        {
            SplitPreviewTitleText.Text = "No document slot selected";
            SplitPreviewMetaText.Text = "—";
            SplitOpenLightboxBtn.IsEnabled = false;
            return;
        }

        SplitPreviewTitleText.Text = $"{slot.Label} — {student.FullName}";
        SplitPreviewMetaText.Text = slot.HasFile
            ? $"{slot.FileName} · {StudentManagementService.FormatDocStatus(slot.Status)} · Uploaded {slot.UploadedAtLabel ?? "—"}"
            : $"{StudentManagementService.FormatDocStatus(slot.Status)} · {slot.Description}";
        SplitOpenLightboxBtn.IsEnabled = slot.HasFile;

        var docSheet = new Border
        {
            Padding = new Thickness(22),
            Style = (Style)Application.Current.Resources["KoCardBorderStyle"],
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Top,
        };
        _activeStageDropBorder = docSheet;

        var sp = new StackPanel { Spacing = 14 };
        var top = new Grid();
        var (bg, fg) = GetDocStatusBrushes(slot.Status);
        top.Children.Add(new StackPanel
        {
            Spacing = 2,
            Children =
            {
                new TextBlock { Text = slot.Label, FontSize = 16, FontWeight = FontWeights.SemiBold },
                new TextBlock { Text = $"{student.FullName} ({student.StudentId}) · {student.CourseCode} · {student.AcademicYear}", FontSize = 12, Foreground = BrushOf("TextFillColorSecondaryBrush") },
            },
        });
        var badge = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Background = bg,
            Style = (Style)Application.Current.Resources["KoPillBadgeStyle"],
            Child = new TextBlock { Text = StudentManagementService.FormatDocStatus(slot.Status), FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = fg },
        };
        top.Children.Add(badge);
        sp.Children.Add(top);

        if (slot.HasFile)
        {
            var previewBox = new Border
            {
                MinHeight = 210,
                Padding = new Thickness(20),
                CornerRadius = new CornerRadius(8),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1),
            };
            var pvStack = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            pvStack.Children.Add(new FontIcon { Glyph = "\uE8A5", FontSize = 36, Foreground = BrushOf("KoBrandAccentTextBrush") });
            pvStack.Children.Add(new TextBlock { Text = slot.FileName ?? "Attached Document", FontSize = 14, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center });
            pvStack.Children.Add(new TextBlock { Text = $"Uploaded {slot.UploadedAtLabel ?? "—"} · Verifier: {slot.VerifierName ?? "Pending verification"}", FontSize = 12, Foreground = BrushOf("TextFillColorSecondaryBrush"), HorizontalAlignment = HorizontalAlignment.Center });
            var openBtn = new Button { Margin = new Thickness(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Center, Style = (Style)Application.Current.Resources["KoPrimaryButtonStyle"], Content = "Inspect in Lightbox Viewer (Space)" };
            openBtn.Click += async (_, _) => await PreviewSlotAsync(student, slot);
            pvStack.Children.Add(openBtn);
            pvStack.Children.Add(new TextBlock { Text = "Drop a PDF or image from Explorer anywhere here to replace & verify", FontSize = 11, Foreground = BrushOf("TextFillColorTertiaryBrush"), HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap });
            previewBox.Child = pvStack;
            sp.Children.Add(previewBox);
        }
        else
        {
            var emptyBox = new Border
            {
                MinHeight = 200,
                Padding = new Thickness(20),
                CornerRadius = new CornerRadius(8),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1.5),
            };
            var emStack = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            emStack.Children.Add(new FontIcon { Glyph = "\uE898", FontSize = 32, Foreground = BrushOf("KoBrandAccentTextBrush") });
            emStack.Children.Add(new TextBlock { Text = "Drop PDF or image from Explorer here", FontSize = 14, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center });
            emStack.Children.Add(new TextBlock { Text = $"{slot.Description} · Accepted: {slot.Accepted}", FontSize = 12, Foreground = BrushOf("TextFillColorSecondaryBrush"), HorizontalAlignment = HorizontalAlignment.Center, TextWrapping = TextWrapping.Wrap });
            var upBtn = new Button { Margin = new Thickness(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Center, Style = (Style)Application.Current.Resources["KoPrimaryButtonStyle"], Content = "Browse & Auto-Verify File..." };
            upBtn.Click += async (_, _) => await PickAndUploadSlotAsync(student.Id, slot.Key);
            emStack.Children.Add(upBtn);
            emptyBox.Child = emStack;
            sp.Children.Add(emptyBox);
        }

        if (!string.IsNullOrWhiteSpace(slot.RejectionReason))
        {
            sp.Children.Add(new Border
            {
                Padding = new Thickness(12, 8, 12, 8),
                CornerRadius = new CornerRadius(6),
                Background = BrushOf("KoDangerSoftBrush"),
                Child = new TextBlock { Text = $"Previous Rejection: {slot.RejectionReason}", FontSize = 12, Foreground = BrushOf("KoDangerBrush"), TextWrapping = TextWrapping.Wrap },
            });
        }

        docSheet.Child = sp;
        SplitPreviewStagePanel.Children.Add(docSheet);
    }

    private async void SplitOpenLightbox_Click(object sender, RoutedEventArgs e)
    {
        if (_hub is null) return;
        var active = _hub.Students.FirstOrDefault(s => s.Id == _activeSplitStudentId);
        var slot = active?.Slots.FirstOrDefault(sl => string.Equals(sl.Key, _activeSplitSlotKey, StringComparison.OrdinalIgnoreCase));
        if (active is not null && slot is not null && slot.HasFile)
        {
            await PreviewSlotAsync(active, slot);
        }
    }

    private void SplitOpenFullStudio_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_activeSplitStudentId))
        {
            Frame.Navigate(typeof(StudentDocumentsPage), new StudentDocumentsNavArgs(_activeSplitStudentId));
        }
    }

    private void SplitOpenInNewTab_Click(object sender, RoutedEventArgs e)
    {
        if (_hub is null || string.IsNullOrWhiteSpace(_activeSplitStudentId)) return;
        var active = _hub.Students.FirstOrDefault(s => s.Id == _activeSplitStudentId);
        if (active is not null)
        {
            OpenStudentInNewTab(active.Id, active.FullName);
        }
    }

    private async void SplitUpload_Click(object sender, RoutedEventArgs e)
    {
        var (active, slot) = GetActiveSplitPair();
        if (active is not null && slot is not null)
        {
            await PickAndUploadSlotAsync(active.Id, slot.Key);
        }
    }

    private async void TriageVerify_Click(object sender, RoutedEventArgs e) => await ExecuteActiveSplitDecisionAsync("verify");

    private async void TriageReject_Click(object sender, RoutedEventArgs e) => await OpenActiveSplitRejectOrWaiveAsync(isReject: true);

    private async void TriagePhysical_Click(object sender, RoutedEventArgs e) => await ExecuteActiveSplitDecisionAsync("physical");

    private async void TriageWaive_Click(object sender, RoutedEventArgs e) => await OpenActiveSplitRejectOrWaiveAsync(isReject: false);

    private (StudentDocumentMatrixRowDto? Student, StudentDocumentSlotDto? Slot) GetActiveSplitPair()
    {
        if (_hub is null) return (null, null);
        var active = _hub.Students.FirstOrDefault(s => s.Id == _activeSplitStudentId);
        var slot = active?.Slots.FirstOrDefault(sl => string.Equals(sl.Key, _activeSplitSlotKey, StringComparison.OrdinalIgnoreCase));
        return (active, slot);
    }

    private void StepSplitSlot(int delta)
    {
        if (_hub is null) return;
        var active = _hub.Students.FirstOrDefault(s => s.Id == _activeSplitStudentId);
        if (active is null || active.Slots.Count == 0) return;
        var idx = active.Slots.FindIndex(sl => string.Equals(sl.Key, _activeSplitSlotKey, StringComparison.OrdinalIgnoreCase));
        var next = idx < 0 ? 0 : Math.Clamp(idx + delta, 0, active.Slots.Count - 1);
        if (next != idx)
        {
            _activeSplitSlotKey = active.Slots[next].Key;
            RenderSplitReviewer(_hub.Students);
        }
    }

    private async Task ExecuteActiveSplitDecisionAsync(string action)
    {
        var (active, slot) = GetActiveSplitPair();
        if (active is null || slot is null) return;

        var notify = action == "verify";
        await PerformSlotActionAsync(active.Id, slot, action, null, notify, autoAdvance: AutoAdvanceToggle.IsOn);
    }

    private async Task OpenActiveSplitRejectOrWaiveAsync(bool isReject)
    {
        var (active, slot) = GetActiveSplitPair();
        if (active is null || slot is null) return;
        await OpenQuickSlotReviewDialogAsync(active, slot, initialAction: isReject ? "reject" : "waive");
    }

    private void SplitPreviewStage_DragOver(object sender, DragEventArgs e)
    {
        var (_, slot) = GetActiveSplitPair();
        if (slot is not null && e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = $"Upload & verify {slot.Label}";
            e.DragUIOverride.IsCaptionVisible = true;
            if (_activeStageDropBorder is not null)
            {
                _activeStageDropBorder.BorderBrush = BrushOf("KoBrandAccentBrush");
                _activeStageDropBorder.BorderThickness = new Thickness(2);
            }
        }
    }

    private void SplitPreviewStage_DragLeave(object sender, DragEventArgs e)
    {
        if (_activeStageDropBorder is not null)
        {
            _activeStageDropBorder.BorderBrush = BrushOf("KoHairlineBorderBrush");
            _activeStageDropBorder.BorderThickness = new Thickness(1);
        }
    }

    private async void SplitPreviewStage_Drop(object sender, DragEventArgs e)
    {
        SplitPreviewStage_DragLeave(sender, e);
        var (active, slot) = GetActiveSplitPair();
        if (active is not null && slot is not null)
        {
            await HandleStorageDropForSlotAsync(e, active.Id, slot.Key, slot.Label);
        }
    }

    private async Task HandleStorageDropForSlotAsync(DragEventArgs e, string studentId, string slotKey, string slotLabel)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var items = await e.DataView.GetStorageItemsAsync();
        var file = items.OfType<StorageFile>().FirstOrDefault();
        if (file is null) return;

        var ext = Path.GetExtension(file.Name).ToLowerInvariant();
        if (!AllowedDocExtensions.Contains(ext))
        {
            ShowBanner(InfoBarSeverity.Warning, $"Unsupported file \"{file.Name}\". Drop a PDF, JPG, PNG, or WEBP file.");
            return;
        }

        try
        {
            var bytes = await File.ReadAllBytesAsync(file.Path);
            var ct = ext == ".pdf" ? "application/pdf" : (ext == ".png" ? "image/png" : "image/jpeg");
            var res = await _studentService.UploadFixedDocumentAsync(studentId, slotKey, file.Name, bytes, ct);
            ShowBanner(res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error,
                res.IsSuccess ? $"Dropped & verified {file.Name} into {slotLabel}." : (res.ErrorMessage ?? "Upload failed."));
            if (res.IsSuccess) await LoadHubAsync();
        }
        catch (Exception ex)
        {
            ShowBanner(InfoBarSeverity.Error, $"Drop upload failed: {ex.Message}");
        }
    }

    public void SwitchToSplitModeForPreview()
    {
        ModeSplit_Click(this, new RoutedEventArgs());
    }

    // =========================================================================
    // GUIDED QUICK REVIEW DIALOG & ACTIONS (Segmented Pills + Preset Chips)
    // =========================================================================

    private async Task OpenQuickSlotReviewDialogAsync(StudentDocumentMatrixRowDto student, StudentDocumentSlotDto slot, string initialAction = "verify")
    {
        var primaryStyle = (Style)Application.Current.Resources["KoPrimaryButtonStyle"];
        var selectedAction = initialAction;

        var sp = new StackPanel { Spacing = 12, Width = 460 };
        sp.Children.Add(new StackPanel
        {
            Spacing = 2,
            Children =
            {
                new TextBlock { Text = $"{student.FullName} ({student.StudentId})", FontSize = 13.5, FontWeight = FontWeights.SemiBold },
                new TextBlock
                {
                    Text = slot.HasFile
                        ? $"Status: {StudentManagementService.FormatDocStatus(slot.Status)} · File: {slot.FileName} ({slot.UploadedAtLabel ?? "—"})"
                        : $"Status: {StudentManagementService.FormatDocStatus(slot.Status)} · No file uploaded yet.",
                    FontSize = 11.5,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    TextWrapping = TextWrapping.Wrap,
                },
            },
        });

        var quickBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        Button? prevBtn = null;
        if (slot.HasFile)
        {
            prevBtn = new Button { Height = 29, Padding = new Thickness(10, 0, 10, 0), Content = "Preview Document" };
            quickBtns.Children.Add(prevBtn);
        }
        var uploadBtn = new Button { Height = 29, Padding = new Thickness(10, 0, 10, 0), Content = slot.HasFile ? "Replace File..." : "Upload File..." };
        sp.Children.Add(quickBtns);

        // Segmented Action Pills
        var actionBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
        var actionBtns = new List<Button>();
        var presetPanel = new StackPanel { Spacing = 6, Visibility = Visibility.Collapsed };
        var reasonBox = new TextBox
        {
            Header = "Reason / Registrar Note",
            PlaceholderText = "Required when rejecting or waiving",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 72,
            Visibility = Visibility.Collapsed,
        };

        void SyncActionPills()
        {
            foreach (var b in actionBtns)
            {
                var active = string.Equals(b.Tag?.ToString(), selectedAction, StringComparison.OrdinalIgnoreCase);
                if (active)
                {
                    b.ClearValue(Button.BackgroundProperty);
                    b.Style = primaryStyle;
                }
                else
                {
                    b.Style = null;
                    b.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                }
            }
            presetPanel.Visibility = selectedAction == "reject" ? Visibility.Visible : Visibility.Collapsed;
            reasonBox.Visibility = selectedAction is "reject" or "waive" ? Visibility.Visible : Visibility.Collapsed;
        }

        foreach (var (tag, lbl) in new (string, string)[]
        {
            ("verify", "Verify"),
            ("reject", "Reject"),
            ("physical", "Physical"),
            ("waive", "Waive"),
            ("reset", "Reset"),
        })
        {
            var capTag = tag;
            var b = new Button
            {
                Height = 28,
                Padding = new Thickness(10, 0, 10, 0),
                BorderThickness = new Thickness(0),
                Tag = capTag,
                Content = new TextBlock { Text = lbl, FontSize = 11.5 },
            };
            b.Click += (_, _) => { selectedAction = capTag; SyncActionPills(); };
            actionBtns.Add(b);
            actionBar.Children.Add(b);
        }

        sp.Children.Add(new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new TextBlock { Text = "Review Decision", FontSize = 12, FontWeight = FontWeights.SemiBold },
                new Border
                {
                    Padding = new Thickness(3),
                    CornerRadius = new CornerRadius(6),
                    Background = BrushOf("KoSurfaceSubtleBrush"),
                    BorderBrush = BrushOf("KoHairlineBorderBrush"),
                    BorderThickness = new Thickness(1),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Child = actionBar,
                },
            },
        });

        // Quick Rejection Preset Chips
        presetPanel.Children.Add(new TextBlock { Text = "Quick Rejection Reasons", FontSize = 11.5, Foreground = BrushOf("TextFillColorSecondaryBrush") });
        var chipsWrap = new StackPanel { Spacing = 5 };
        foreach (var preset in StudentManagementService.DocumentRejectionPresets)
        {
            var capPreset = preset;
            var chip = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(10, 5, 10, 5),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1),
                Content = new TextBlock { Text = capPreset, FontSize = 11.5, TextWrapping = TextWrapping.Wrap },
            };
            chip.Click += (_, _) => reasonBox.Text = capPreset;
            chipsWrap.Children.Add(chip);
        }
        presetPanel.Children.Add(chipsWrap);

        var notifyToggle = new ToggleSwitch
        {
            IsOn = true,
            MinWidth = 0,
            OnContent = "Notify",
            OffContent = "Silent",
        };
        var notifyRow = new Grid
        {
            Padding = new Thickness(12, 8, 12, 8),
            CornerRadius = new CornerRadius(6),
            Background = BrushOf("KoSurfaceSubtleBrush"),
        };
        notifyRow.Children.Add(new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = "Notify student automatically", FontSize = 12, FontWeight = FontWeights.SemiBold },
                new TextBlock { Text = "Sends an email & portal notification with your decision.", FontSize = 11, Foreground = BrushOf("TextFillColorSecondaryBrush") },
            },
        });
        notifyToggle.HorizontalAlignment = HorizontalAlignment.Right;
        notifyRow.Children.Add(notifyToggle);

        SyncActionPills();

        sp.Children.Add(presetPanel);
        sp.Children.Add(reasonBox);
        sp.Children.Add(notifyRow);

        var dlgErrBar = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false, IsOpen = false };
        sp.Children.Insert(0, dlgErrBar);

        var dlg = new ContentDialog
        {
            Title = $"Review · {slot.Label}",
            Content = new ScrollViewer { Content = sp, MaxHeight = 480, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled },
            PrimaryButtonText = "Apply Decision",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        if (prevBtn is not null)
        {
            prevBtn.Click += async (_, _) =>
            {
                dlg.Hide();
                await PreviewSlotAsync(student, slot);
            };
        }

        uploadBtn.Click += async (_, _) =>
        {
            dlg.Hide();
            await PickAndUploadSlotAsync(student.Id, slot.Key);
        };
        quickBtns.Children.Add(uploadBtn);

        dlg.PrimaryButtonClick += (_, args) =>
        {
            if (selectedAction is "reject" or "waive" && string.IsNullOrWhiteSpace(reasonBox.Text))
            {
                args.Cancel = true;
                dlgErrBar.Message = "Provide a reason when rejecting or waiving a document.";
                dlgErrBar.IsOpen = true;
                reasonBox.Focus(FocusState.Programmatic);
            }
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        await PerformSlotActionAsync(
            student.Id,
            slot,
            selectedAction,
            string.IsNullOrWhiteSpace(reasonBox.Text) ? null : reasonBox.Text.Trim(),
            notifyToggle.IsOn,
            autoAdvance: _isSplitMode && AutoAdvanceToggle.IsOn);
    }

    private async Task PerformSlotActionAsync(string studentId, StudentDocumentSlotDto slot, string action, string? reason, bool notify, bool autoAdvance = false)
    {
        var label = string.IsNullOrWhiteSpace(slot.Label) ? slot.Key.Replace('_', ' ') : slot.Label;
        using var progress = _feedback.BeginProgress("Updating Document", $"Applying '{action}' to {label}...");
        var res = await _studentService.ReviewDocumentSlotAsync(studentId, slot.Key, action, reason, notify, expectedFileRevision: slot.FileRevision);
        if (res.IsSuccess)
        {
            var ok = $"Updated {label} ({action}).";
            progress.CompleteSuccess("Document Updated", ok);
            SetLocalBanner(InfoBarSeverity.Success, ok);
        }
        else
        {
            var err = res.ErrorMessage ?? "Update failed.";
            progress.CompleteError("Document Update Failed", err);
            SetLocalBanner(InfoBarSeverity.Error, err);
        }
        await LoadHubAsync();

        if (res.IsSuccess && autoAdvance && _isSplitMode && _hub is not null && _hub.Students.Count > 0)
        {
            AdvanceToNextPendingSlotOrStudent(studentId, slot.Key);
        }
    }

    private void AdvanceToNextPendingSlotOrStudent(string currentStudentId, string justReviewedSlotKey)
    {
        if (_hub is null || _hub.Students.Count == 0) return;

        var active = _hub.Students.FirstOrDefault(s => s.Id == currentStudentId);
        if (active is not null)
        {
            var nextSlot = active.Slots.FirstOrDefault(sl =>
                !string.Equals(sl.Key, justReviewedSlotKey, StringComparison.OrdinalIgnoreCase)
                && string.Equals(sl.Status, "pending_review", StringComparison.OrdinalIgnoreCase));
            if (nextSlot is not null)
            {
                _activeSplitSlotKey = nextSlot.Key;
                RenderSplitReviewer(_hub.Students);
                return;
            }
        }

        // Otherwise move to the next student in queue who has pending_review docs (or simply the next student)
        var idx = _hub.Students.FindIndex(s => s.Id == currentStudentId);
        if (idx >= 0)
        {
            var nextPendingStudent = _hub.Students.Skip(idx + 1)
                .FirstOrDefault(s => s.Slots.Any(sl => string.Equals(sl.Status, "pending_review", StringComparison.OrdinalIgnoreCase)))
                ?? (idx + 1 < _hub.Students.Count ? _hub.Students[idx + 1] : null);

            if (nextPendingStudent is not null)
            {
                _activeSplitStudentId = nextPendingStudent.Id;
                _activeSplitSlotKey = null;
                RenderSplitReviewer(_hub.Students);
            }
        }
    }

    private async Task PickAndUploadSlotAsync(string studentId, string slotKey)
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".pdf");
        picker.FileTypeFilter.Add(".jpg");
        picker.FileTypeFilter.Add(".jpeg");
        picker.FileTypeFilter.Add(".png");
        if (App.MainWindowInstance is not null)
        {
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.MainWindowInstance));
        }

        try
        {
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            using var progress = _feedback.BeginProgress("Uploading Document", $"Uploading {file.Name}...");
            var bytes = await File.ReadAllBytesAsync(file.Path);
            var res = await _studentService.UploadFixedDocumentAsync(studentId, slotKey, file.Name, bytes, file.ContentType);
            if (res.IsSuccess)
            {
                var ok = $"Uploaded & verified {file.Name}.";
                progress.CompleteSuccess("Document Uploaded", ok);
                SetLocalBanner(InfoBarSeverity.Success, ok);
                await LoadHubAsync();
            }
            else
            {
                var err = res.ErrorMessage ?? "Upload failed.";
                progress.CompleteError("Upload Failed", err);
                SetLocalBanner(InfoBarSeverity.Error, err);
            }
        }
        catch (Exception ex)
        {
            ShowBanner(InfoBarSeverity.Error, $"Could not read file for upload: {ex.Message}");
        }
    }

    private async Task PreviewSlotAsync(StudentDocumentMatrixRowDto student, StudentDocumentSlotDto slot)
    {
        var fetched = await _documentService.FetchDocumentAsync(
            slot.PreviewUrl ?? StudentManagementService.BuildFixedDocumentPreviewUrl(student.Id, slot.Key, preview: true),
            slot.FileName ?? $"{slot.Key}.pdf",
            $"{slot.Label} — {student.FullName}",
            previewLines:
            [
                $"Student: {student.FullName} ({student.StudentId})",
                $"Document: {slot.Label}",
                $"Status: {StudentManagementService.FormatDocStatus(slot.Status)}",
                $"File: {slot.FileName ?? "—"}",
                $"Uploaded: {slot.UploadedAtLabel ?? "—"}",
            ]);
        if (!fetched.IsSuccess)
        {
            ShowBanner(InfoBarSeverity.Error, fetched.ErrorMessage ?? "Could not preview document.");
            return;
        }
        var dlg = new DocumentPreviewDialog(fetched) { XamlRoot = XamlRoot };
        await dlg.ShowAsync();
    }

    // =========================================================================
    // EVENTS
    // =========================================================================

    private void BackToStudents_Click(object sender, RoutedEventArgs e)
    {
        if (Frame.CanGoBack) Frame.GoBack();
        else Frame.Navigate(typeof(StudentsPage));
    }

    private void ModeMatrix_Click(object sender, RoutedEventArgs e)
    {
        _isSplitMode = false;
        MatrixViewContainer.Visibility = Visibility.Visible;
        SplitViewContainer.Visibility = Visibility.Collapsed;
        ModeMatrixButton.ClearValue(Button.BackgroundProperty);
        ModeMatrixButton.Style = (Style)Application.Current.Resources["KoPrimaryButtonStyle"];
        ModeSplitButton.Style = null;
        ModeSplitButton.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        HeaderPendingChip.Background = BrushOf("KoWarningSoftBrush");
        HeaderPendingChipText.Foreground = BrushOf("KoWarningBrush");
        UpdateSelectionBar();
    }

    private void ModeSplit_Click(object sender, RoutedEventArgs e)
    {
        _isSplitMode = true;
        MatrixViewContainer.Visibility = Visibility.Collapsed;
        SplitViewContainer.Visibility = Visibility.Visible;
        ModeSplitButton.ClearValue(Button.BackgroundProperty);
        ModeSplitButton.Style = (Style)Application.Current.Resources["KoPrimaryButtonStyle"];
        ModeMatrixButton.Style = null;
        ModeMatrixButton.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        HeaderPendingChip.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(52, 0, 0, 0));
        HeaderPendingChipText.Foreground = BrushOf("KoPrimaryButtonFgBrush");
        UpdateSelectionBar();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await LoadHubAsync();

    private async void KpiFilter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string scope)
        {
            _complianceScope = scope;
            _page = 1;
            await LoadHubAsync();
        }
    }

    private async void FilterControl_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressFilterEvents) return;
        _page = 1;
        await LoadHubAsync();
    }

    private async void ResetFilters_Click(object sender, RoutedEventArgs e)
    {
        _suppressFilterEvents = true;
        SearchBox.Text = "";
        _complianceScope = "all";
        if (ProgramFilterCombo.Items.Count > 0) ProgramFilterCombo.SelectedIndex = 0;
        if (CategoryFilterCombo.Items.Count > 0) CategoryFilterCombo.SelectedIndex = 0;
        if (MissingDocFilterCombo.Items.Count > 0) MissingDocFilterCombo.SelectedIndex = 0;
        _page = 1;
        _suppressFilterEvents = false;
        await LoadHubAsync();
    }

    private void ClearSelection_Click(object sender, RoutedEventArgs e)
    {
        _selectedStudentIds.Clear();
        UpdateSelectionBar();
        if (_hub is not null) RenderMatrixRows(_hub.Students, _hub.MatrixColumns);
    }

    private async void RemindSelected_Click(object sender, RoutedEventArgs e)
    {
        if (!DocumentReminderRecipients.SupportsReminders(_hub)) return;

        var ids = _selectedStudentIds.Select(s => int.TryParse(s, out var v) ? v : 0).Where(v => v > 0).ToList();
        if (ids.Count == 0)
        {
            ShowBanner(InfoBarSeverity.Warning, "Select at least one student with a valid ID before sending reminders.");
            return;
        }

        if (!await ActionModalHelper.ConfirmAsync(
            XamlRoot,
            $"Send Document Reminders ({ids.Count})?",
            $"Send missing-document reminder notifications to {ids.Count} selected student(s)?",
            "Send Reminders"))
        {
            return;
        }

        if (!DocumentReminderRecipients.SupportsReminders(_hub))
        {
            ShowBanner(InfoBarSeverity.Warning, LegacyReminderWarning);
            return;
        }

        await ActionModalHelper.RunButtonBusyAsync(sender as Button, "Sending...", async () =>
        {
            using var progress = _feedback.BeginProgress("Sending Reminders", $"Notifying {ids.Count} student(s)...");
            var res = await _studentService.SendBulkDocumentRemindersAsync(ids);
            if (res.IsSuccess)
            {
                var ok = res.Data ?? $"Reminders sent to {ids.Count} student(s).";
                progress.CompleteSuccess("Reminders Sent", ok);
                SetLocalBanner(InfoBarSeverity.Success, ok);
                _selectedStudentIds.Clear();
                UpdateSelectionBar();
                if (_hub is not null) RenderMatrixRows(_hub.Students, _hub.MatrixColumns);
            }
            else
            {
                var err = res.ErrorMessage ?? "Could not send reminders.";
                progress.CompleteError("Reminder Failed", err);
                SetLocalBanner(InfoBarSeverity.Error, err);
            }
        });
    }

    private async void PrevPage_Click(object sender, RoutedEventArgs e)
    {
        if (_page <= 1) return;
        _page--;
        await LoadHubAsync();
    }

    private async void NextPage_Click(object sender, RoutedEventArgs e)
    {
        if (_hub is null || _page >= _hub.Meta.LastPage) return;
        _page++;
        await LoadHubAsync();
    }

    private void SplitPrev_Click(object sender, RoutedEventArgs e)
    {
        if (_hub is null || _hub.Students.Count == 0) return;
        var idx = _hub.Students.FindIndex(s => s.Id == _activeSplitStudentId);
        if (idx > 0)
        {
            _activeSplitStudentId = _hub.Students[idx - 1].Id;
            RenderSplitReviewer(_hub.Students);
        }
    }

    private void SplitNext_Click(object sender, RoutedEventArgs e)
    {
        if (_hub is null || _hub.Students.Count == 0) return;
        var idx = _hub.Students.FindIndex(s => s.Id == _activeSplitStudentId);
        if (idx >= 0 && idx < _hub.Students.Count - 1)
        {
            _activeSplitStudentId = _hub.Students[idx + 1].Id;
            RenderSplitReviewer(_hub.Students);
        }
    }

    private void UpdateSelectionBar()
    {
        BulkRemindBar.Visibility = DocumentReminderRecipients.SupportsReminders(_hub)
            && _selectedStudentIds.Count > 0 && !_isSplitMode ? Visibility.Visible : Visibility.Collapsed;
        SelectedCountText.Text = $"{_selectedStudentIds.Count} student{(_selectedStudentIds.Count == 1 ? "" : "s")} selected";
    }

    private void HighlightKpiCard(Button btn, bool active, string accentKey, string softKey)
    {
        btn.BorderBrush = active ? BrushOf(accentKey) : BrushOf("KoHairlineBorderBrush");
        btn.Background = active ? BrushOf(softKey) : BrushOf("KoSurfaceCardBrush");
        btn.BorderThickness = new Thickness(active ? 1.5 : 1);
    }

    private (Brush Bg, Brush Fg) GetDocStatusBrushes(string status) => (status ?? "").ToLowerInvariant() switch
    {
        "verified" or "physical_on_file" => (BrushOf("KoSuccessSoftBrush"), BrushOf("KoSuccessBrush")),
        "waived" => (BrushOf("KoInfoSoftBrush"), BrushOf("KoInfoBrush")),
        "pending_review" => (BrushOf("KoWarningSoftBrush"), BrushOf("KoWarningBrush")),
        "rejected" => (BrushOf("KoDangerSoftBrush"), BrushOf("KoDangerBrush")),
        _ => (BrushOf("KoSurfaceSubtleBrush"), BrushOf("TextFillColorSecondaryBrush")),
    };

    private void SetLocalBanner(InfoBarSeverity severity, string message)
    {
        PageInfoBar.Severity = severity;
        PageInfoBar.Message = message;
        PageInfoBar.IsOpen = true;
    }

    private void ShowBanner(InfoBarSeverity severity, string message)
    {
        SetLocalBanner(severity, message);
        _feedback.Show(severity, message);
    }

    private Brush BrushOf(string key) => ThemeBrushHelper.GetBrush(this, key);
}
