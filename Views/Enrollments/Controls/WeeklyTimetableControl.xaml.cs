using KoAkademyDesktop.Services.Scheduling;
using KoAkademyDesktop.Services.Theming;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace KoAkademyDesktop.Views.Enrollments.Controls;

public sealed partial class WeeklyTimetableControl : UserControl
{
    private const int StartHour = 7;          // 7:00 AM
    private const int DefaultEndHour = 18;    // 6:00 PM (expands up to 9:00 PM when needed)
    private const int MaxEndHour = 21;        // 9:00 PM
    private const double HourHeightPx = 44.0; // Generous proportional vertical scale (484px for 7 AM–6 PM)

    private IReadOnlyList<TimetableSubjectInput> _subjects = [];
    private List<ScheduleConflictDto> _conflicts = [];
    private string? _highlightedSubjectKey;
    private bool _showClickHint;
    private string _clickHintText = "Click any block to swap section";
    private readonly List<(string SubjectKey, Border BlockBorder, bool HasConflict, SolidColorBrush NormalBorder)> _renderedBlocks = [];

    public event Action<string?>? SubjectHovered;
    public event Action<string>? SubjectClicked;

    public bool ShowClickHint
    {
        get => _showClickHint;
        set
        {
            _showClickHint = value;
            UpdateClickHintVisibility();
        }
    }

    public string ClickHintText
    {
        get => _clickHintText;
        set
        {
            _clickHintText = string.IsNullOrWhiteSpace(value) ? "Click any block to swap section" : value;
            if (InteractionHintText is not null)
            {
                InteractionHintText.Text = _clickHintText;
            }
        }
    }

    public WeeklyTimetableControl()
    {
        InitializeComponent();
        ActualThemeChanged += (_, _) => RenderMatrix();
    }

    private void UpdateClickHintVisibility()
    {
        if (InteractionHintText is not null)
        {
            InteractionHintText.Text = _clickHintText;
            InteractionHintText.Visibility = _showClickHint && _subjects.Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
    }

    public IReadOnlyList<ScheduleConflictDto> SetSubjects(IReadOnlyList<TimetableSubjectInput> subjects)
    {
        _subjects = subjects ?? [];
        _conflicts = ScheduleConflictEngine.DetectConflicts(_subjects);
        RenderMatrix();
        return _conflicts;
    }

    public void SetHighlightedSubject(string? subjectKey)
    {
        _highlightedSubjectKey = subjectKey;
        ApplyHighlightState();
    }

    public static (SolidColorBrush Background, SolidColorBrush Border, SolidColorBrush Accent, SolidColorBrush Foreground) GetSubjectPalette(
        FrameworkElement scope,
        int paletteIndex)
    {
        var isDark = scope.ActualTheme == ElementTheme.Dark;
        var idx = Math.Abs(paletteIndex) % 8;

        return idx switch
        {
            // 0: Sky Blue
            0 => isDark
                ? (Brush(0x28, 0x38, 0xBD, 0xF8), Brush(0x66, 0x38, 0xBD, 0xF8), Brush(0xFF, 0x38, 0xBD, 0xF8), Brush(0xFF, 0xE0, 0xF2, 0xFE))
                : (Brush(0x1E, 0x02, 0x84, 0xC7), Brush(0x55, 0x02, 0x84, 0xC7), Brush(0xFF, 0x02, 0x84, 0xC7), Brush(0xFF, 0x0C, 0x4A, 0x6E)),
            // 1: Emerald
            1 => isDark
                ? (Brush(0x28, 0x10, 0xB9, 0x81), Brush(0x66, 0x34, 0xD3, 0x99), Brush(0xFF, 0x34, 0xD3, 0x99), Brush(0xFF, 0xD1, 0xFA, 0xE5))
                : (Brush(0x1C, 0x05, 0x96, 0x69), Brush(0x55, 0x05, 0x96, 0x69), Brush(0xFF, 0x05, 0x96, 0x69), Brush(0xFF, 0x06, 0x4E, 0x3B)),
            // 2: Violet
            2 => isDark
                ? (Brush(0x28, 0xA7, 0x8B, 0xFA), Brush(0x66, 0xA7, 0x8B, 0xFA), Brush(0xFF, 0xA7, 0x8B, 0xFA), Brush(0xFF, 0xED, 0xE9, 0xFE))
                : (Brush(0x1C, 0x7C, 0x3A, 0xED), Brush(0x55, 0x7C, 0x3A, 0xED), Brush(0xFF, 0x7C, 0x3A, 0xED), Brush(0xFF, 0x4C, 0x1D, 0x95)),
            // 3: Amber
            3 => isDark
                ? (Brush(0x28, 0xF5, 0x9E, 0x0B), Brush(0x66, 0xFB, 0xBF, 0x24), Brush(0xFF, 0xFB, 0xBF, 0x24), Brush(0xFF, 0xFE, 0xF3, 0xC7))
                : (Brush(0x22, 0xD9, 0x77, 0x06), Brush(0x55, 0xD9, 0x77, 0x06), Brush(0xFF, 0xD9, 0x77, 0x06), Brush(0xFF, 0x78, 0x35, 0x0F)),
            // 4: Cyan
            4 => isDark
                ? (Brush(0x28, 0x06, 0xB6, 0xD4), Brush(0x66, 0x22, 0xD3, 0xEE), Brush(0xFF, 0x22, 0xD3, 0xEE), Brush(0xFF, 0xCF, 0xFA, 0xFE))
                : (Brush(0x1C, 0x08, 0x91, 0xB2), Brush(0x55, 0x08, 0x91, 0xB2), Brush(0xFF, 0x08, 0x91, 0xB2), Brush(0xFF, 0x16, 0x4E, 0x63)),
            // 5: Indigo
            5 => isDark
                ? (Brush(0x28, 0x81, 0x8C, 0xF8), Brush(0x66, 0x81, 0x8C, 0xF8), Brush(0xFF, 0x81, 0x8C, 0xF8), Brush(0xFF, 0xE0, 0xE7, 0xFF))
                : (Brush(0x1C, 0x4F, 0x46, 0xE5), Brush(0x55, 0x4F, 0x46, 0xE5), Brush(0xFF, 0x4F, 0x46, 0xE5), Brush(0xFF, 0x31, 0x2E, 0x81)),
            // 6: Teal
            6 => isDark
                ? (Brush(0x28, 0x2D, 0xD4, 0xBF), Brush(0x66, 0x2D, 0xD4, 0xBF), Brush(0xFF, 0x2D, 0xD4, 0xBF), Brush(0xFF, 0xCC, 0xFB, 0xF1))
                : (Brush(0x1C, 0x0D, 0x94, 0x88), Brush(0x55, 0x0D, 0x94, 0x88), Brush(0xFF, 0x0D, 0x94, 0x88), Brush(0xFF, 0x13, 0x4E, 0x4A)),
            // 7: Rose
            _ => isDark
                ? (Brush(0x28, 0xFB, 0x71, 0x85), Brush(0x66, 0xFB, 0x71, 0x85), Brush(0xFF, 0xFB, 0x71, 0x85), Brush(0xFF, 0xFF, 0xE4, 0xE6))
                : (Brush(0x1C, 0xE1, 0x1D, 0x48), Brush(0x55, 0xE1, 0x1D, 0x48), Brush(0xFF, 0xE1, 0x1D, 0x48), Brush(0xFF, 0x88, 0x13, 0x37)),
        };

        static SolidColorBrush Brush(byte a, byte r, byte g, byte b) => new(Color.FromArgb(a, r, g, b));
    }

    private Brush BrushOf(string key) => ThemeBrushHelper.GetBrush(this, key);

    private void RenderMatrix()
    {
        _renderedBlocks.Clear();
        DayHeaderGrid.Children.Clear();
        DayHeaderGrid.ColumnDefinitions.Clear();
        MatrixBodyGrid.Children.Clear();
        MatrixBodyGrid.ColumnDefinitions.Clear();
        ClashListPanel.Children.Clear();
        TbaChipsPanel.Children.Clear();

        var conflictSlotKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in _conflicts)
        {
            conflictSlotKeys.Add($"{c.SubjectAKey}:{c.Day}:{c.SlotAIndex}");
            conflictSlotKeys.Add($"{c.SubjectBKey}:{c.Day}:{c.SlotBIndex}");
        }

        // Group raw blocks per weekday and track TBA subjects
        var rawByDay = new Dictionary<string, List<ScheduleConflictEngine.RawDayBlock>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, _) in ScheduleConflictEngine.WeekDays)
        {
            rawByDay[key] = [];
        }

        var tbaItems = new List<(string Code, string Label)>();
        var plottedSubjectCount = 0;
        var maxBlockEndMin = DefaultEndHour * 60;

        foreach (var sub in _subjects)
        {
            var placed = 0;
            var slots = sub.Schedules ?? [];
            for (var sIdx = 0; sIdx < slots.Count; sIdx++)
            {
                var slot = slots[sIdx];
                var day = ScheduleConflictEngine.NormalizeDay(slot.Day);
                if (!rawByDay.TryGetValue(day, out var bucket)) continue;

                var startMin = ScheduleConflictEngine.ParseTimeToMinutes(slot.StartTime);
                var endMin = ScheduleConflictEngine.ParseTimeToMinutes(slot.EndTime);
                if (startMin < 0 || endMin <= startMin) continue;

                var clampedStart = Math.Max(StartHour * 60, startMin);
                var clampedEnd = Math.Min(MaxEndHour * 60, endMin);
                if (clampedEnd <= clampedStart) continue;

                if (clampedEnd > maxBlockEndMin)
                {
                    maxBlockEndMin = clampedEnd;
                }

                var hasConflict = slot.ChecksTimeConflicts && conflictSlotKeys.Contains($"{sub.SubjectKey}:{day}:{sIdx}");
                var roomLabel = slot.IsOnline
                    ? (string.IsNullOrWhiteSpace(slot.DeliveryLabel) ? "Online" : slot.DeliveryLabel)
                    : (string.IsNullOrWhiteSpace(slot.Room) ? sub.Section : slot.Room);

                bucket.Add(new ScheduleConflictEngine.RawDayBlock(
                    Id: $"{sub.SubjectKey}-{day}-{sIdx}",
                    SubjectKey: sub.SubjectKey,
                    SubjectCode: sub.SubjectCode,
                    SubjectTitle: sub.SubjectTitle,
                    Section: sub.Section,
                    Instructor: sub.Instructor,
                    Day: day,
                    StartMin: clampedStart,
                    EndMin: clampedEnd,
                    TimeLabel: $"{ScheduleConflictEngine.FormatCompactTime(startMin)}–{ScheduleConflictEngine.FormatCompactTime(endMin)}",
                    RoomLabel: roomLabel,
                    IsOnline: slot.IsOnline,
                    ChecksConflicts: slot.ChecksTimeConflicts,
                    HasConflict: hasConflict,
                    PaletteIndex: sub.PaletteIndex));

                placed++;
            }

            if (placed > 0)
            {
                plottedSubjectCount++;
            }
            else
            {
                var label = sub.HasSeat && !string.IsNullOrWhiteSpace(sub.Section)
                    ? $"{sub.Section} — TBA"
                    : "Unassigned";
                tbaItems.Add((sub.SubjectCode, label));
            }
        }

        var hasSunday = rawByDay["Sunday"].Count > 0;
        var visibleDays = hasSunday
            ? ScheduleConflictEngine.WeekDays
            : ScheduleConflictEngine.WeekDays[..6];

        var endHour = Math.Clamp((int)Math.Ceiling(maxBlockEndMin / 60.0), DefaultEndHour, MaxEndHour);
        var hourCount = endHour - StartHour;
        var startMinutes = StartHour * 60;
        var totalHeight = hourCount * HourHeightPx;

        // Header & status badge
        SubtitleText.Text = $"{plottedSubjectCount} of {_subjects.Count} subject{(_subjects.Count == 1 ? "" : "s")} plotted · {(hasSunday ? "Mon–Sun" : "Mon–Sat")}, {ScheduleConflictEngine.FormatHourAxis(StartHour)}–{ScheduleConflictEngine.FormatHourAxis(endHour)}";
        UpdateClickHintVisibility();

        if (_conflicts.Count > 0)
        {
            StatusBadge.Visibility = Visibility.Visible;
            StatusBadge.Background = BrushOf("KoDangerSoftBrush");
            StatusBadgeIcon.Glyph = "\uE7BA";
            StatusBadgeIcon.Foreground = BrushOf("KoDangerBrush");
            StatusBadgeText.Foreground = BrushOf("KoDangerBrush");
            StatusBadgeText.Text = $"{_conflicts.Count} {(_conflicts.Count == 1 ? "clash" : "clashes")}";

            ClashAlertBorder.Visibility = Visibility.Visible;
            ClashAlertTitle.Text = $"Schedule conflict detected ({_conflicts.Count})";
            foreach (var c in _conflicts.Take(4))
            {
                ClashListPanel.Children.Add(new TextBlock
                {
                    Text = $"• {c.SubjectACode} ↔ {c.SubjectBCode} · {c.OverlapWindow}",
                    FontSize = 11.5,
                    FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                    Foreground = BrushOf("TextFillColorPrimaryBrush"),
                });
            }
        }
        else if (plottedSubjectCount > 0)
        {
            StatusBadge.Visibility = Visibility.Visible;
            StatusBadge.Background = BrushOf("KoSuccessSoftBrush");
            StatusBadgeIcon.Glyph = "\uE73E";
            StatusBadgeIcon.Foreground = BrushOf("KoSuccessBrush");
            StatusBadgeText.Foreground = BrushOf("KoSuccessBrush");
            StatusBadgeText.Text = "No clashes";
            ClashAlertBorder.Visibility = Visibility.Collapsed;
        }
        else
        {
            StatusBadge.Visibility = Visibility.Collapsed;
            ClashAlertBorder.Visibility = Visibility.Collapsed;
        }

        // TBA Footer
        if (tbaItems.Count > 0)
        {
            TbaFooterBorder.Visibility = Visibility.Visible;
            const int maxShown = 12;
            foreach (var (code, label) in tbaItems.Take(maxShown))
            {
                TbaChipsPanel.Children.Add(new Border
                {
                    Padding = new Thickness(7, 2, 7, 2),
                    CornerRadius = new CornerRadius(4),
                    Background = BrushOf("KoSurfaceSubtleBrush"),
                    BorderBrush = BrushOf("KoHairlineBorderBrush"),
                    BorderThickness = new Thickness(1),
                    Child = new TextBlock
                    {
                        Text = $"{code} ({label})",
                        FontSize = 11,
                        Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    },
                });
            }
            if (tbaItems.Count > maxShown)
            {
                TbaChipsPanel.Children.Add(new Border
                {
                    Padding = new Thickness(7, 2, 7, 2),
                    CornerRadius = new CornerRadius(4),
                    Background = BrushOf("KoSurfaceSubtleBrush"),
                    BorderBrush = BrushOf("KoHairlineBorderBrush"),
                    BorderThickness = new Thickness(1),
                    Child = new TextBlock
                    {
                        Text = $"+{tbaItems.Count - maxShown} more",
                        FontSize = 11,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    },
                });
            }
        }
        else
        {
            TbaFooterBorder.Visibility = Visibility.Collapsed;
        }

        if (plottedSubjectCount == 0)
        {
            DayHeaderStrip.Visibility = Visibility.Collapsed;
            MatrixScrollViewer.Visibility = Visibility.Collapsed;
            EmptyStatePanel.Visibility = Visibility.Visible;
            return;
        }

        EmptyStatePanel.Visibility = Visibility.Collapsed;
        DayHeaderStrip.Visibility = Visibility.Visible;
        MatrixScrollViewer.Visibility = Visibility.Visible;

        var monoFont = new FontFamily("Cascadia Mono, Consolas");
        var hairlineBrush = BrushOf("KoHairlineBorderBrush");
        var subtleGuideBrush = BrushOf("KoSurfaceSubtleBrush");

        // Build sticky day header columns + matrix body columns (exact matching widths so headers & body never drift)
        DayHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(42) });
        MatrixBodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(42) });

        var timeAxisHeader = new TextBlock
        {
            Text = "TIME",
            FontSize = 9.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 6, 5, 6),
        };
        Grid.SetColumn(timeAxisHeader, 0);
        DayHeaderGrid.Children.Add(timeAxisHeader);

        // Time axis column
        var timeAxisGrid = new Grid { Height = totalHeight };
        for (var h = 0; h < hourCount; h++)
        {
            var top = h * HourHeightPx;
            var slotLabel = new Border
            {
                Height = HourHeightPx,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, top, 0, 0),
                BorderBrush = hairlineBrush,
                BorderThickness = new Thickness(0, h == 0 ? 0 : 1, 0, 0),
                Padding = new Thickness(0, 3, 5, 0),
                Child = new TextBlock
                {
                    Text = ScheduleConflictEngine.FormatHourAxis(StartHour + h),
                    FontSize = 9.5,
                    FontFamily = monoFont,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    HorizontalAlignment = HorizontalAlignment.Right,
                },
            };
            timeAxisGrid.Children.Add(slotLabel);
        }
        Grid.SetColumn(timeAxisGrid, 0);
        MatrixBodyGrid.Children.Add(timeAxisGrid);

        // Build each weekday column
        for (var dIdx = 0; dIdx < visibleDays.Length; dIdx++)
        {
            var (dayKey, dayShort) = visibleDays[dIdx];
            var colIndex = dIdx + 1;

            DayHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            MatrixBodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var positionedBlocks = ScheduleConflictEngine.LayoutDayBlocks(rawByDay[dayKey]);

            // Day header cell
            var headerCell = new Border
            {
                BorderBrush = hairlineBrush,
                BorderThickness = new Thickness(1, 0, 0, 0),
                Padding = new Thickness(6, 5, 5, 5),
            };
            var headerInner = new Grid();
            headerInner.Children.Add(new TextBlock
            {
                Text = dayShort,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            });
            if (positionedBlocks.Count > 0)
            {
                headerInner.Children.Add(new TextBlock
                {
                    Text = positionedBlocks.Count.ToString(),
                    FontSize = 10,
                    FontFamily = monoFont,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }
            headerCell.Child = headerInner;
            Grid.SetColumn(headerCell, colIndex);
            DayHeaderGrid.Children.Add(headerCell);

            // Day body column
            var dayColBorder = new Border
            {
                Height = totalHeight,
                BorderBrush = hairlineBrush,
                BorderThickness = new Thickness(1, 0, 0, 0),
            };
            var dayCanvasGrid = new Grid { Height = totalHeight };

            // Hour & subtle half-hour guide lines
            for (var h = 0; h < hourCount; h++)
            {
                var top = h * HourHeightPx;
                dayCanvasGrid.Children.Add(new Border
                {
                    Height = HourHeightPx,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, top, 0, 0),
                    BorderBrush = h == 0 ? new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)) : subtleGuideBrush,
                    BorderThickness = new Thickness(0, h == 0 ? 0 : 1, 0, 0),
                    IsHitTestVisible = false,
                });

                dayCanvasGrid.Children.Add(new Border
                {
                    Height = 1,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, top + (HourHeightPx / 2.0), 0, 0),
                    Background = subtleGuideBrush,
                    Opacity = 0.42,
                    IsHitTestVisible = false,
                });
            }

            // Plot positioned blocks (nested *-column Grid handles split lanes cleanly on resize!)
            foreach (var blk in positionedBlocks)
            {
                var topPx = ((blk.StartMin - startMinutes) / 60.0) * HourHeightPx;
                var rawHeight = ((blk.EndMin - blk.StartMin) / 60.0) * HourHeightPx;
                var heightPx = Math.Max(26.0, rawHeight - 2.0);

                var (palBg, palBorder, palAccent, palFg) = GetSubjectPalette(this, blk.PaletteIndex);
                var blockBg = blk.HasConflict ? BrushOf("KoDangerSoftBrush") : palBg;
                var blockBorderBrush = blk.HasConflict ? (SolidColorBrush)BrushOf("KoDangerBrush") : palBorder;
                var accentBrush = blk.HasConflict ? BrushOf("KoDangerBrush") : palAccent;
                var textFg = blk.HasConflict ? BrushOf("TextFillColorPrimaryBrush") : palFg;

                var blockBorder = new Border
                {
                    Height = heightPx,
                    VerticalAlignment = VerticalAlignment.Top,
                    CornerRadius = new CornerRadius(5),
                    Background = blockBg,
                    BorderBrush = blockBorderBrush,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(0),
                };
                EnterpriseVisualHelper.AttachSmoothOpacityTransition(blockBorder, 130);

                var innerGrid = new Grid();
                innerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
                innerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var accentBar = new Border
                {
                    Background = accentBrush,
                    CornerRadius = new CornerRadius(4, 0, 0, 4),
                };
                Grid.SetColumn(accentBar, 0);
                innerGrid.Children.Add(accentBar);

                var contentStack = new StackPanel
                {
                    Padding = blk.LaneCount > 1 ? new Thickness(4, 3, 3, 2) : new Thickness(7, 4, 6, 3),
                    Spacing = 1,
                    VerticalAlignment = VerticalAlignment.Top,
                };

                var topLine = new Grid { ColumnSpacing = blk.LaneCount > 1 ? 2 : 4 };
                topLine.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                topLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                topLine.Children.Add(new TextBlock
                {
                    Text = blk.SubjectCode,
                    FontSize = blk.LaneCount > 1 ? 10 : 11,
                    FontFamily = monoFont,
                    FontWeight = FontWeights.Bold,
                    Foreground = textFg,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });

                if (blk.HasConflict && blk.LaneCount <= 1)
                {
                    var warnIcon = new FontIcon
                    {
                        Glyph = "\uE7BA",
                        FontSize = 10,
                        Foreground = BrushOf("KoDangerBrush"),
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    Grid.SetColumn(warnIcon, 1);
                    topLine.Children.Add(warnIcon);
                }
                else if (blk.IsOnline)
                {
                    var globeIcon = new FontIcon
                    {
                        Glyph = "\uE774",
                        FontSize = 9.5,
                        Foreground = textFg,
                        Opacity = 0.85,
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    Grid.SetColumn(globeIcon, 1);
                    topLine.Children.Add(globeIcon);
                }

                contentStack.Children.Add(topLine);

                if (heightPx >= 58 && !string.IsNullOrWhiteSpace(blk.SubjectTitle))
                {
                    contentStack.Children.Add(new TextBlock
                    {
                        Text = blk.SubjectTitle,
                        FontSize = 10,
                        FontWeight = FontWeights.Medium,
                        Foreground = textFg,
                        Opacity = 0.90,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    });
                }

                if (heightPx >= 36)
                {
                    contentStack.Children.Add(new TextBlock
                    {
                        Text = blk.TimeLabel,
                        FontSize = 9.5,
                        FontFamily = monoFont,
                        Foreground = textFg,
                        Opacity = 0.84,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    });
                }

                if (heightPx >= 80 && !string.IsNullOrWhiteSpace(blk.RoomLabel))
                {
                    contentStack.Children.Add(new TextBlock
                    {
                        Text = blk.RoomLabel,
                        FontSize = 9.5,
                        Foreground = textFg,
                        Opacity = 0.78,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    });
                }

                if (heightPx >= 106 && !string.IsNullOrWhiteSpace(blk.Instructor) && !string.Equals(blk.Instructor, "TBA", StringComparison.OrdinalIgnoreCase))
                {
                    contentStack.Children.Add(new TextBlock
                    {
                        Text = blk.Instructor,
                        FontSize = 9.5,
                        Foreground = textFg,
                        Opacity = 0.68,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    });
                }

                Grid.SetColumn(contentStack, 1);
                innerGrid.Children.Add(contentStack);
                blockBorder.Child = innerGrid;

                var tooltipText = $"{blk.SubjectCode} ({blk.Section}) · {blk.SubjectTitle}\n"
                    + $"{blk.Day} {blk.TimeLabel}"
                    + (string.IsNullOrWhiteSpace(blk.RoomLabel) ? "" : $" · {blk.RoomLabel}")
                    + (string.IsNullOrWhiteSpace(blk.Instructor) ? "" : $"\nInstructor: {blk.Instructor}")
                    + (!blk.ChecksConflicts ? "\nExempt from time-conflict checks" : "")
                    + (blk.HasConflict ? "\n⚠ Schedule clash detected" : "");
                ToolTipService.SetToolTip(blockBorder, tooltipText);

                var capturedKey = blk.SubjectKey;
                blockBorder.PointerEntered += (_, _) =>
                {
                    SetHighlightedSubject(capturedKey);
                    SubjectHovered?.Invoke(capturedKey);
                };
                blockBorder.PointerExited += (_, _) =>
                {
                    SetHighlightedSubject(null);
                    SubjectHovered?.Invoke(null);
                };
                blockBorder.Tapped += (_, _) => SubjectClicked?.Invoke(capturedKey);

                _renderedBlocks.Add((blk.SubjectKey, blockBorder, blk.HasConflict, blockBorderBrush));

                if (blk.LaneCount <= 1)
                {
                    blockBorder.Margin = new Thickness(2, topPx + 1, 2, 0);
                    dayCanvasGrid.Children.Add(blockBorder);
                }
                else
                {
                    var laneHost = new Grid
                    {
                        VerticalAlignment = VerticalAlignment.Top,
                        Margin = new Thickness(0, topPx + 1, 0, 0),
                    };
                    for (var l = 0; l < blk.LaneCount; l++)
                    {
                        laneHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    }
                    blockBorder.Margin = new Thickness(2, 0, 2, 0);
                    Grid.SetColumn(blockBorder, blk.Lane);
                    laneHost.Children.Add(blockBorder);
                    dayCanvasGrid.Children.Add(laneHost);
                }
            }

            dayColBorder.Child = dayCanvasGrid;
            Grid.SetColumn(dayColBorder, colIndex);
            MatrixBodyGrid.Children.Add(dayColBorder);
        }

        ApplyHighlightState();
    }

    private void ApplyHighlightState()
    {
        foreach (var (key, border, hasConflict, normalBorder) in _renderedBlocks)
        {
            if (string.IsNullOrEmpty(_highlightedSubjectKey))
            {
                border.Opacity = 1.0;
                border.BorderThickness = new Thickness(1);
                border.BorderBrush = normalBorder;
                continue;
            }

            var isMatch = string.Equals(key, _highlightedSubjectKey, StringComparison.OrdinalIgnoreCase);
            border.Opacity = isMatch ? 1.0 : 0.36;
            border.BorderThickness = new Thickness(isMatch ? 2 : 1);
            border.BorderBrush = isMatch
                ? BrushOf(hasConflict ? "KoDangerBrush" : "KoBrandAccentBrush")
                : normalBorder;
        }
    }
}
