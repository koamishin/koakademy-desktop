using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Notifications;
using KoAkademyDesktop.Services.Theming;
using KoAkademyDesktop.Views.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace KoAkademyDesktop.Views.Enrollments;

public sealed partial class EnrollmentWaitlistsPage : Page
{
    private readonly EnrollmentManagementService _service;
    private readonly AppSessionContext _session;
    private readonly AppFeedbackService _feedback;

    private WaitlistSnapshotDto? _snapshot;
    private string _activeMode = "unassigned"; // "unassigned" | "queue"
    private CancellationTokenSource? _searchDebounceCts;

    public EnrollmentWaitlistsPage()
    {
        InitializeComponent();
        _service = App.Services.GetRequiredService<EnrollmentManagementService>();
        _session = App.Services.GetRequiredService<AppSessionContext>();
        _feedback = App.Services.GetRequiredService<AppFeedbackService>();

        EnterpriseVisualHelper.AttachSmoothOpacityTransition(RowsContainer, 160);

        Loaded += EnrollmentWaitlistsPage_Loaded;
        Unloaded += (_, _) =>
        {
            _session.ContextChanged -= Session_ContextChanged;
            _searchDebounceCts?.Cancel();
        };
        ActualThemeChanged += (_, _) => RenderRows();
    }

    private Brush BrushOf(string key) => ThemeBrushHelper.GetBrush(this, key);

    private void Session_ContextChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(async () =>
        {
            SubtitleText.Text = $"{_session.ActiveSchoolDisplay} · {_session.ActiveTermDisplay}";
            await LoadDataAsync();
        });
    }

    private async void EnrollmentWaitlistsPage_Loaded(object sender, RoutedEventArgs e)
    {
        _session.ContextChanged -= Session_ContextChanged;
        _session.ContextChanged += Session_ContextChanged;
        SubtitleText.Text = $"{_session.ActiveSchoolDisplay} · {_session.ActiveTermDisplay}";
        await LoadDataAsync();
    }

    private async Task LoadDataAsync(bool preserveBannerOnError = false)
    {
        LoadingRing.IsActive = true;
        LoadingRing.Visibility = Visibility.Visible;
        RowsContainer.Children.Clear();

        var res = await _service.GetWaitlistSnapshotAsync();

        LoadingRing.IsActive = false;
        LoadingRing.Visibility = Visibility.Collapsed;

        if (!res.IsSuccess || res.Data is null)
        {
            var err = res.ErrorMessage ?? "Could not load unassigned seats and waitlists.";
            if (!preserveBannerOnError)
            {
                PageInfoBar.Severity = InfoBarSeverity.Error;
                PageInfoBar.Message = err;
                PageInfoBar.IsOpen = true;
            }
            _feedback.ShowError("Waitlists Load Failed", err);
            AutoAssignAllButton.IsEnabled = (_snapshot?.Stats?.AutoAssignableCount ?? 0) > 0;
            return;
        }

        _snapshot = res.Data;
        var st = _snapshot.Stats;
        KpiUnassignedText.Text = (st?.UnassignedCount ?? 0).ToString("N0");
        KpiAutoAssignableText.Text = (st?.AutoAssignableCount ?? 0).ToString("N0");
        KpiAllFullText.Text = (st?.AllSectionsFullCount ?? 0).ToString("N0");
        KpiWaitingText.Text = $"{st?.WaitingCount ?? 0} / {st?.PromotedCount ?? 0}";
        AutoAssignAllButton.IsEnabled = (st?.AutoAssignableCount ?? 0) > 0;

        var unassignedCnt = (_snapshot.Unassigned ?? []).Count;
        var queueCnt = (_snapshot.Waitlists ?? []).Count;
        TabUnassignedItem.Text = $"Unassigned Seats ({unassignedCnt})";
        TabQueueItem.Text = $"Waitlist Queue ({queueCnt})";

        RenderRows();
    }

    private void WaitlistModeSelectorBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!IsLoaded) return;
        if (sender.SelectedItem?.Tag is string mode)
        {
            _activeMode = mode;
            SectionColHeaderText.Text = _activeMode == "queue" ? "QUEUE / PREFERRED SECTION" : "CLASS SECTION";
            RenderRows();
        }
    }

    private void RenderRows()
    {
        RowsContainer.Children.Clear();
        if (_activeMode == "queue")
        {
            RenderWaitlistQueueRows();
        }
        else
        {
            RenderUnassignedRows();
        }
    }

    private void RenderUnassignedRows()
    {
        var all = _snapshot?.Unassigned ?? [];
        var q = SearchBox.Text.Trim();
        var items = string.IsNullOrWhiteSpace(q)
            ? all
            : all.Where(i =>
                i.StudentName.Contains(q, StringComparison.OrdinalIgnoreCase)
                || (i.StudentNumber ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)
                || (i.CourseCode ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)
                || (i.SubjectCode ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)
                || (i.SubjectTitle ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();

        RowCountText.Text = $"{items.Count:N0} {(items.Count == 1 ? "item" : "items")}";

        if (items.Count == 0)
        {
            RowsContainer.Children.Add(new TextBlock
            {
                Text = "All enrolled subjects currently have assigned class sections.",
                FontSize = 12.5,
                Margin = new Thickness(8, 24, 8, 24),
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });
            return;
        }

        var monoFont = new FontFamily("Cascadia Mono, Consolas");
        foreach (var item in items)
        {
            var openClasses = item.OpenClasses ?? [];
            var fullClasses = item.FullClasses ?? [];
            var hasOpen = openClasses.Count > 0;

            var card = new Border
            {
                Padding = new Thickness(8, 9, 10, 9),
                CornerRadius = new CornerRadius(6),
                Background = BrushOf("KoSurfaceSubtleBrush"),
            };

            var g = new Grid { ColumnSpacing = 12 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.6, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.7, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.5, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.45, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.05, GridUnitType.Star) });

            var studentRow = new Grid { ColumnSpacing = 8 };
            studentRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            studentRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var strip = new Border
            {
                Width = 3,
                Height = 28,
                CornerRadius = new CornerRadius(2),
                VerticalAlignment = VerticalAlignment.Center,
                Background = BrushOf(hasOpen ? "KoSuccessBrush" : (item.IsWaitlisted ? "KoInfoBrush" : "KoDangerBrush")),
            };
            var studentStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            studentStack.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, item.StudentName, q, fontSize: 12.5, baseWeight: FontWeights.SemiBold));
            studentStack.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, item.StudentNumber ?? "—", q, fontSize: 11, baseWeight: FontWeights.Normal, defaultFgKey: "TextFillColorSecondaryBrush", fontFamily: monoFont));
            Grid.SetColumn(strip, 0); Grid.SetColumn(studentStack, 1);
            studentRow.Children.Add(strip); studentRow.Children.Add(studentStack);

            var progBadge = EnterpriseVisualHelper.CreateProgramBadge(this, item.CourseCode, q);
            progBadge.VerticalAlignment = VerticalAlignment.Center;

            var subStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            subStack.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, item.SubjectCode ?? "—", q, fontSize: 12.5, baseWeight: FontWeights.SemiBold));
            subStack.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, item.SubjectTitle ?? "", q, fontSize: 11.5, baseWeight: FontWeights.Normal, defaultFgKey: "TextFillColorSecondaryBrush"));

            FrameworkElement sectionControl;
            FrameworkElement actionControl;

            if (hasOpen)
            {
                var secStack = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
                var secCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 12 };
                foreach (var cls in openClasses)
                {
                    var slotsText = cls.MaxSlots > 0 ? $"{cls.EnrolledCount}/{cls.MaxSlots} slots" : "Unlimited";
                    secCombo.Items.Add(new ComboBoxItem { Content = $"{cls.Section} ({slotsText})", Tag = cls });
                }
                secCombo.SelectedIndex = 0;

                var firstCls = openClasses[0];
                var occHost = new ContentControl { HorizontalAlignment = HorizontalAlignment.Left };
                void UpdateOccupancy(WaitlistOpenClassDto selected)
                {
                    var pct = selected.MaxSlots > 0 ? (double)selected.EnrolledCount / selected.MaxSlots * 100.0 : 40.0;
                    occHost.Content = EnterpriseVisualHelper.CreateMiniBar(this, pct, pct >= 90 ? "KoWarningBrush" : "KoSuccessBrush", width: 120);
                }
                UpdateOccupancy(firstCls);
                secCombo.SelectionChanged += (_, _) =>
                {
                    if (secCombo.SelectedItem is ComboBoxItem sci && sci.Tag is WaitlistOpenClassDto chosen)
                    {
                        UpdateOccupancy(chosen);
                    }
                };
                secStack.Children.Add(secCombo);
                secStack.Children.Add(occHost);
                sectionControl = secStack;

                var assignBtn = new Button { Content = SemanticIconHelper.CreateActionContent("Assign Seat", "\uE73E", SemanticIconTone.Emerald, 11.5, 12, spacing: 5), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Padding = new Thickness(12, 5, 12, 5) };
                var seId = item.SubjectEnrollmentId;
                var studentName = item.StudentName;
                assignBtn.Click += async (_, _) =>
                {
                    if (secCombo.SelectedItem is not ComboBoxItem sci || sci.Tag is not WaitlistOpenClassDto chosenCls)
                    {
                        _feedback.ShowWarning("Select Section", "Choose an open class section first.");
                        return;
                    }

                    await ActionModalHelper.RunButtonBusyAsync(assignBtn, "Assigning...", async () =>
                    {
                        var r = await _service.AssignSeatAsync(seId, chosenCls.Id, forceOverload: false);
                        ShowFeedback(r, $"Assigned {studentName} to {chosenCls.Section}");
                        if (r.IsSuccess) await LoadDataAsync(preserveBannerOnError: true);
                    });
                };
                actionControl = assignBtn;
            }
            else if (fullClasses.Count > 0)
            {
                var fullStack = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
                var fullCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 12 };
                foreach (var cls in fullClasses)
                {
                    fullCombo.Items.Add(new ComboBoxItem { Content = $"{cls.Section} ({cls.EnrolledCount}/{cls.MaxSlots} FULL)", Tag = cls });
                }
                fullCombo.SelectedIndex = 0;
                fullStack.Children.Add(fullCombo);
                if (item.IsWaitlisted && item.WaitlistPosition.HasValue)
                {
                    fullStack.Children.Add(new TextBlock
                    {
                        Text = $"Waitlisted at #{item.WaitlistPosition.Value}",
                        FontSize = 10.5,
                        Foreground = BrushOf("KoInfoBrush"),
                    });
                }
                sectionControl = fullStack;

                var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
                var seId = item.SubjectEnrollmentId;
                var studentName = item.StudentName;
                if (!item.IsWaitlisted)
                {
                    var wlBtn = new Button { Content = SemanticIconHelper.CreateActionContent("Waitlist", "\uE916", SemanticIconTone.Amber, 11, 11.5, spacing: 5), FontSize = 11.5, Padding = new Thickness(9, 4, 9, 4) };
                    AutomationProperties.SetName(wlBtn, $"Add {item.StudentName} to Waitlist");
                    wlBtn.Click += async (_, _) =>
                    {
                        var prefId = fullCombo.SelectedItem is ComboBoxItem fci && fci.Tag is WaitlistOpenClassDto fc ? (int?)fc.Id : null;
                        await ActionModalHelper.RunButtonBusyAsync(wlBtn, "Adding...", async () =>
                        {
                            var r = await _service.AddToWaitlistAsync(seId, prefId);
                            ShowFeedback(r, $"{studentName} Waitlisted");
                            if (r.IsSuccess) await LoadDataAsync(preserveBannerOnError: true);
                        });
                    };
                    btnRow.Children.Add(wlBtn);
                }

                var ovBtn = new Button { Content = SemanticIconHelper.CreateActionContent("Overload", "\uE710", SemanticIconTone.Orange, 11, 11.5, spacing: 5), FontSize = 11.5, Padding = new Thickness(9, 4, 9, 4) };
                AutomationProperties.SetName(ovBtn, $"Force Overload for {item.StudentName}");
                ovBtn.Click += async (_, _) =>
                {
                    if (fullCombo.SelectedItem is not ComboBoxItem fci || fci.Tag is not WaitlistOpenClassDto chosenCls)
                    {
                        _feedback.ShowWarning("Select Section", "Choose a class section first.");
                        return;
                    }

                    if (!await ActionModalHelper.ConfirmAsync(
                        XamlRoot,
                        "Confirm Force Capacity Overload?",
                        $"Assign {studentName} into full section {chosenCls.Section} ({chosenCls.EnrolledCount}/{chosenCls.MaxSlots})?",
                        "Force Overload",
                        consequenceNote: "This exceeds the class section's maximum room/slot capacity.",
                        isDanger: true))
                    {
                        return;
                    }

                    await ActionModalHelper.RunButtonBusyAsync(ovBtn, "Overloading...", async () =>
                    {
                        var r = await _service.AssignSeatAsync(seId, chosenCls.Id, forceOverload: true);
                        ShowFeedback(r, $"Overloaded {studentName} into {chosenCls.Section}");
                        if (r.IsSuccess) await LoadDataAsync(preserveBannerOnError: true);
                    });
                };
                btnRow.Children.Add(ovBtn);
                actionControl = btnRow;
            }
            else
            {
                sectionControl = new Border
                {
                    Padding = new Thickness(8, 3, 8, 4),
                    CornerRadius = new CornerRadius(4),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center,
                    Background = BrushOf("KoDangerSoftBrush"),
                    Child = new TextBlock { Text = "No sections scheduled", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = BrushOf("KoDangerBrush") },
                };
                var seId = item.SubjectEnrollmentId;
                var studentName = item.StudentName;
                var wlOnlyBtn = new Button { Content = SemanticIconHelper.CreateActionContent(item.IsWaitlisted ? $"Queue #{item.WaitlistPosition}" : "Add to Waitlist", "\uE916", SemanticIconTone.Amber, 11, 11.5, spacing: 5), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, FontSize = 11.5, Padding = new Thickness(10, 4, 10, 4), IsEnabled = !item.IsWaitlisted };
                wlOnlyBtn.Click += async (_, _) =>
                {
                    await ActionModalHelper.RunButtonBusyAsync(wlOnlyBtn, "Adding...", async () =>
                    {
                        var r = await _service.AddToWaitlistAsync(seId, null);
                        ShowFeedback(r, $"{studentName} Waitlisted");
                        if (r.IsSuccess) await LoadDataAsync(preserveBannerOnError: true);
                    });
                };
                actionControl = wlOnlyBtn;
            }

            Grid.SetColumn(studentRow, 0);
            Grid.SetColumn(progBadge, 1);
            Grid.SetColumn(subStack, 2);
            Grid.SetColumn(sectionControl, 3);
            Grid.SetColumn(actionControl, 4);

            g.Children.Add(studentRow);
            g.Children.Add(progBadge);
            g.Children.Add(subStack);
            g.Children.Add(sectionControl);
            g.Children.Add(actionControl);
            card.Child = g;
            RowsContainer.Children.Add(card);
        }
    }

    private void RenderWaitlistQueueRows()
    {
        var all = _snapshot?.Waitlists ?? [];
        var q = SearchBox.Text.Trim();
        var items = string.IsNullOrWhiteSpace(q)
            ? all
            : all.Where(w =>
                w.StudentName.Contains(q, StringComparison.OrdinalIgnoreCase)
                || (w.StudentNumber ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)
                || (w.CourseCode ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)
                || (w.SubjectCode ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)
                || (w.PreferredSection ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();

        RowCountText.Text = $"{items.Count:N0} queued";

        if (items.Count == 0)
        {
            RowsContainer.Children.Add(new TextBlock
            {
                Text = "No students are currently waiting in class queues.",
                FontSize = 12.5,
                Margin = new Thickness(8, 24, 8, 24),
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });
            return;
        }

        var monoFont = new FontFamily("Cascadia Mono, Consolas");
        foreach (var entry in items)
        {
            var isWaiting = string.Equals(entry.Status, "waiting", StringComparison.OrdinalIgnoreCase);

            var card = new Border
            {
                Padding = new Thickness(8, 9, 10, 9),
                CornerRadius = new CornerRadius(6),
                Background = BrushOf("KoSurfaceSubtleBrush"),
            };

            var g = new Grid { ColumnSpacing = 12 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.6, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.7, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.5, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.45, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.05, GridUnitType.Star) });

            var studentRow = new Grid { ColumnSpacing = 9 };
            studentRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            studentRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var posBadge = new Border
            {
                Padding = new Thickness(7, 3, 7, 3),
                CornerRadius = new CornerRadius(4),
                VerticalAlignment = VerticalAlignment.Center,
                Background = BrushOf(isWaiting ? "KoInfoSoftBrush" : "KoSuccessSoftBrush"),
                Child = new TextBlock
                {
                    Text = $"#{entry.Position}",
                    FontFamily = monoFont,
                    FontSize = 11.5,
                    FontWeight = FontWeights.Bold,
                    Foreground = BrushOf(isWaiting ? "KoInfoBrush" : "KoSuccessBrush"),
                },
            };

            var studentStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            studentStack.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, entry.StudentName, q, fontSize: 12.5, baseWeight: FontWeights.SemiBold));
            studentStack.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, entry.StudentNumber ?? "—", q, fontSize: 11, baseWeight: FontWeights.Normal, defaultFgKey: "TextFillColorSecondaryBrush", fontFamily: monoFont));
            Grid.SetColumn(posBadge, 0); Grid.SetColumn(studentStack, 1);
            studentRow.Children.Add(posBadge); studentRow.Children.Add(studentStack);

            var progBadge = EnterpriseVisualHelper.CreateProgramBadge(this, entry.CourseCode, q);
            progBadge.VerticalAlignment = VerticalAlignment.Center;

            var subStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            subStack.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, entry.SubjectCode ?? "—", q, fontSize: 12.5, baseWeight: FontWeights.SemiBold));
            subStack.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, entry.SubjectTitle ?? "", q, fontSize: 11.5, baseWeight: FontWeights.Normal, defaultFgKey: "TextFillColorSecondaryBrush"));

            var prefStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            prefStack.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(entry.PreferredSection) ? "Any open section" : $"Preferred: {entry.PreferredSection}",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
            });
            if (!string.IsNullOrWhiteSpace(entry.Notes))
            {
                prefStack.Children.Add(new TextBlock
                {
                    Text = entry.Notes,
                    FontSize = 11,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
            }

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            if (isWaiting)
            {
                var captured = entry;
                var promoteBtn = new Button { Content = SemanticIconHelper.CreateActionContent("Promote", "\uE74A", SemanticIconTone.Emerald, 11, 11.5, spacing: 5), FontSize = 11.5, Padding = new Thickness(10, 4, 10, 4) };
                AutomationProperties.SetName(promoteBtn, $"Promote {captured.StudentName}");
                promoteBtn.Click += async (_, _) =>
                {
                    var targetClass = captured.OpenClasses?.FirstOrDefault()?.Id ?? captured.PreferredClassId;
                    var force = (captured.OpenClasses is null || captured.OpenClasses.Count == 0);
                    if (force && !await ActionModalHelper.ConfirmAsync(
                        XamlRoot,
                        "Promote with Capacity Overload?",
                        $"No open seats remain for {captured.StudentName}. Promote into the preferred section using Force Overload?",
                        "Promote & Overload",
                        consequenceNote: "This will exceed the section's configured seat limit.",
                        isDanger: true))
                    {
                        return;
                    }

                    await ActionModalHelper.RunButtonBusyAsync(promoteBtn, "Promoting...", async () =>
                    {
                        var r = await _service.PromoteWaitlistAsync(captured.Id, targetClass, forceOverload: force);
                        ShowFeedback(r, $"Promoted {captured.StudentName}");
                        if (r.IsSuccess) await LoadDataAsync(preserveBannerOnError: true);
                    });
                };

                var removeBtn = new Button { Content = SemanticIconHelper.CreateActionContent("Remove", "\uE74D", SemanticIconTone.Rose, 11, 11.5, spacing: 5), FontSize = 11.5, Padding = new Thickness(9, 4, 9, 4) };
                AutomationProperties.SetName(removeBtn, $"Remove {captured.StudentName} from Waitlist");
                removeBtn.Click += async (_, _) =>
                {
                    if (!await ActionModalHelper.ConfirmAsync(
                        XamlRoot,
                        "Remove from Waitlist?",
                        $"Permanently remove {captured.StudentName} from the waitlist queue for {captured.SubjectCode}?",
                        "Remove",
                        isDanger: true))
                    {
                        return;
                    }

                    await ActionModalHelper.RunButtonBusyAsync(removeBtn, "Removing...", async () =>
                    {
                        var r = await _service.CancelWaitlistAsync(captured.Id);
                        ShowFeedback(r, $"Removed {captured.StudentName}");
                        if (r.IsSuccess) await LoadDataAsync(preserveBannerOnError: true);
                    });
                };

                actions.Children.Add(promoteBtn);
                actions.Children.Add(removeBtn);
            }
            else
            {
                actions.Children.Add(new Border
                {
                    Padding = new Thickness(8, 2, 8, 3),
                    CornerRadius = new CornerRadius(4),
                    Background = BrushOf("KoSuccessSoftBrush"),
                    Child = new TextBlock { Text = entry.Status, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = BrushOf("KoSuccessBrush") },
                });
            }

            Grid.SetColumn(studentRow, 0);
            Grid.SetColumn(progBadge, 1);
            Grid.SetColumn(subStack, 2);
            Grid.SetColumn(prefStack, 3);
            Grid.SetColumn(actions, 4);

            g.Children.Add(studentRow);
            g.Children.Add(progBadge);
            g.Children.Add(subStack);
            g.Children.Add(prefStack);
            g.Children.Add(actions);
            card.Child = g;
            RowsContainer.Children.Add(card);
        }
    }

    private void ShowFeedback(ApiResult<string> res, string? successTitle = null)
    {
        var severity = res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error;
        var msg = res.IsSuccess ? (res.Data ?? "Completed.") : (res.ErrorMessage ?? "Operation failed.");
        PageInfoBar.Severity = severity;
        PageInfoBar.Message = msg;
        PageInfoBar.IsOpen = true;
        _feedback.Show(severity, msg, res.IsSuccess ? (successTitle ?? "Waitlist Updated") : "Waitlist Action Failed");
    }

    private async void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;

        _searchDebounceCts?.Cancel();
        _searchDebounceCts = new CancellationTokenSource();
        var ct = _searchDebounceCts.Token;

        RowsContainer.Opacity = 0.62;
        try
        {
            await Task.Delay(160, ct);
            RenderRows();
            RowsContainer.Opacity = 1.0;
        }
        catch (TaskCanceledException)
        {
        }
    }

    private async void AutoAssignAllButton_Click(object sender, RoutedEventArgs e)
    {
        var count = _snapshot?.Stats?.AutoAssignableCount ?? 0;
        if (!await ActionModalHelper.ConfirmAsync(
            XamlRoot,
            "Auto-Assign Open Seats?",
            $"Automatically place {(count > 0 ? count.ToString("N0") : "eligible")} unassigned student subject(s) into available open class sections?",
            "Auto-Assign Seats"))
        {
            return;
        }

        await ActionModalHelper.RunButtonBusyAsync(AutoAssignAllButton, "Assigning...", async () =>
        {
            using var progress = _feedback.BeginProgress("Auto-Assigning Seats", "Placing students into open class sections...");
            var res = await _service.AutoAssignSeatsAsync();
            if (res.IsSuccess)
            {
                var msg = res.Data ?? "Open seats assigned.";
                progress.CompleteSuccess("Seats Assigned", msg);
                PageInfoBar.Severity = InfoBarSeverity.Success;
                PageInfoBar.Message = msg;
                PageInfoBar.IsOpen = true;
            }
            else
            {
                var err = res.ErrorMessage ?? "Could not auto-assign open seats.";
                progress.CompleteError("Auto-Assign Failed", err);
                PageInfoBar.Severity = InfoBarSeverity.Error;
                PageInfoBar.Message = err;
                PageInfoBar.IsOpen = true;
            }
            await LoadDataAsync(preserveBannerOnError: true);
        });
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e) => await LoadDataAsync();

    private void BackToEnrollments_Click(object sender, RoutedEventArgs e)
    {
        if (Frame is not null && Frame.CanGoBack) Frame.GoBack();
        else Frame?.Navigate(typeof(EnrollmentsPage));
    }
}
