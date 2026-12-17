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
using Microsoft.UI.Xaml.Navigation;

namespace KoAkademyDesktop.Views.Students;

public sealed partial class StudentDuplicatesPage : Page
{
    private readonly StudentManagementService _studentService;
    private readonly AppFeedbackService _feedback;
    private StudentDuplicatesWorkspaceDto? _workspace;
    private string _matchFilter = "all";
    private readonly Dictionary<string, (string? SourceId, string? TargetId)> _clusterSelections = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DuplicateTransferPreviewDto> _clusterPreviews = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _clusterArchiveSource = new(StringComparer.OrdinalIgnoreCase);
    private bool _isLoading;

    public StudentDuplicatesPage()
    {
        InitializeComponent();
        _studentService = App.Services.GetRequiredService<StudentManagementService>();
        _feedback = App.Services.GetRequiredService<AppFeedbackService>();
        ActualThemeChanged += (_, _) =>
        {
            if (_workspace is not null) RenderClusters(_workspace);
        };
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await ScanAsync();
    }

    private async Task ScanAsync()
    {
        if (_isLoading) return;
        _isLoading = true;
        LoadingSkeleton.Visibility = Visibility.Visible;
        ClustersPanel.Visibility = Visibility.Collapsed;

        try
        {
            var res = await _studentService.GetDuplicateClustersAsync();
            if (res.IsSuccess && res.Data is not null)
            {
                _workspace = res.Data;
                _clusterPreviews.Clear();
                foreach (var c in _workspace.Clusters)
                {
                    if (!_clusterSelections.ContainsKey(c.Id) && c.Students.Count >= 2)
                    {
                        // Default target: record with more enrollments or older record; source: the other
                        var sorted = c.Students
                            .OrderByDescending(s => s.EnrollmentsCount + s.ClassEnrollmentsCount)
                            .ThenByDescending(s => s.PortalLinked)
                            .ToList();
                        _clusterSelections[c.Id] = (SourceId: sorted[^1].Id, TargetId: sorted[0].Id);
                    }
                    if (!_clusterArchiveSource.ContainsKey(c.Id))
                    {
                        _clusterArchiveSource[c.Id] = true;
                    }
                }
                RenderClusters(_workspace);
            }
            else
            {
                ShowBanner(InfoBarSeverity.Error, res.ErrorMessage ?? "Could not scan duplicate students.");
            }
        }
        finally
        {
            _isLoading = false;
            LoadingSkeleton.Visibility = Visibility.Collapsed;
            ClustersPanel.Visibility = Visibility.Visible;
        }
    }

    private void RenderClusters(StudentDuplicatesWorkspaceDto ws)
    {
        KpiClustersText.Text = ws.Stats.TotalClusters.ToString();
        KpiEmailText.Text = ws.Stats.EmailClusters.ToString();
        KpiIdentityText.Text = ws.Stats.IdentityClusters.ToString();
        KpiAffectedText.Text = ws.Stats.AffectedStudents.ToString();

        FilterAllBtn.Style = _matchFilter == "all" ? (Style)Application.Current.Resources["AccentButtonStyle"] : null;
        FilterEmailBtn.Style = _matchFilter == "email" ? (Style)Application.Current.Resources["AccentButtonStyle"] : null;
        FilterIdentityBtn.Style = _matchFilter == "name_dob" ? (Style)Application.Current.Resources["AccentButtonStyle"] : null;

        var search = (SearchBox.Text ?? "").Trim();
        var filtered = ws.Clusters.Where(c =>
        {
            if (_matchFilter == "email" && c.MatchType is not ("email" or "both")) return false;
            if (_matchFilter == "name_dob" && c.MatchType is not ("name_dob" or "both")) return false;
            if (string.IsNullOrWhiteSpace(search)) return true;
            return c.MatchValue.Contains(search, StringComparison.OrdinalIgnoreCase)
                || c.Students.Any(s =>
                    s.FullName.Contains(search, StringComparison.OrdinalIgnoreCase)
                    || s.StudentId?.Contains(search, StringComparison.OrdinalIgnoreCase) == true
                    || s.Email?.Contains(search, StringComparison.OrdinalIgnoreCase) == true);
        }).ToList();

        ClustersPanel.Children.Clear();
        if (filtered.Count == 0)
        {
            var empty = new Border { Padding = new Thickness(28), Style = (Style)Application.Current.Resources["KoCardBorderStyle"] };
            var sp = new StackPanel { Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center };
            sp.Children.Add(new FontIcon { Glyph = "\uE73E", FontSize = 28, Foreground = BrushOf("KoSuccessBrush") });
            sp.Children.Add(new TextBlock { Text = ws.Clusters.Count == 0 ? "No duplicate student records detected" : "No duplicate clusters match your filter", FontSize = 15, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center });
            sp.Children.Add(new TextBlock { Text = "All active student records have clean, distinct email and identity signatures.", FontSize = 12, Foreground = BrushOf("TextFillColorSecondaryBrush"), HorizontalAlignment = HorizontalAlignment.Center });
            empty.Child = sp;
            ClustersPanel.Children.Add(empty);
            return;
        }

        foreach (var cluster in filtered)
        {
            ClustersPanel.Children.Add(BuildClusterCard(cluster));
        }
    }

    private Border BuildClusterCard(DuplicateClusterDto cluster)
    {
        var (sourceId, targetId) = _clusterSelections.TryGetValue(cluster.Id, out var pair) ? pair : (null, null);
        _clusterPreviews.TryGetValue(cluster.Id, out var preview);
        var archiveSource = _clusterArchiveSource.GetValueOrDefault(cluster.Id, true);

        var card = new Border
        {
            Padding = new Thickness(16),
            Style = (Style)Application.Current.Resources["KoCardBorderStyle"],
        };
        var root = new StackPanel { Spacing = 12 };

        // Header
        var head = new Grid { ColumnSpacing = 12 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var headLeft = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        var (mBg, mFg) = cluster.MatchType switch
        {
            "both" => (BrushOf("KoDangerSoftBrush"), BrushOf("KoDangerBrush")),
            "email" => (BrushOf("KoWarningSoftBrush"), BrushOf("KoWarningBrush")),
            _ => (BrushOf("KoInfoSoftBrush"), BrushOf("KoInfoBrush")),
        };
        headLeft.Children.Add(new Border
        {
            Background = mBg,
            Style = (Style)Application.Current.Resources["KoPillBadgeStyle"],
            Child = new TextBlock { Text = cluster.MatchLabel, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = mFg },
        });
        headLeft.Children.Add(new TextBlock { Text = cluster.MatchValue, FontSize = 13.5, FontWeight = FontWeights.SemiBold });
        headLeft.Children.Add(new TextBlock { Text = $"({cluster.Students.Count} profiles)", FontSize = 12, Foreground = BrushOf("TextFillColorSecondaryBrush") });
        head.Children.Add(headLeft);

        var previewBtn = new Button
        {
            Height = 30,
            Padding = new Thickness(12, 0, 12, 0),
            IsEnabled = !string.IsNullOrWhiteSpace(sourceId) && !string.IsNullOrWhiteSpace(targetId) && sourceId != targetId,
            Content = SemanticIconHelper.CreateActionContent(
                preview is null ? "Preview Transfer Impact" : "Refresh Impact Preview",
                preview is null ? "\uE7B3" : "\uE72C",
                preview is null ? SemanticIconTone.Purple : SemanticIconTone.Cyan,
                11.5,
                12,
                spacing: 5),
        };
        previewBtn.Click += async (_, _) => await LoadMergePreviewAsync(cluster.Id, sourceId!, targetId!, previewBtn);
        Grid.SetColumn(previewBtn, 1);
        head.Children.Add(previewBtn);
        root.Children.Add(head);

        // Side-by-side Student Cards Grid
        var cardsGrid = new Grid { ColumnSpacing = 12, RowSpacing = 12 };
        var cols = Math.Min(3, Math.Max(2, cluster.Students.Count));
        for (var c = 0; c < cols; c++) cardsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var rows = (int)Math.Ceiling(cluster.Students.Count / (double)cols);
        for (var r = 0; r < rows; r++) cardsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (var i = 0; i < cluster.Students.Count; i++)
        {
            var st = cluster.Students[i];
            var isSource = st.Id == sourceId;
            var isTarget = st.Id == targetId;

            var sCard = new Border
            {
                Padding = new Thickness(14),
                CornerRadius = new CornerRadius(8),
                Background = isTarget
                    ? BrushOf("KoSuccessSoftBrush")
                    : (isSource ? BrushOf("KoWarningSoftBrush") : BrushOf("KoSurfaceSubtleBrush")),
                BorderBrush = isTarget
                    ? BrushOf("KoSuccessBrush")
                    : (isSource ? BrushOf("KoWarningBrush") : BrushOf("KoHairlineBorderBrush")),
                BorderThickness = new Thickness(isTarget || isSource ? 2 : 1),
            };

            var sp = new StackPanel { Spacing = 6 };
            var nameRow = new Grid();
            var nameBtn = new HyperlinkButton { Padding = new Thickness(0), Content = new TextBlock { Text = st.FullName, FontSize = 14, FontWeight = FontWeights.SemiBold } };
            nameBtn.Click += (_, _) => Frame.Navigate(typeof(StudentDetailPage), new StudentDetailNavArgs(st.Id));
            nameRow.Children.Add(nameBtn);

            if (isTarget || isSource)
            {
                var roleBadge = new Border
                {
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Background = BrushOf(isTarget ? "KoSuccessBrush" : "KoWarningBrush"),
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(8, 2, 8, 2),
                    Child = new TextBlock { Text = isTarget ? "TARGET (KEEP)" : "SOURCE (MERGE)", FontSize = 10, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) },
                };
                nameRow.Children.Add(roleBadge);
            }
            sp.Children.Add(nameRow);

            sp.Children.Add(new TextBlock { Text = $"{st.StudentId} · {st.Program} · {st.Status}", FontSize = 12, FontWeight = FontWeights.Medium });
            sp.Children.Add(new TextBlock { Text = $"Email: {(string.IsNullOrWhiteSpace(st.Email) ? "—" : st.Email)}", FontSize = 11.5, Foreground = BrushOf("TextFillColorSecondaryBrush") });
            sp.Children.Add(new TextBlock { Text = $"Birth Date: {(string.IsNullOrWhiteSpace(st.BirthDate) ? "—" : st.BirthDate)} · Created: {st.CreatedAt}", FontSize = 11.5, Foreground = BrushOf("TextFillColorSecondaryBrush") });
            sp.Children.Add(new TextBlock
            {
                Text = $"Enrollments: {st.EnrollmentsCount} · Classes: {st.ClassEnrollmentsCount} · Portal: {(st.PortalLinked ? "Linked" : "None")}",
                FontSize = 11.5,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });

            var roleBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 4, 0, 0) };
            var setSrcBtn = new Button
            {
                Height = 26,
                Padding = new Thickness(9, 0, 9, 0),
                IsEnabled = !isSource,
                Content = SemanticIconHelper.CreateActionContent("Source (Merge From)", "\uE8AB", SemanticIconTone.Orange, 10.5, 11, spacing: 5),
            };
            setSrcBtn.Click += (_, _) =>
            {
                var nextTarget = targetId == st.Id ? sourceId : targetId;
                _clusterSelections[cluster.Id] = (st.Id, nextTarget);
                _clusterPreviews.Remove(cluster.Id);
                if (_workspace is not null) RenderClusters(_workspace);
            };
            var setTgtBtn = new Button
            {
                Height = 26,
                Padding = new Thickness(9, 0, 9, 0),
                IsEnabled = !isTarget,
                Content = SemanticIconHelper.CreateActionContent("Target (Keep)", "\uE73E", SemanticIconTone.Emerald, 10.5, 11, spacing: 5),
            };
            setTgtBtn.Click += (_, _) =>
            {
                var nextSource = sourceId == st.Id ? targetId : sourceId;
                _clusterSelections[cluster.Id] = (nextSource, st.Id);
                _clusterPreviews.Remove(cluster.Id);
                if (_workspace is not null) RenderClusters(_workspace);
            };
            roleBtns.Children.Add(setSrcBtn);
            roleBtns.Children.Add(setTgtBtn);
            sp.Children.Add(roleBtns);

            sCard.Child = sp;
            Grid.SetRow(sCard, i / cols);
            Grid.SetColumn(sCard, i % cols);
            cardsGrid.Children.Add(sCard);
        }
        root.Children.Add(cardsGrid);

        // Transfer Impact Preview Panel (when previewed)
        if (preview is not null)
        {
            var impactBox = new Border
            {
                Padding = new Thickness(14),
                CornerRadius = new CornerRadius(8),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf("KoInfoBrush"),
                BorderThickness = new Thickness(1),
            };
            var impStack = new StackPanel { Spacing = 10 };
            impStack.Children.Add(new TextBlock
            {
                Text = $"Transfer Impact Preview: {preview.SourceName} ({preview.SourceStudentId}) → {preview.TargetName} ({preview.TargetStudentId})",
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
            });

            var counts = preview.RecordsToTransfer;
            var catGrid = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
            (string Label, int Count)[] categories =
            [
                ("Enrollments", counts.EnrollmentsCount),
                ("Subjects", counts.SubjectEnrollmentsCount),
                ("Classes", counts.ClassEnrollmentsCount),
                ("Tuitions", counts.TuitionLedgersCount),
                ("Transactions", counts.TransactionsCount),
                ("Attendance", counts.AttendanceRecordsCount),
                ("Clearances", counts.ClearancesCount),
                ("Documents", counts.DocumentsCount),
                ("Holds", counts.HoldsCount),
                ("Status Records", counts.StatusRecordsCount),
            ];
            const int columns = 5;
            for (var column = 0; column < columns; column++)
            {
                catGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            }
            for (var row = 0; row < (categories.Length + columns - 1) / columns; row++)
            {
                catGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            }
            for (var ci = 0; ci < categories.Length; ci++)
            {
                var tile = new Border
                {
                    Padding = new Thickness(8, 6, 8, 6),
                    CornerRadius = new CornerRadius(6),
                    Background = BrushOf("KoSurfaceCardBrush"),
                    BorderBrush = BrushOf("KoHairlineBorderBrush"),
                    BorderThickness = new Thickness(1),
                    Child = new StackPanel
                    {
                        Spacing = 1,
                        Children =
                        {
                            new TextBlock { Text = categories[ci].Count.ToString(), FontSize = 15, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center },
                            new TextBlock { Text = categories[ci].Label, FontSize = 10, Foreground = BrushOf("TextFillColorSecondaryBrush"), HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis },
                        },
                    },
                };
                Grid.SetColumn(tile, ci % columns);
                Grid.SetRow(tile, ci / columns);
                catGrid.Children.Add(tile);
            }
            impStack.Children.Add(catGrid);

            if (preview.Warnings.Count > 0)
            {
                var warnBox = new Border { Padding = new Thickness(10, 6, 10, 6), CornerRadius = new CornerRadius(6), Background = BrushOf("KoWarningSoftBrush") };
                var warnStack = new StackPanel { Spacing = 2 };
                foreach (var w in preview.Warnings)
                {
                    warnStack.Children.Add(new TextBlock { Text = $"⚠ {w}", FontSize = 11.5, Foreground = BrushOf("KoWarningBrush"), TextWrapping = TextWrapping.Wrap });
                }
                warnBox.Child = warnStack;
                impStack.Children.Add(warnBox);
            }

            var footer = new Grid { ColumnSpacing = 12 };
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var archiveChk = new CheckBox { Content = "Archive / move source duplicate to Trash after merge (recommended)", IsChecked = archiveSource };
            archiveChk.Checked += (_, _) => _clusterArchiveSource[cluster.Id] = true;
            archiveChk.Unchecked += (_, _) => _clusterArchiveSource[cluster.Id] = false;
            footer.Children.Add(archiveChk);

            var mergeBtn = new Button
            {
                Height = 32,
                IsEnabled = preview.SafeToProceed,
                Padding = new Thickness(14, 0, 14, 0),
                Style = (Style)Application.Current.Resources["AccentButtonStyle"],
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    Children =
                    {
                        new FontIcon { Glyph = "\uEA3C", FontSize = 12 },
                        new TextBlock { Text = "Execute Merge", FontSize = 12 },
                    },
                },
            };
            mergeBtn.Click += async (_, _) => await ConfirmAndMergeAsync(preview, _clusterArchiveSource.GetValueOrDefault(cluster.Id, true), mergeBtn);
            Grid.SetColumn(mergeBtn, 1);
            footer.Children.Add(mergeBtn);

            impStack.Children.Add(footer);
            impactBox.Child = impStack;
            root.Children.Add(impactBox);
        }

        card.Child = root;
        return card;
    }

    private async Task LoadMergePreviewAsync(string clusterId, string sourceId, string targetId, Button? triggerButton = null)
    {
        await ActionModalHelper.RunButtonBusyAsync(triggerButton, "Analyzing...", async () =>
        {
            using var progress = _feedback.BeginProgress("Analyzing Merge Impact", "Checking enrollments, grades, and documents to transfer...");
            var res = await _studentService.PreviewDuplicateMergeAsync(sourceId, targetId);
            if (res.IsSuccess && res.Data is not null)
            {
                _clusterPreviews[clusterId] = res.Data;
                if (_workspace is not null) RenderClusters(_workspace);
                progress.CompleteSuccess("Impact Preview Ready", $"{res.Data.RecordsToTransfer.Total} related record(s) found for transfer.");
            }
            else
            {
                var err = res.ErrorMessage ?? "Could not generate merge impact preview.";
                progress.CompleteError("Preview Failed", err);
                PageInfoBar.Severity = InfoBarSeverity.Error;
                PageInfoBar.Message = err;
                PageInfoBar.IsOpen = true;
            }
        });
    }

    private async Task ConfirmAndMergeAsync(DuplicateTransferPreviewDto preview, bool archiveSource, Button? triggerButton = null)
    {
        if (!preview.SafeToProceed) return;

        if (!await ActionModalHelper.ConfirmAsync(
            XamlRoot,
            "Confirm Student Record Merge",
            $"Merge {preview.SourceName} ({preview.SourceStudentId}) into {preview.TargetName} ({preview.TargetStudentId})?",
            "Merge Records",
            consequenceNote: $"{preview.RecordsToTransfer.Total} related record(s) will be reassigned to the target student.{(archiveSource ? " The source record will be moved to Trash." : "")}",
            isDanger: true))
        {
            return;
        }

        await ActionModalHelper.RunButtonBusyAsync(triggerButton, "Merging...", async () =>
        {
            using var progress = _feedback.BeginProgress("Merging Student Records", $"Transferring records into {preview.TargetName}...");
            var res = await _studentService.MergeDuplicateStudentsAsync(preview.SourceId, preview.TargetId, archiveSource);
            if (res.IsSuccess)
            {
                var ok = res.Data ?? $"Merged {preview.SourceName} into {preview.TargetName}.";
                progress.CompleteSuccess("Students Merged", ok);
                PageInfoBar.Severity = InfoBarSeverity.Success;
                PageInfoBar.Message = ok;
                PageInfoBar.IsOpen = true;
                await ScanAsync();
            }
            else
            {
                var err = res.ErrorMessage ?? "Merge failed.";
                progress.CompleteError("Merge Failed", err);
                PageInfoBar.Severity = InfoBarSeverity.Error;
                PageInfoBar.Message = err;
                PageInfoBar.IsOpen = true;
            }
        });
    }

    private void BackToStudents_Click(object sender, RoutedEventArgs e)
    {
        if (Frame.CanGoBack) Frame.GoBack();
        else Frame.Navigate(typeof(StudentsPage));
    }

    private async void Rescan_Click(object sender, RoutedEventArgs e) => await ScanAsync();

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_workspace is not null) RenderClusters(_workspace);
    }

    private void FilterMatchType_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag)
        {
            _matchFilter = tag;
            if (_workspace is not null) RenderClusters(_workspace);
        }
    }

    private void ShowBanner(InfoBarSeverity severity, string message)
    {
        PageInfoBar.Severity = severity;
        PageInfoBar.Message = message;
        PageInfoBar.IsOpen = true;
        _feedback.Show(severity, message);
    }

    private Brush BrushOf(string key) => ThemeBrushHelper.GetBrush(this, key);
}
