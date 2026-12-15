using System.Globalization;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Pages;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Theming;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace KoAkademyDesktop.Views.Students;

/// <summary>
/// Transparent, auditable GWA calculation breakdown dialog showing exact numerator/divisor math,
/// every included subject with Grade × Units contribution, every excluded subject with exact
/// configured school Grading Policy reasons (e.g., NSTP keyword exemption — not hardcoded), and
/// direct navigation to Desktop Settings → Grading &amp; Release Policy.
/// </summary>
internal static class GwaBreakdownDialog
{
    public static async Task ShowAsync(
        XamlRoot xamlRoot,
        ElementTheme theme,
        FrameworkElement brushSource,
        string title,
        IEnumerable<StudentChecklistSubjectDto> subjects,
        GradingPolicyConfigDto? gradingConfig,
        bool canConfigurePolicy = true)
    {
        var breakdown = StudentManagementService.ComputeChecklistBreakdown(subjects, gradingConfig);
        Brush BrushOf(string key) => ThemeBrushHelper.GetBrush(brushSource, key);
        var mono = new FontFamily("Cascadia Mono, Consolas");
        var isUnweighted = string.Equals(breakdown.Formula, "unweighted", StringComparison.OrdinalIgnoreCase);

        var root = new StackPanel
        {
            Spacing = 14,
            Width = 720,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(0, 0, 12, 0),
        };

        // 1. Live Equation Summary Banner
        var equationCard = new Border
        {
            Padding = new Thickness(14, 12, 14, 12),
            CornerRadius = new CornerRadius(8),
            Background = BrushOf("KoSurfaceSubtleBrush"),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
        };
        var eqStack = new StackPanel { Spacing = 8 };

        var eqHeader = new Grid { ColumnSpacing = 12 };
        eqHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        eqHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var formulaStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        formulaStack.Children.Add(new TextBlock
        {
            Text = breakdown.FormulaLabel.ToUpperInvariant(),
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
        });
        formulaStack.Children.Add(new TextBlock
        {
            Text = $"{breakdown.FormulaExpression} · {breakdown.PolicyName}{(breakdown.PolicyVersion.HasValue ? $" (v{breakdown.PolicyVersion.Value})" : string.Empty)}",
            FontSize = 12,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
        });
        eqHeader.Children.Add(formulaStack);

        var gwaValueText = FormatGwa(breakdown.Summary.Gwa, breakdown.Summary.DecimalPlaces);
        var gwaBrush = breakdown.Summary.Gwa.HasValue
            ? (StudentManagementService.IsPassingGrade(breakdown.Summary.Gwa.Value.ToString(CultureInfo.InvariantCulture), gradingConfig)
                ? BrushOf("KoSuccessBrush")
                : BrushOf("KoDangerBrush"))
            : BrushOf("TextFillColorSecondaryBrush");

        var gwaRight = new StackPanel { HorizontalAlignment = HorizontalAlignment.Right };
        gwaRight.Children.Add(new TextBlock
        {
            Text = "COMPUTED GWA",
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Right,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
        });
        gwaRight.Children.Add(new TextBlock
        {
            Text = gwaValueText,
            FontSize = 22,
            FontWeight = FontWeights.Bold,
            FontFamily = mono,
            HorizontalAlignment = HorizontalAlignment.Right,
            Foreground = gwaBrush,
        });
        Grid.SetColumn(gwaRight, 1);
        eqHeader.Children.Add(gwaRight);
        eqStack.Children.Add(eqHeader);

        // Real-number equation box
        var mathBox = new Border
        {
            Padding = new Thickness(11, 8, 11, 8),
            CornerRadius = new CornerRadius(6),
            Background = BrushOf("KoSurfaceCardBrush"),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
        };
        mathBox.Child = new TextBlock
        {
            Text = breakdown.RawGwa.HasValue
                ? $"{breakdown.WeightedSum:0.####} \u00F7 {breakdown.DivisorLabel} = {breakdown.RawGwa.Value:0.0000} \u2192 {gwaValueText} ({breakdown.Summary.DecimalPlaces} decimal{(breakdown.Summary.DecimalPlaces == 1 ? "" : "s")})"
                : "No GWA-eligible subjects have a recorded numeric grade in this scope yet.",
            FontSize = 12,
            FontFamily = breakdown.RawGwa.HasValue ? mono : null,
            FontWeight = breakdown.RawGwa.HasValue ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = breakdown.RawGwa.HasValue ? BrushOf("TextFillColorPrimaryBrush") : BrushOf("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
        };
        eqStack.Children.Add(mathBox);

        // Configured keyword exemption transparency callout (e.g., NSTP)
        if (breakdown.ExcludedKeywords.Count > 0)
        {
            var kwList = string.Join(", ", breakdown.ExcludedKeywords.Select(k => $"\"{k}\""));
            var kwBanner = new Border
            {
                Padding = new Thickness(10, 8, 10, 8),
                CornerRadius = new CornerRadius(6),
                Background = BrushOf("KoWarningSoftBrush"),
                BorderBrush = BrushOf("KoWarningBrush"),
                BorderThickness = new Thickness(1),
            };
            var kwRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            kwRow.Children.Add(new FontIcon
            {
                Glyph = "\uE946",
                FontSize = 13,
                Foreground = BrushOf("KoWarningBrush"),
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 2, 0, 0),
            });
            kwRow.Children.Add(new TextBlock
            {
                Text = $"Subjects matching {kwList} are excluded by your school's Grading Policy configuration (configurable in Settings \u2192 Grading & Release — NOT hardcoded).",
                FontSize = 11.5,
                Foreground = BrushOf("TextFillColorPrimaryBrush"),
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 500,
            });
            kwBanner.Child = kwRow;
            eqStack.Children.Add(kwBanner);
        }

        equationCard.Child = eqStack;
        root.Children.Add(equationCard);

        // 2. Included Subjects Table
        var totalIncludedUnits = breakdown.IncludedRows.Sum(r => r.Units);
        var incSection = new StackPanel { Spacing = 6 };
        var incHdr = new Grid();
        incHdr.Children.Add(new TextBlock
        {
            Text = $"Included in GWA ({breakdown.IncludedRows.Count})",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
        });
        incHdr.Children.Add(new TextBlock
        {
            Text = $"{totalIncludedUnits:0.##} unit{(Math.Abs(totalIncludedUnits - 1.0) < 0.001 ? "" : "s")} counted",
            FontSize = 11.5,
            HorizontalAlignment = HorizontalAlignment.Right,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
        });
        incSection.Children.Add(incHdr);

        if (breakdown.IncludedRows.Count > 0)
        {
            var tableBorder = new Border
            {
                CornerRadius = new CornerRadius(7),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1),
                Background = BrushOf("KoSurfaceCardBrush"),
            };
            var tableStack = new StackPanel { Spacing = 0 };

            // Header row
            var headerRow = BuildIncludedRowGrid();
            AddCell(headerRow, 0, "Code", isHeader: true);
            AddCell(headerRow, 1, "Subject", isHeader: true);
            AddCell(headerRow, 2, "Units", isHeader: true, align: HorizontalAlignment.Right);
            AddCell(headerRow, 3, "Grade Used", isHeader: true, align: HorizontalAlignment.Right);
            AddCell(headerRow, 4, isUnweighted ? "Points" : "Grade \u00D7 Units", isHeader: true, align: HorizontalAlignment.Right);
            tableStack.Children.Add(new Border
            {
                Padding = new Thickness(10, 7, 10, 7),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(0, 0, 0, 1),
                CornerRadius = new CornerRadius(6, 6, 0, 0),
                Child = headerRow,
            });

            foreach (var row in breakdown.IncludedRows)
            {
                var g = BuildIncludedRowGrid();
                var codeTb = new TextBlock { Text = row.Code, FontSize = 11.5, FontFamily = mono, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(codeTb, 0);
                g.Children.Add(codeTb);

                var subjStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
                subjStack.Children.Add(new TextBlock { Text = row.Title, FontSize = 11.5, TextWrapping = TextWrapping.Wrap });
                if (!string.IsNullOrWhiteSpace(row.ScoreNote))
                {
                    subjStack.Children.Add(new TextBlock { Text = row.ScoreNote, FontSize = 10.5, Foreground = BrushOf("TextFillColorSecondaryBrush") });
                }
                Grid.SetColumn(subjStack, 1);
                g.Children.Add(subjStack);

                var uTb = new TextBlock { Text = $"{row.Units:0.##}", FontSize = 11.5, FontFamily = mono, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(uTb, 2);
                g.Children.Add(uTb);

                var scoreText = row.EffectiveScore.HasValue ? $"{row.EffectiveScore.Value:0.##}" : "—";
                if (!string.IsNullOrWhiteSpace(row.RawGrade) && !string.Equals(row.RawGrade, scoreText, StringComparison.OrdinalIgnoreCase))
                {
                    scoreText = $"{scoreText} ({row.RawGrade})";
                }
                var gradeTb = new TextBlock { Text = scoreText, FontSize = 11.5, FontFamily = mono, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(gradeTb, 3);
                g.Children.Add(gradeTb);

                var ptsTb = new TextBlock
                {
                    Text = row.Contribution.HasValue ? $"{row.Contribution.Value:0.##}" : "—",
                    FontSize = 11.5,
                    FontFamily = mono,
                    FontWeight = FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(ptsTb, 4);
                g.Children.Add(ptsTb);

                tableStack.Children.Add(new Border
                {
                    Padding = new Thickness(10, 6, 10, 6),
                    BorderBrush = BrushOf("KoHairlineBorderBrush"),
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Child = g,
                });
            }

            // Footer total row
            var foot = BuildIncludedRowGrid();
            var totLabel = new TextBlock
            {
                Text = $"Total ({breakdown.IncludedRows.Count} subject{(breakdown.IncludedRows.Count == 1 ? "" : "s")})",
                FontSize = 11.5,
                FontWeight = FontWeights.Bold,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(totLabel, 0);
            Grid.SetColumnSpan(totLabel, 2);
            foot.Children.Add(totLabel);

            var totUnitsTb = new TextBlock { Text = $"{totalIncludedUnits:0.##}", FontSize = 11.5, FontFamily = mono, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(totUnitsTb, 2);
            foot.Children.Add(totUnitsTb);

            var divHintTb = new TextBlock { Text = $"\u00F7 {breakdown.Divisor:0.##}", FontSize = 11, Foreground = BrushOf("TextFillColorSecondaryBrush"), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(divHintTb, 3);
            foot.Children.Add(divHintTb);

            var totPtsTb = new TextBlock { Text = $"{breakdown.WeightedSum:0.##}", FontSize = 11.5, FontFamily = mono, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(totPtsTb, 4);
            foot.Children.Add(totPtsTb);

            tableStack.Children.Add(new Border
            {
                Padding = new Thickness(10, 7, 10, 7),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                CornerRadius = new CornerRadius(0, 0, 6, 6),
                Child = foot,
            });

            tableBorder.Child = tableStack;
            incSection.Children.Add(tableBorder);
        }
        else
        {
            incSection.Children.Add(new TextBlock
            {
                Text = "No subjects have contributed to this GWA yet.",
                FontSize = 12,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });
        }
        root.Children.Add(incSection);

        // 3. Excluded Subjects (Policy Exemptions & Grade Statuses)
        var allExcluded = breakdown.ExcludedPolicyRows.Concat(breakdown.ExcludedStatusRows).ToList();
        if (allExcluded.Count > 0)
        {
            var exclSection = new StackPanel { Spacing = 6 };
            exclSection.Children.Add(new TextBlock
            {
                Text = $"Excluded from GWA ({allExcluded.Count})",
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
            });

            var exclBox = new Border
            {
                CornerRadius = new CornerRadius(7),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1),
                Background = BrushOf("KoSurfaceCardBrush"),
            };
            var exclStack = new StackPanel { Spacing = 0 };
            for (var i = 0; i < allExcluded.Count; i++)
            {
                var row = allExcluded[i];
                var isPolicy = row.Category == "excluded_policy";
                var rowGrid = new Grid { ColumnSpacing = 10 };
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var left = new StackPanel { Spacing = 2 };
                var titleLine = $"{row.Code} — {row.Title} ({row.Units:0.##}u)";
                if (!string.IsNullOrWhiteSpace(row.RawGrade))
                {
                    titleLine += $" · Grade: {row.RawGrade}";
                }
                left.Children.Add(new TextBlock { Text = titleLine, FontSize = 12, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
                left.Children.Add(new TextBlock { Text = row.Reason, FontSize = 11, Foreground = BrushOf("TextFillColorSecondaryBrush"), TextWrapping = TextWrapping.Wrap });
                rowGrid.Children.Add(left);

                var pill = new Border
                {
                    Padding = new Thickness(7, 2, 7, 3),
                    CornerRadius = new CornerRadius(5),
                    VerticalAlignment = VerticalAlignment.Top,
                    Background = isPolicy ? BrushOf("KoWarningSoftBrush") : BrushOf("KoSurfaceSubtleBrush"),
                    BorderBrush = isPolicy ? BrushOf("KoWarningBrush") : BrushOf("KoHairlineBorderBrush"),
                    BorderThickness = new Thickness(1),
                    Child = new TextBlock
                    {
                        Text = row.BadgeLabel,
                        FontSize = 10.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = isPolicy ? BrushOf("KoWarningBrush") : BrushOf("TextFillColorSecondaryBrush"),
                    },
                };
                Grid.SetColumn(pill, 1);
                rowGrid.Children.Add(pill);

                exclStack.Children.Add(new Border
                {
                    Padding = new Thickness(11, 8, 11, 8),
                    BorderBrush = BrushOf("KoHairlineBorderBrush"),
                    BorderThickness = i < allExcluded.Count - 1 ? new Thickness(0, 0, 0, 1) : new Thickness(0),
                    Child = rowGrid,
                });
            }
            exclBox.Child = exclStack;
            exclSection.Children.Add(exclBox);
            root.Children.Add(exclSection);
        }

        // 4. Pending / Ungraded Subjects (collapsible expander)
        if (breakdown.PendingRows.Count > 0)
        {
            var pendingList = new StackPanel { Spacing = 4 };
            foreach (var row in breakdown.PendingRows)
            {
                pendingList.Children.Add(new TextBlock
                {
                    Text = $"{row.Code} — {row.Title} ({row.Units:0.##}u) · {row.BadgeLabel}",
                    FontSize = 11.5,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    TextWrapping = TextWrapping.Wrap,
                });
            }
            root.Children.Add(new Expander
            {
                Header = $"Not yet graded / pending ({breakdown.PendingRows.Count})",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = pendingList,
            });
        }

        // 5. Active School Grading Policy Rules
        var rulesSection = new StackPanel { Spacing = 6 };
        rulesSection.Children.Add(new TextBlock
        {
            Text = "ACTIVE SCHOOL GRADING POLICY RULES",
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
        });

        var rulesGrid = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        rulesGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rulesGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var rowCount = (breakdown.ActiveRules.Count + 1) / 2;
        for (var r = 0; r < rowCount; r++)
        {
            rulesGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        for (var i = 0; i < breakdown.ActiveRules.Count; i++)
        {
            var rule = breakdown.ActiveRules[i];
            var cell = new Border
            {
                Padding = new Thickness(10, 7, 10, 7),
                CornerRadius = new CornerRadius(6),
                Background = rule.IsHighlight ? BrushOf("KoWarningSoftBrush") : BrushOf("KoSurfaceSubtleBrush"),
                BorderBrush = rule.IsHighlight ? BrushOf("KoWarningBrush") : BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1),
                Child = new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        new TextBlock { Text = rule.Label, FontSize = 10.5, Foreground = BrushOf("TextFillColorSecondaryBrush") },
                        new TextBlock
                        {
                            Text = rule.Value,
                            FontSize = 11.5,
                            FontWeight = FontWeights.SemiBold,
                            Foreground = rule.IsHighlight ? BrushOf("KoWarningBrush") : BrushOf("TextFillColorPrimaryBrush"),
                            TextWrapping = TextWrapping.Wrap,
                        },
                    },
                },
            };
            Grid.SetRow(cell, i / 2);
            Grid.SetColumn(cell, i % 2);
            rulesGrid.Children.Add(cell);
        }
        rulesSection.Children.Add(rulesGrid);
        root.Children.Add(rulesSection);

        var dialog = new ContentDialog
        {
            Title = $"{title} — Calculation Breakdown",
            Content = new ScrollViewer
            {
                Content = root,
                MaxHeight = 560,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            },
            PrimaryButtonText = canConfigurePolicy ? "Configure Grading Policy" : string.Empty,
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = xamlRoot,
            RequestedTheme = theme,
        };
        dialog.Resources["ContentDialogMinWidth"] = 780d;
        dialog.Resources["ContentDialogMaxWidth"] = 840d;

        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary && canConfigurePolicy)
        {
            App.MainWindowInstance?.OpenPageInTab(
                "settings",
                typeof(SettingsPage),
                "grading",
                "Grading & Release Policy",
                "\uE713",
                forceNewTab: false);
        }

        Grid BuildIncludedRowGrid()
        {
            var g = new Grid { ColumnSpacing = 8 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(82) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
            return g;
        }

        void AddCell(Grid g, int col, string text, bool isHeader = false, HorizontalAlignment align = HorizontalAlignment.Left)
        {
            var tb = new TextBlock
            {
                Text = text,
                FontSize = isHeader ? 10.5 : 11.5,
                FontWeight = isHeader ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = isHeader ? BrushOf("TextFillColorSecondaryBrush") : BrushOf("TextFillColorPrimaryBrush"),
                HorizontalAlignment = align,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(tb, col);
            g.Children.Add(tb);
        }
    }

    private static string FormatGwa(double? gwa, int decimalPlaces)
    {
        if (!gwa.HasValue) return "—";
        var places = Math.Clamp(decimalPlaces, 0, 6);
        var format = places == 0 ? "0" : $"0.{new string('0', places)}";
        return gwa.Value.ToString(format, CultureInfo.InvariantCulture);
    }
}
