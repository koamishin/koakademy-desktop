using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Documents;
using KoAkademyDesktop.Services.Theming;
using KoAkademyDesktop.Views.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace KoAkademyDesktop.Views.Students;

public sealed partial class StudentDocumentsHubPage : Page
{
    private readonly StudentManagementService _studentService;
    private readonly DesktopDocumentService _documentService;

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

    public StudentDocumentsHubPage()
    {
        InitializeComponent();
        _studentService = App.Services.GetRequiredService<StudentManagementService>();
        _documentService = App.Services.GetRequiredService<DesktopDocumentService>();
        ModeSplitButton.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

        ActualThemeChanged += (_, _) =>
        {
            if (_hub is not null) RenderHub(_hub);
        };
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
            var courseTag = (ProgramFilterCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            var typeTag = (CategoryFilterCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            var missingTag = (MissingDocFilterCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();

            var res = await _studentService.GetDocumentsHubAsync(
                search: string.IsNullOrWhiteSpace(SearchBox.Text) ? null : SearchBox.Text.Trim(),
                compliance: _complianceScope,
                missingDoc: missingTag,
                studentType: typeTag,
                courseId: courseTag,
                page: _page,
                perPage: 25);

            if (res.IsSuccess && res.Data is not null)
            {
                _hub = res.Data;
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

        HighlightKpiCard(KpiAllBtn, _complianceScope == "all", "KoBrandAccentBrush", "KoBrandAccentSoftBrush");
        HighlightKpiCard(KpiCompliantBtn, _complianceScope == "complete", "KoSuccessBrush", "KoSuccessSoftBrush");
        HighlightKpiCard(KpiPendingBtn, _complianceScope == "pending_review", "KoWarningBrush", "KoWarningSoftBrush");
        HighlightKpiCard(KpiMissingBtn, _complianceScope == "missing", "KoDangerBrush", "KoDangerSoftBrush");

        UpdateSelectionBar();
        RenderColumnStats(hub.ColumnStats);
        RenderMatrixRows(hub.Students, hub.MatrixColumns);
        RenderSplitReviewer(hub.Students);

        PaginationInfoText.Text = $"Showing {hub.Students.Count} of {hub.Meta.Total} student(s) · Page {hub.Meta.CurrentPage} of {Math.Max(1, hub.Meta.LastPage)}";
        PrevPageBtn.IsEnabled = hub.Meta.CurrentPage > 1;
        NextPageBtn.IsEnabled = hub.Meta.CurrentPage < hub.Meta.LastPage;
    }

    private void RenderColumnStats(List<StudentMatrixColumnStatDto> stats)
    {
        ColumnStatsPanel.Children.Clear();
        foreach (var st in stats)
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
            if (st.Missing > 0 || st.Rejected > 0)
            {
                var remBtn = new Button { Height = 22, Padding = new Thickness(6, 0, 6, 0), HorizontalAlignment = HorizontalAlignment.Right, Content = new TextBlock { Text = "Remind", FontSize = 10.5 } };
                remBtn.Click += async (_, _) =>
                {
                    var res = await _studentService.SendBulkDocumentRemindersAsync(null, st.Key);
                    ShowBanner(res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error, res.IsSuccess ? (res.Data ?? "Reminders queued.") : (res.ErrorMessage ?? "Failed."));
                };
                sub.Children.Add(remBtn);
            }
            sp.Children.Add(sub);
            card.Child = sp;
            ColumnStatsPanel.Children.Add(card);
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
            };

            var g = new Grid { ColumnSpacing = 12 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(240) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(116) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var chk = new CheckBox { MinWidth = 28, IsChecked = _selectedStudentIds.Contains(row.Id), VerticalAlignment = VerticalAlignment.Center };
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
            var studioBtn = new Button { Height = 28, Padding = new Thickness(10, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center, Content = new TextBlock { Text = "Studio", FontSize = 11.5 } };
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
            Content = new TextBlock { Text = $"{symbol} {slot.ShortLabel}", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = fg },
        };
        ToolTipService.SetToolTip(btn, $"{slot.Label}: {StudentManagementService.FormatDocStatus(slot.Status)} — Click to review or upload");
        btn.Click += async (_, _) => await OpenQuickSlotReviewDialogAsync(student, slot);
        return btn;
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

        // Render Right Rapid Decision Checklist Rail
        foreach (var slot in active.Slots)
        {
            var isSlotSelected = selectedSlot is not null && string.Equals(slot.Key, selectedSlot.Key, StringComparison.OrdinalIgnoreCase);
            var card = new Border
            {
                Padding = new Thickness(10, 8, 10, 8),
                CornerRadius = new CornerRadius(6),
                Background = isSlotSelected ? BrushOf("KoSurfaceCardBrush") : BrushOf("KoWorkspaceSurfaceBrush"),
                BorderBrush = isSlotSelected ? BrushOf("KoBrandAccentBrush") : BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(isSlotSelected ? 1.5 : 1),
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
                    verifyBtn.Click += async (_, _) => await PerformSlotActionAsync(active.Id, slot.Key, "verify", null, true);
                    acts.Children.Add(verifyBtn);
                }
                if (!slot.HasFile && slot.Status != "physical_on_file")
                {
                    var physBtn = new Button { Height = 26, Padding = new Thickness(8, 0, 8, 0), Content = new TextBlock { Text = "Physical", FontSize = 11 } };
                    physBtn.Click += async (_, _) => await PerformSlotActionAsync(active.Id, slot.Key, "physical", null, false);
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
            Padding = new Thickness(24),
            Style = (Style)Application.Current.Resources["KoCardBorderStyle"],
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Top,
        };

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
                MinHeight = 240,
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
            var openBtn = new Button { Margin = new Thickness(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Center, Style = (Style)Application.Current.Resources["KoPrimaryButtonStyle"], Content = "Inspect Document in Lightbox Viewer" };
            openBtn.Click += async (_, _) => await PreviewSlotAsync(student, slot);
            pvStack.Children.Add(openBtn);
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
                BorderThickness = new Thickness(1),
            };
            var emStack = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            emStack.Children.Add(new FontIcon { Glyph = "\uE8E5", FontSize = 32, Foreground = BrushOf("TextFillColorTertiaryBrush") });
            emStack.Children.Add(new TextBlock { Text = "No digital file attached", FontSize = 14, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center });
            emStack.Children.Add(new TextBlock { Text = slot.Description, FontSize = 12, Foreground = BrushOf("TextFillColorSecondaryBrush"), HorizontalAlignment = HorizontalAlignment.Center, TextWrapping = TextWrapping.Wrap });
            var upBtn = new Button { Margin = new Thickness(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Center, Style = (Style)Application.Current.Resources["KoPrimaryButtonStyle"], Content = "Upload & Auto-Verify File..." };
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

    public void SwitchToSplitModeForPreview()
    {
        ModeSplit_Click(this, new RoutedEventArgs());
    }

    // =========================================================================
    // QUICK REVIEW DIALOG & ACTIONS
    // =========================================================================

    private async Task OpenQuickSlotReviewDialogAsync(StudentDocumentMatrixRowDto student, StudentDocumentSlotDto slot)
    {
        var sp = new StackPanel { Spacing = 10, MinWidth = 440 };
        sp.Children.Add(new TextBlock { Text = $"{student.FullName} ({student.StudentId})", FontWeight = FontWeights.SemiBold });
        sp.Children.Add(new TextBlock
        {
            Text = slot.HasFile
                ? $"Status: {StudentManagementService.FormatDocStatus(slot.Status)} · File: {slot.FileName} ({slot.UploadedAtLabel ?? "—"})"
                : $"Status: {StudentManagementService.FormatDocStatus(slot.Status)} · No file uploaded.",
            FontSize = 12,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
        });

        var quickBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (slot.HasFile)
        {
            var prevBtn = new Button { Content = "Preview Document" };
            prevBtn.Click += async (_, _) => await PreviewSlotAsync(student, slot);
            quickBtns.Children.Add(prevBtn);
        }
        var uploadBtn = new Button { Content = slot.HasFile ? "Upload Replacement..." : "Upload File..." };
        sp.Children.Add(quickBtns);

        var actionCombo = new ComboBox { Header = "Review Decision", HorizontalAlignment = HorizontalAlignment.Stretch };
        actionCombo.Items.Add(new ComboBoxItem { Content = "Verify Document (Compliant)", Tag = "verify" });
        actionCombo.Items.Add(new ComboBoxItem { Content = "Reject & Request Re-upload", Tag = "reject" });
        actionCombo.Items.Add(new ComboBoxItem { Content = "Mark Physical Copy on File", Tag = "physical" });
        actionCombo.Items.Add(new ComboBoxItem { Content = "Waive Requirement", Tag = "waive" });
        actionCombo.Items.Add(new ComboBoxItem { Content = "Reset to Missing", Tag = "reset" });
        actionCombo.SelectedIndex = 0;

        var presetCombo = new ComboBox { Header = "Rejection Preset", HorizontalAlignment = HorizontalAlignment.Stretch, Visibility = Visibility.Collapsed };
        foreach (var p in StudentManagementService.DocumentRejectionPresets) presetCombo.Items.Add(p);

        var reasonBox = new TextBox { Header = "Reason / Notes", PlaceholderText = "Required for Reject or Waive", AcceptsReturn = true, Height = 68, Visibility = Visibility.Collapsed };
        var notifyCheck = new CheckBox { Content = "Notify student by email & portal alert", IsChecked = true };

        presetCombo.SelectionChanged += (_, _) =>
        {
            if (presetCombo.SelectedItem is string p) reasonBox.Text = p;
        };
        actionCombo.SelectionChanged += (_, _) =>
        {
            var tag = (actionCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "verify";
            presetCombo.Visibility = tag == "reject" ? Visibility.Visible : Visibility.Collapsed;
            reasonBox.Visibility = tag is "reject" or "waive" ? Visibility.Visible : Visibility.Collapsed;
        };

        sp.Children.Add(actionCombo);
        sp.Children.Add(presetCombo);
        sp.Children.Add(reasonBox);
        sp.Children.Add(notifyCheck);

        var dlg = new ContentDialog
        {
            Title = $"Review: {slot.Label}",
            Content = sp,
            PrimaryButtonText = "Apply Decision",
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        uploadBtn.Click += async (_, _) =>
        {
            dlg.Hide();
            await PickAndUploadSlotAsync(student.Id, slot.Key);
        };
        quickBtns.Children.Add(uploadBtn);

        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var action = (actionCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "verify";
        if (action is "reject" or "waive" && string.IsNullOrWhiteSpace(reasonBox.Text))
        {
            ShowBanner(InfoBarSeverity.Warning, "Provide a reason when rejecting or waiving a document.");
            return;
        }

        await PerformSlotActionAsync(student.Id, slot.Key, action, string.IsNullOrWhiteSpace(reasonBox.Text) ? null : reasonBox.Text.Trim(), notifyCheck.IsChecked == true);
    }

    private async Task PerformSlotActionAsync(string studentId, string slotKey, string action, string? reason, bool notify)
    {
        var res = await _studentService.ReviewDocumentSlotAsync(studentId, slotKey, action, reason, notify);
        ShowBanner(res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error,
            res.IsSuccess ? $"Updated {slotKey} ({action})." : (res.ErrorMessage ?? "Update failed."));
        await LoadHubAsync();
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

        var file = await picker.PickSingleFileAsync();
        if (file is null) return;

        var bytes = await File.ReadAllBytesAsync(file.Path);
        var res = await _studentService.UploadFixedDocumentAsync(studentId, slotKey, file.Name, bytes, file.ContentType);
        ShowBanner(res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error,
            res.IsSuccess ? $"Uploaded & verified {file.Name}." : (res.ErrorMessage ?? "Upload failed."));
        await LoadHubAsync();
    }

    private async Task PreviewSlotAsync(StudentDocumentMatrixRowDto student, StudentDocumentSlotDto slot)
    {
        var fetched = await _documentService.FetchDocumentAsync(
            slot.PreviewUrl ?? $"/api/v1/admin/students/{student.Id}/documents/fixed/{slot.Key}",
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
        var ids = _selectedStudentIds.Select(s => int.TryParse(s, out var v) ? v : 0).Where(v => v > 0).ToList();
        var res = await _studentService.SendBulkDocumentRemindersAsync(ids.Count > 0 ? ids : null);
        ShowBanner(res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error, res.IsSuccess ? (res.Data ?? "Reminders sent.") : (res.ErrorMessage ?? "Failed."));
        _selectedStudentIds.Clear();
        UpdateSelectionBar();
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
        BulkRemindBar.Visibility = _selectedStudentIds.Count > 0 && !_isSplitMode ? Visibility.Visible : Visibility.Collapsed;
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

    private void ShowBanner(InfoBarSeverity severity, string message)
    {
        PageInfoBar.Severity = severity;
        PageInfoBar.Message = message;
        PageInfoBar.IsOpen = true;
    }

    private Brush BrushOf(string key) => ThemeBrushHelper.GetBrush(this, key);
}
