using System.Globalization;
using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Views.Common.Charts;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;
using Windows.UI.Text;

namespace KoAkademyDesktop.Views.Dashboards;

public sealed partial class AdminOverviewPage
{
    private bool _itAutoRefreshEnabled = true;
    private CancellationTokenSource? _itAutoRefreshCts;
    private string _itTrafficViewMode = "stacked"; // "stacked" | "curve"
    private string _itPlatformSeriesFilter = "all"; // "all" | "web" | "mobile" | "desktop"
    private string _itRosterPlatformFilter = "all"; // "all" | "desktop" | "mobile" | "web"
    private string _itRosterSearchQuery = string.Empty;
    private string _itAuditSeverityFilter = "all"; // "all" | "danger" | "warning" | "info"

    private StackPanel? _itRosterListHost;
    private TextBlock? _itRosterCountHint;
    private StackPanel? _itAuditListHost;
    private KoStackedPlatformChartControl? _itStackedChart;
    private TextBlock? _itTrafficSummaryText;
    private readonly Dictionary<string, (Button Button, TextBlock Label)> _itSeriesChips = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (Button Button, TextBlock Label)> _itRosterChips = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (Button Button, TextBlock Label)> _itAuditChips = new(StringComparer.OrdinalIgnoreCase);

    private bool IsItMonitorDeskActive =>
        string.Equals(_activeDeskId, "it-admin", StringComparison.OrdinalIgnoreCase);

    private void StartItAutoRefreshIfNeeded()
    {
        StopItAutoRefresh();
        if (!_isLoaded || !IsItMonitorDeskActive || !_itAutoRefreshEnabled || _session.IsDemoPreview)
        {
            return;
        }

        _itAutoRefreshCts = new CancellationTokenSource();
        var ct = _itAutoRefreshCts.Token;
        _ = RunItAutoRefreshLoopAsync(ct);
    }

    private void StopItAutoRefresh()
    {
        try
        {
            _itAutoRefreshCts?.Cancel();
            _itAutoRefreshCts?.Dispose();
        }
        catch
        {
        }
        finally
        {
            _itAutoRefreshCts = null;
        }
    }

    private async Task RunItAutoRefreshLoopAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (!_isLoaded || !IsItMonitorDeskActive || !_itAutoRefreshEnabled || _session.ConnectionState == ConnectionState.Offline)
                {
                    continue;
                }

                var monRes = await _dashboardService.GetMonitoringOverviewAsync(ct);
                if (ct.IsCancellationRequested || !_isLoaded || !IsItMonitorDeskActive)
                {
                    continue;
                }

                if (monRes.IsSuccess && monRes.Data is not null)
                {
                    _activeEcosystemHealth = monRes.Data;
                    if (_activeDeskPayload is not null)
                    {
                        _activeDeskPayload = _activeDeskPayload with { EcosystemHealth = monRes.Data };
                    }

                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_isLoaded && IsItMonitorDeskActive)
                        {
                            RenderItMonitorWorkspace(_activeDeskPayload);
                            SetLoadingStatus(false);
                        }
                    });
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private void RenderItMonitorWorkspace(DeskPayloadDto? payload)
    {
        ItMonitorWorkspaceHost.Children.Clear();
        _itRosterListHost = null;
        _itRosterCountHint = null;
        _itAuditListHost = null;
        _itStackedChart = null;
        _itTrafficSummaryText = null;
        _itSeriesChips.Clear();
        _itRosterChips.Clear();
        _itAuditChips.Clear();

        var health = _activeEcosystemHealth ?? payload?.EcosystemHealth;
        if (health is null)
        {
            ItMonitorWorkspaceHost.Children.Add(BuildEmptyStateCard("IT & OPERATIONS TELEMETRY", "Collecting live server and client fleet telemetry…"));
            return;
        }

        // Layer 1: Live NOC Posture & Infrastructure Runtime Telemetry Strip
        ItMonitorWorkspaceHost.Children.Add(BuildItNocStatusStrip(health));

        // Layer 2: 5-Tile NOC Vital Telemetry Strip (distinct instrument cards with left semantic rails)
        ItMonitorWorkspaceHost.Children.Add(BuildItVitalInstrumentsStrip(health));

        // Layer 3: Asymmetric Operations Canvas (1.6* Left Telemetry + 1* Right Diagnostics Rail)
        var mainGrid = new Grid { ColumnSpacing = 14 };
        mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.6, GridUnitType.Star) });
        mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });

        var leftCol = new StackPanel { Spacing = 14 };
        var rightCol = new StackPanel { Spacing = 14 };

        // Left 1: Multi-Platform Traffic & Adoption Studio (Stacked Web/Mobile/Desktop 7D + Curve toggle)
        leftCol.Children.Add(BuildItPlatformTrafficStudioCard(health, payload));

        // Left 2: Live Online Users Console (Interactive Platform Filter + Search + Per-User Version Badges)
        leftCol.Children.Add(BuildItLiveOnlineRosterCard(health));

        // Left 3: Live Security & Audit Event Stream (Severity Filter Pills)
        leftCol.Children.Add(BuildItFilteredAuditStreamCard(health));

        // Right 1: Client Fleet & Release Matrix (Desktop / Mobile / Web Version Distribution)
        rightCol.Children.Add(BuildItClientFleetMatrixCard(health));

        // Right 2: Dual Ring Diagnostics (Disk Storage GB + MFA Coverage %) & Queue/Failed Jobs Inspector
        rightCol.Children.Add(BuildItInfrastructureAndQueueCard(health));

        // Right 3: Observability Console Launchpad
        if (health.ObservabilityTools is { Count: > 0 })
        {
            rightCol.Children.Add(BuildObservabilityToolsCard(health.ObservabilityTools));
        }

        // Right 4: Portal Feature Flags & IT Action Queues
        if (health.FeatureToggles is { Count: > 0 })
        {
            rightCol.Children.Add(BuildFeatureFlagsCard(health.FeatureToggles));
        }
        if (payload?.Queues is { Count: > 0 } itQueues)
        {
            rightCol.Children.Add(BuildItActionQueuesCard(itQueues));
        }

        Grid.SetColumn(leftCol, 0);
        Grid.SetColumn(rightCol, 1);
        mainGrid.Children.Add(leftCol);
        mainGrid.Children.Add(rightCol);
        ItMonitorWorkspaceHost.Children.Add(mainGrid);
    }

    // -------------------------------------------------------------------------
    // Layer 1: NOC Status & Runtime Stack Strip
    // -------------------------------------------------------------------------
    private Border BuildItNocStatusStrip(DashboardEcosystemHealthDto health)
    {
        var maintenanceOn = health.FeatureToggles?.Any(f =>
            f.Key.Contains("maintenance", StringComparison.OrdinalIgnoreCase) && f.Enabled) == true;
        var hasFailedJobs = health.FailedJobs > 0;
        var diskPressure = health.DiskUsedPercent >= 85;

        var (statusTitle, statusTone, accentKey, softBgKey) = maintenanceOn
            ? ("Maintenance Mode Active", "warning", "KoWarningBrush", "KoWarningSoftBrush")
            : hasFailedJobs
                ? ($"Queue Degraded · {health.FailedJobs:N0} Failed {(health.FailedJobs == 1 ? "Job" : "Jobs")}", "danger", "KoDangerBrush", "KoDangerSoftBrush")
                : diskPressure
                    ? ($"Storage Pressure · {health.DiskUsedPercent:F0}% Disk Used", "warning", "KoWarningBrush", "KoWarningSoftBrush")
                    : ("All Systems Operational", "success", "KoSuccessBrush", "KoSuccessSoftBrush");

        var card = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = BrushOf("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(0),
        };

        var outer = new Grid();
        outer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
        outer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var rail = new Border
        {
            Background = BrushOf(accentKey),
            CornerRadius = new CornerRadius(10, 0, 0, 10),
        };
        Grid.SetColumn(rail, 0);
        outer.Children.Add(rail);

        var body = new StackPanel { Spacing = 10, Padding = new Thickness(16, 12, 16, 12) };

        // Top row: System status + Auto-refresh toggle
        var topRow = new Grid { ColumnSpacing = 12 };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftCluster = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        var statusBadge = new Border
        {
            Padding = new Thickness(9, 4, 10, 4),
            CornerRadius = new CornerRadius(12),
            Background = BrushOf(softBgKey),
            BorderBrush = BrushOf(accentKey),
            BorderThickness = new Thickness(1),
        };
        var badgeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        badgeRow.Children.Add(new Ellipse { Width = 7, Height = 7, Fill = BrushOf(accentKey), VerticalAlignment = VerticalAlignment.Center });
        badgeRow.Children.Add(new TextBlock
        {
            Text = statusTitle,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushOf(accentKey),
            VerticalAlignment = VerticalAlignment.Center,
        });
        statusBadge.Child = badgeRow;
        leftCluster.Children.Add(statusBadge);

        var syncedLabel = FormatItSyncTime(health.Runtime?.RefreshedAt);
        var envName = string.IsNullOrWhiteSpace(health.Runtime?.Environment) ? "live" : health.Runtime!.Environment!;
        var windowMin = health.OnlineWindowMinutes > 0 ? health.OnlineWindowMinutes : 15;
        leftCluster.Children.Add(new TextBlock
        {
            Text = $"ENV: {envName.ToUpperInvariant()} · {windowMin}m presence window · Telemetry {syncedLabel}",
            FontSize = 11.5,
            FontFamily = MonoFont,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        Grid.SetColumn(leftCluster, 0);
        topRow.Children.Add(leftCluster);

        var rightControls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        var liveToggle = new ToggleSwitch
        {
            IsOn = _itAutoRefreshEnabled,
            OnContent = "Live 30s",
            OffContent = "Paused",
            MinWidth = 0,
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
        };
        liveToggle.Toggled += (_, _) =>
        {
            _itAutoRefreshEnabled = liveToggle.IsOn;
            if (_itAutoRefreshEnabled)
            {
                StartItAutoRefreshIfNeeded();
            }
            else
            {
                StopItAutoRefresh();
            }
        };
        ToolTipService.SetToolTip(liveToggle, "Automatically refresh live server & online fleet telemetry every 30 seconds");
        rightControls.Children.Add(liveToggle);

        Grid.SetColumn(rightControls, 1);
        topRow.Children.Add(rightControls);
        body.Children.Add(topRow);

        // Bottom row: Runtime Stack Telemetry Chips
        var rt = health.Runtime;
        if (rt is not null)
        {
            var stackChips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            void AddRuntimeChip(string label, string? value)
            {
                if (string.IsNullOrWhiteSpace(value)) return;
                var chip = new Border
                {
                    Padding = new Thickness(8, 3, 8, 3),
                    CornerRadius = new CornerRadius(5),
                    Background = BrushOf("KoSurfaceSubtleBrush"),
                    BorderBrush = BrushOf("KoHairlineBorderBrush"),
                    BorderThickness = new Thickness(1),
                };
                var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
                sp.Children.Add(new TextBlock
                {
                    Text = label,
                    FontSize = 10.5,
                    Foreground = BrushOf("TextFillColorTertiaryBrush"),
                    FontWeight = FontWeights.SemiBold,
                });
                sp.Children.Add(new TextBlock
                {
                    Text = value,
                    FontSize = 10.5,
                    FontFamily = MonoFont,
                    Foreground = BrushOf("TextFillColorPrimaryBrush"),
                });
                chip.Child = sp;
                stackChips.Children.Add(chip);
            }

            AddRuntimeChip("PHP", rt.PhpVersion);
            AddRuntimeChip("LARAVEL", rt.LaravelVersion);
            AddRuntimeChip("DB", rt.DbDriver);
            AddRuntimeChip("CACHE", rt.CacheDriver);
            AddRuntimeChip("QUEUE", rt.QueueDriver);
            AddRuntimeChip("SESSION", rt.SessionDriver);
            AddRuntimeChip("WS", rt.BroadcastDriver);
            if (rt.MemoryMb > 0)
            {
                AddRuntimeChip("MEM", $"{rt.MemoryMb} MB");
            }

            if (stackChips.Children.Count > 0)
            {
                var scroller = new ScrollViewer
                {
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                    HorizontalScrollMode = ScrollMode.Auto,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    VerticalScrollMode = ScrollMode.Disabled,
                    Content = stackChips,
                };
                body.Children.Add(scroller);
            }
        }

        Grid.SetColumn(body, 1);
        outer.Children.Add(body);
        card.Child = outer;
        _ = statusTone;
        return card;
    }

    // -------------------------------------------------------------------------
    // Layer 2: 5-Tile NOC Vital Telemetry Instruments
    // -------------------------------------------------------------------------
    private Grid BuildItVitalInstrumentsStrip(DashboardEcosystemHealthDto health)
    {
        var grid = new Grid { ColumnSpacing = 10 };
        for (var i = 0; i < 5; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        // 1. Live Sessions (Web / Mobile / Desktop)
        var sessionsFooter = new StackPanel { Spacing = 4 };
        var clientSplitRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        clientSplitRow.Children.Add(BuildMiniColorDotCount("W", health.OnlineWeb, KoPlatformColors.GetBrush(this, "web")));
        clientSplitRow.Children.Add(BuildMiniColorDotCount("M", health.OnlineMobile, KoPlatformColors.GetBrush(this, "mobile")));
        clientSplitRow.Children.Add(BuildMiniColorDotCount("D", health.OnlineDesktop, KoPlatformColors.GetBrush(this, "desktop")));
        sessionsFooter.Children.Add(clientSplitRow);
        sessionsFooter.Children.Add(new TextBlock
        {
            Text = $"{health.OnlineStudents} stu · {health.OnlineFaculty} fac · {health.OnlineAdmins} adm" +
                   (health.OnlineBoth > 0 ? $" · {health.OnlineBoth} multi" : string.Empty),
            FontSize = 10.5,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        var t0 = BuildItInstrumentCard(
            "LIVE SESSIONS",
            health.OnlineTotal.ToString("N0", CultureInfo.InvariantCulture),
            "online now",
            BrushOf("KoSuccessBrush"),
            sessionsFooter);

        // 2. Client Fleet Adoption (7D)
        var usage = health.PlatformUsage7d ?? [];
        var topPlatform = usage.OrderByDescending(u => u.Count).FirstOrDefault();
        var total7d = usage.Sum(u => u.Count);
        var fleetHeadline = topPlatform is { Count: > 0 }
            ? $"{topPlatform.Platform} {topPlatform.Percent:F0}%"
            : "No traffic";
        var fleetFooter = new StackPanel { Spacing = 5 };
        fleetFooter.Children.Add(BuildInlineThreePlatformBar(
            usage.FirstOrDefault(u => u.Platform.Contains("Web", StringComparison.OrdinalIgnoreCase))?.Count ?? 0,
            usage.FirstOrDefault(u => u.Platform.Contains("Mobile", StringComparison.OrdinalIgnoreCase))?.Count ?? 0,
            usage.FirstOrDefault(u => u.Platform.Contains("Desktop", StringComparison.OrdinalIgnoreCase))?.Count ?? 0));
        fleetFooter.Children.Add(new TextBlock
        {
            Text = total7d > 0 ? $"{total7d:N0} active platform sessions (7d)" : "Awaiting 7-day telemetry",
            FontSize = 10.5,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        var t1 = BuildItInstrumentCard(
            "LEADING CLIENT (7D)",
            fleetHeadline,
            null,
            KoPlatformColors.GetBrush(this, "desktop"),
            fleetFooter);

        // 3. Queue Pipeline
        var qRailKey = health.FailedJobs > 0 ? "KoDangerBrush" : (health.PendingJobs > 25 ? "KoWarningBrush" : "KoSuccessBrush");
        var qHeadline = health.FailedJobs > 0
            ? $"{health.FailedJobs:N0} Failed"
            : (health.PendingJobs > 25 ? $"{health.PendingJobs:N0} Queued" : "Healthy");
        var qFooter = new StackPanel { Spacing = 2 };
        qFooter.Children.Add(new TextBlock
        {
            Text = $"{health.PendingJobs:N0} pending · {health.FailedJobs:N0} failed",
            FontSize = 11,
            FontFamily = MonoFont,
            Foreground = BrushOf(health.FailedJobs > 0 ? "KoDangerBrush" : "TextFillColorSecondaryBrush"),
        });
        qFooter.Children.Add(new TextBlock
        {
            Text = $"Driver: {(health.Runtime?.QueueDriver ?? "sync").ToUpperInvariant()}",
            FontSize = 10.5,
            Foreground = BrushOf("TextFillColorTertiaryBrush"),
        });
        var t2 = BuildItInstrumentCard("QUEUE PIPELINE", qHeadline, null, BrushOf(qRailKey), qFooter);

        // 4. Storage Footprint
        var diskRailKey = health.DiskUsedPercent >= 85 ? "KoDangerBrush" : (health.DiskUsedPercent >= 70 ? "KoWarningBrush" : "KoBrandAccentBrush");
        var diskFooter = new StackPanel { Spacing = 5 };
        diskFooter.Children.Add(BuildThinMeterBar(health.DiskUsedPercent, BrushOf(diskRailKey)));
        var rt = health.Runtime;
        diskFooter.Children.Add(new TextBlock
        {
            Text = rt is { DiskTotalGb: > 0 }
                ? $"{rt.DiskUsedGb:0.#} / {rt.DiskTotalGb:0.#} GB · {rt.DiskFreeGb:0.#} GB free"
                : "Primary storage volume",
            FontSize = 10.5,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        var t3 = BuildItInstrumentCard(
            "DISK STORAGE",
            $"{health.DiskUsedPercent:F1}%",
            "used",
            BrushOf(diskRailKey),
            diskFooter);

        // 5. Security Posture (MFA + Tokens) when reported, else Support & Ops Tickets
        var sec = health.SecurityPosture;
        Border t4;
        if (sec is not null)
        {
            var mfaPct = sec.MfaAdoptionPercent;
            var secRailKey = mfaPct >= 70 ? "KoSuccessBrush" : (mfaPct >= 40 ? "KoWarningBrush" : "KoDangerBrush");
            var secFooter = new StackPanel { Spacing = 5 };
            secFooter.Children.Add(BuildThinMeterBar(mfaPct, BrushOf(secRailKey)));
            secFooter.Children.Add(new TextBlock
            {
                Text = $"{sec.ActiveTokensCount:N0} active tokens · {health.OpenTicketsCount:N0} tickets",
                FontSize = 10.5,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            t4 = BuildItInstrumentCard(
                "SECURITY · MFA",
                $"{mfaPct}%",
                "enrolled",
                BrushOf(secRailKey),
                secFooter);
        }
        else
        {
            var opsRailKey = health.OpenTicketsCount > 10
                ? "KoDangerBrush"
                : (health.OpenTicketsCount > 0 || health.OverdueBorrowingsCount > 0 ? "KoWarningBrush" : "KoSuccessBrush");
            var opsFooter = new StackPanel { Spacing = 2 };
            opsFooter.Children.Add(new TextBlock
            {
                Text = health.OpenTicketsCount == 0 ? "All support tickets cleared" : $"{health.OpenTicketsCount:N0} awaiting IT response",
                FontSize = 10.5,
                Foreground = BrushOf(health.OpenTicketsCount == 0 ? "KoSuccessBrush" : "KoWarningBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            opsFooter.Children.Add(new TextBlock
            {
                Text = $"{health.OverdueBorrowingsCount:N0} overdue asset borrowings",
                FontSize = 10.5,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            t4 = BuildItInstrumentCard(
                "SUPPORT & OPS",
                health.OpenTicketsCount.ToString("N0", CultureInfo.InvariantCulture),
                "open tickets",
                BrushOf(opsRailKey),
                opsFooter);
        }

        var cards = new[] { t0, t1, t2, t3, t4 };
        for (var i = 0; i < cards.Length; i++)
        {
            Grid.SetColumn(cards[i], i);
            grid.Children.Add(cards[i]);
        }

        return grid;
    }

    private Border BuildItInstrumentCard(
        string eyebrow,
        string headline,
        string? unitSuffix,
        Brush railBrush,
        UIElement footer)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = BrushOf("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(0),
        };

        var outer = new Grid();
        outer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
        outer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var rail = new Border
        {
            Background = railBrush,
            CornerRadius = new CornerRadius(8, 0, 0, 8),
        };
        Grid.SetColumn(rail, 0);
        outer.Children.Add(rail);

        var stack = new StackPanel { Spacing = 5, Padding = new Thickness(12, 10, 12, 10) };
        stack.Children.Add(CreateEyebrow(eyebrow));

        var valRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Bottom };
        var valTb = new TextBlock
        {
            Text = headline,
            FontFamily = DisplayFont,
            FontSize = 21,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Typography.SetNumeralAlignment(valTb, FontNumeralAlignment.Tabular);
        valRow.Children.Add(valTb);

        if (!string.IsNullOrWhiteSpace(unitSuffix))
        {
            valRow.Children.Add(new TextBlock
            {
                Text = unitSuffix,
                FontSize = 11,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, 3),
            });
        }

        stack.Children.Add(valRow);
        stack.Children.Add(footer);

        Grid.SetColumn(stack, 1);
        outer.Children.Add(stack);
        card.Child = outer;
        return card;
    }

    private StackPanel BuildMiniColorDotCount(string prefix, int count, Brush dotBrush)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(new Ellipse { Width = 6, Height = 6, Fill = dotBrush, VerticalAlignment = VerticalAlignment.Center });
        sp.Children.Add(CreateTabularText($"{prefix} {count:N0}", 11, BrushOf("TextFillColorPrimaryBrush"), FontWeights.SemiBold));
        return sp;
    }

    private Grid BuildInlineThreePlatformBar(int web, int mobile, int desktop)
    {
        var track = new Grid { Height = 5, ColumnSpacing = 2 };
        var total = web + mobile + desktop;
        if (total <= 0)
        {
            track.Children.Add(new Border
            {
                Height = 5,
                CornerRadius = new CornerRadius(2.5),
                Background = BrushOf("KoSurfaceSubtleBrush"),
            });
            return track;
        }

        var parts = new (int Val, Brush Fill)[]
        {
            (web, KoPlatformColors.GetBrush(this, "web")),
            (mobile, KoPlatformColors.GetBrush(this, "mobile")),
            (desktop, KoPlatformColors.GetBrush(this, "desktop")),
        };

        var col = 0;
        foreach (var (val, fill) in parts)
        {
            if (val <= 0) continue;
            track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.5, val), GridUnitType.Star) });
            var seg = new Border { Height = 5, CornerRadius = new CornerRadius(2.5), Background = fill };
            Grid.SetColumn(seg, col++);
            track.Children.Add(seg);
        }

        return track;
    }

    private Border BuildThinMeterBar(double percent, Brush fillBrush)
    {
        var clamped = Math.Clamp(percent, 0.0, 100.0);
        var host = new Grid { Height = 5 };
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.5, clamped), GridUnitType.Star) });
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.0, 100.0 - clamped), GridUnitType.Star) });

        if (clamped > 0)
        {
            var fill = new Border { Height = 5, CornerRadius = new CornerRadius(2.5), Background = fillBrush };
            Grid.SetColumn(fill, 0);
            host.Children.Add(fill);
        }

        return new Border
        {
            Height = 5,
            CornerRadius = new CornerRadius(2.5),
            Background = BrushOf("KoSurfaceSubtleBrush"),
            Child = host,
        };
    }

    // -------------------------------------------------------------------------
    // Left 1: Multi-Platform Traffic & Adoption Studio
    // -------------------------------------------------------------------------
    private Border BuildItPlatformTrafficStudioCard(DashboardEcosystemHealthDto health, DeskPayloadDto? payload)
    {
        var card = CreateCardBorder(new Thickness(16, 14, 16, 14));
        var stack = new StackPanel { Spacing = 12 };

        // Header + View Mode Switcher
        var header = new Grid { ColumnSpacing = 10 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleStack = new StackPanel { Spacing = 1 };
        titleStack.Children.Add(CreateEyebrow("MULTI-PLATFORM TRAFFIC & ADOPTION (7D)"));
        titleStack.Children.Add(new TextBlock
        {
            Text = "Daily authenticated users across Web Portal, Mobile App, and Windows Desktop",
            FontSize = 11.5,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        Grid.SetColumn(titleStack, 0);
        header.Children.Add(titleStack);

        var modeStrip = new Border
        {
            Padding = new Thickness(2),
            CornerRadius = new CornerRadius(6),
            Background = BrushOf("KoSurfaceSubtleBrush"),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var modeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        modeRow.Children.Add(CreateItSegmentButton("Stacked", _itTrafficViewMode == "stacked", () =>
        {
            if (_itTrafficViewMode == "stacked") return;
            _itTrafficViewMode = "stacked";
            RenderItMonitorWorkspace(_activeDeskPayload);
        }));
        modeRow.Children.Add(CreateItSegmentButton("Total Curve", _itTrafficViewMode == "curve", () =>
        {
            if (_itTrafficViewMode == "curve") return;
            _itTrafficViewMode = "curve";
            RenderItMonitorWorkspace(_activeDeskPayload);
        }));
        modeStrip.Child = modeRow;
        Grid.SetColumn(modeStrip, 1);
        header.Children.Add(modeStrip);
        stack.Children.Add(header);

        var hasPlatformTrend = health.PlatformTrend7d is { Count: > 0 } ptList
            && ptList.Any(p => p.Web + p.Mobile + p.Desktop > 0);

        if (_itTrafficViewMode == "stacked" && hasPlatformTrend)
        {
            // Interactive clickable legend to isolate Web / Mobile / Desktop + live Avg/Peak summary
            var legendRow = new Grid { ColumnSpacing = 10 };
            legendRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            legendRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var legendBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            legendBar.Children.Add(BuildSeriesFilterChip("All", "all", null, health));
            legendBar.Children.Add(BuildSeriesFilterChip("Web", "web", KoPlatformColors.GetBrush(this, "web"), health));
            legendBar.Children.Add(BuildSeriesFilterChip("Mobile", "mobile", KoPlatformColors.GetBrush(this, "mobile"), health));
            legendBar.Children.Add(BuildSeriesFilterChip("Desktop", "desktop", KoPlatformColors.GetBrush(this, "desktop"), health));
            Grid.SetColumn(legendBar, 0);
            legendRow.Children.Add(legendBar);

            _itTrafficSummaryText = CreateTabularText(BuildTrafficSummaryReadout(health.PlatformTrend7d, _itPlatformSeriesFilter), 11, BrushOf("TextFillColorSecondaryBrush"));
            _itTrafficSummaryText.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(_itTrafficSummaryText, 1);
            legendRow.Children.Add(_itTrafficSummaryText);
            stack.Children.Add(legendRow);

            _itStackedChart = new KoStackedPlatformChartControl { ChartHeight = 208 };
            _itStackedChart.SetData(health.PlatformTrend7d, _itPlatformSeriesFilter);
            stack.Children.Add(_itStackedChart);
        }
        else
        {
            var activityPoints = health.Activity7d is { Count: > 0 }
                ? health.Activity7d
                : (payload?.Trends?.FirstOrDefault()?.Points ?? []);
            var curveChart = new KoTrendChartControl { ChartHeight = 208 };
            curveChart.SetPoints(activityPoints, valueFormat: "number", chartMode: "area", tone: "info");
            stack.Children.Add(curveChart);
        }

        // Bottom 3-Column Interactive Platform Breakdown Mini-Cards (Web / Mobile / Desktop)
        var usage = health.PlatformUsage7d ?? [];
        var webUsage = usage.FirstOrDefault(u => u.Platform.Contains("Web", StringComparison.OrdinalIgnoreCase)) ?? new("Web", 0, 0);
        var mobileUsage = usage.FirstOrDefault(u => u.Platform.Contains("Mobile", StringComparison.OrdinalIgnoreCase)) ?? new("Mobile", 0, 0);
        var desktopUsage = usage.FirstOrDefault(u => u.Platform.Contains("Desktop", StringComparison.OrdinalIgnoreCase)) ?? new("Desktop", 0, 0);

        var splitGrid = new Grid { ColumnSpacing = 8 };
        splitGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        splitGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        splitGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var pWeb = BuildPlatformSummaryTile("Web Portal", "web", "\uE774", webUsage.Count, webUsage.Percent, health.OnlineWeb, KoPlatformColors.GetBrush(this, "web"), health);
        var pMob = BuildPlatformSummaryTile("Mobile App", "mobile", "\uE8EA", mobileUsage.Count, mobileUsage.Percent, health.OnlineMobile, KoPlatformColors.GetBrush(this, "mobile"), health);
        var pDesk = BuildPlatformSummaryTile("Windows Desktop", "desktop", "\uE7F4", desktopUsage.Count, desktopUsage.Percent, health.OnlineDesktop, KoPlatformColors.GetBrush(this, "desktop"), health);
        Grid.SetColumn(pWeb, 0);
        Grid.SetColumn(pMob, 1);
        Grid.SetColumn(pDesk, 2);
        splitGrid.Children.Add(pWeb);
        splitGrid.Children.Add(pMob);
        splitGrid.Children.Add(pDesk);
        stack.Children.Add(splitGrid);

        card.Child = stack;
        return card;
    }

    private static string BuildTrafficSummaryReadout(List<DashboardPlatformTrendPointDto>? trend, string filterKey)
    {
        if (trend is not { Count: > 0 }) return string.Empty;
        int Val(DashboardPlatformTrendPointDto p) => filterKey switch
        {
            "web" => p.Web,
            "mobile" => p.Mobile,
            "desktop" => p.Desktop,
            _ => p.Web + p.Mobile + p.Desktop,
        };
        var vals = trend.Select(Val).ToArray();
        var sum = vals.Sum();
        if (sum <= 0) return "0 sessions (7d)";
        var avg = sum / (double)vals.Length;
        var peakIdx = 0;
        for (var i = 1; i < vals.Length; i++)
        {
            if (vals[i] > vals[peakIdx]) peakIdx = i;
        }
        return $"Avg {avg:0.#}/d · Peak {vals[peakIdx]:N0} ({trend[peakIdx].Label})";
    }

    private void SelectItPlatformSeries(string key, DashboardEcosystemHealthDto health)
    {
        _itPlatformSeriesFilter = key;
        UpdateItChipStyles(_itSeriesChips, key);
        _itStackedChart?.SetHighlight(key);
        if (_itTrafficSummaryText is not null)
        {
            _itTrafficSummaryText.Text = BuildTrafficSummaryReadout(health.PlatformTrend7d, key);
        }
    }

    private Button BuildSeriesFilterChip(string label, string key, Brush? dotBrush, DashboardEcosystemHealthDto health)
    {
        var active = string.Equals(_itPlatformSeriesFilter, key, StringComparison.OrdinalIgnoreCase);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        if (dotBrush is not null)
        {
            row.Children.Add(new Ellipse { Width = 7, Height = 7, Fill = dotBrush, VerticalAlignment = VerticalAlignment.Center });
        }
        var labelTb = new TextBlock
        {
            Text = label,
            FontSize = 11,
            FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = BrushOf(active ? "TextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush"),
        };
        row.Children.Add(labelTb);

        var btn = new Button
        {
            Height = 26,
            Padding = new Thickness(9, 0, 9, 0),
            CornerRadius = new CornerRadius(13),
            Background = active ? BrushOf("KoSurfaceSubtleBrush") : new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
            BorderBrush = BrushOf(active ? "KoBrandAccentBrush" : "KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
            Content = row,
        };
        AutomationProperties.SetName(btn, $"Chart Series {label}");
        _itSeriesChips[key] = (btn, labelTb);
        btn.Click += (_, _) => SelectItPlatformSeries(key, health);
        return btn;
    }

    private Button BuildPlatformSummaryTile(
        string title,
        string platformKey,
        string glyph,
        int users7d,
        double sharePercent,
        int liveNow,
        Brush accentBrush,
        DashboardEcosystemHealthDto health)
    {
        var sp = new StackPanel { Spacing = 4 };

        var head = new Grid { ColumnSpacing = 6 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new FontIcon { Glyph = glyph, FontSize = 12, Foreground = accentBrush, VerticalAlignment = VerticalAlignment.Center };
        var lbl = new TextBlock { Text = title, FontSize = 11.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var pctTb = CreateTabularText($"{sharePercent:F0}%", 11.5, accentBrush, FontWeights.SemiBold);
        Grid.SetColumn(icon, 0);
        Grid.SetColumn(lbl, 1);
        Grid.SetColumn(pctTb, 2);
        head.Children.Add(icon);
        head.Children.Add(lbl);
        head.Children.Add(pctTb);
        sp.Children.Add(head);

        sp.Children.Add(BuildThinMeterBar(sharePercent, accentBrush));

        var metaRow = new Grid();
        metaRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        metaRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var mLeft = CreateTabularText($"{users7d:N0} (7d)", 10.5, BrushOf("TextFillColorSecondaryBrush"));
        var mRight = CreateTabularText($"{liveNow:N0} live", 10.5, BrushOf(liveNow > 0 ? "KoSuccessBrush" : "TextFillColorTertiaryBrush"), FontWeights.SemiBold);
        Grid.SetColumn(mLeft, 0);
        Grid.SetColumn(mRight, 1);
        metaRow.Children.Add(mLeft);
        metaRow.Children.Add(mRight);
        sp.Children.Add(metaRow);

        var btn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(10, 8, 10, 8),
            CornerRadius = new CornerRadius(7),
            Background = BrushOf("KoSurfaceSubtleBrush"),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
            Content = sp,
        };
        AutomationProperties.SetName(btn, $"Isolate {title} Traffic");
        ToolTipService.SetToolTip(btn, $"Click to isolate {title} on the 7-day chart");
        btn.Click += (_, _) =>
        {
            if (_itTrafficViewMode != "stacked") return;
            var next = string.Equals(_itPlatformSeriesFilter, platformKey, StringComparison.OrdinalIgnoreCase) ? "all" : platformKey;
            SelectItPlatformSeries(next, health);
        };
        return btn;
    }

    // -------------------------------------------------------------------------
    // Left 2: Live Online Users Console (Interactive Filter & Search)
    // -------------------------------------------------------------------------
    private Border BuildItLiveOnlineRosterCard(DashboardEcosystemHealthDto health)
    {
        var card = CreateCardBorder(new Thickness(16, 14, 16, 14));
        var stack = new StackPanel { Spacing = 10 };
        var allOnline = health.OnlineUsers ?? [];

        // Header row
        var header = new Grid { ColumnSpacing = 10 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftTitle = new StackPanel { Spacing = 1 };
        leftTitle.Children.Add(CreateEyebrow("LIVE ONLINE USERS CONSOLE"));
        _itRosterCountHint = new TextBlock
        {
            Text = $"{allOnline.Count:N0} active accounts tracked across Web, Mobile, and Desktop",
            FontSize = 11.5,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
        };
        leftTitle.Children.Add(_itRosterCountHint);
        Grid.SetColumn(leftTitle, 0);
        header.Children.Add(leftTitle);

        var openUsersBtn = new Button
        {
            Height = 26,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(5),
            Content = new TextBlock { Text = "All Accounts", FontSize = 11.5 },
        };
        openUsersBtn.Click += (_, _) => NavigateToRoute("administration");
        Grid.SetColumn(openUsersBtn, 1);
        header.Children.Add(openUsersBtn);
        stack.Children.Add(header);

        // Live Role Distribution Bar (Students / Faculty / Admins)
        if (health.OnlineTotal > 0)
        {
            var roleBox = new Border
            {
                Padding = new Thickness(10, 7, 10, 7),
                CornerRadius = new CornerRadius(6),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1),
            };
            var roleStack = new StackPanel { Spacing = 5 };
            var roleTop = new Grid { ColumnSpacing = 12 };
            roleTop.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            roleTop.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var roleLegend = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            roleLegend.Children.Add(BuildMiniColorDotCount("Students", health.OnlineStudents, BrushOf("KoInfoBrush")));
            roleLegend.Children.Add(BuildMiniColorDotCount("Faculty", health.OnlineFaculty, BrushOf("KoWarningBrush")));
            roleLegend.Children.Add(BuildMiniColorDotCount("Admins", health.OnlineAdmins, BrushOf("KoBrandAccentBrush")));
            Grid.SetColumn(roleLegend, 0);
            roleTop.Children.Add(roleLegend);

            var totalTb = CreateTabularText($"{health.OnlineTotal:N0} live sessions", 10.5, BrushOf("TextFillColorSecondaryBrush"));
            totalTb.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(totalTb, 1);
            roleTop.Children.Add(totalTb);
            roleStack.Children.Add(roleTop);

            var roleTrack = new Grid { Height = 5, ColumnSpacing = 2 };
            var roleParts = new (int Val, Brush Fill)[]
            {
                (health.OnlineStudents, BrushOf("KoInfoBrush")),
                (health.OnlineFaculty, BrushOf("KoWarningBrush")),
                (health.OnlineAdmins, BrushOf("KoBrandAccentBrush")),
            };
            var rCol = 0;
            foreach (var (val, fill) in roleParts)
            {
                if (val <= 0) continue;
                roleTrack.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.5, val), GridUnitType.Star) });
                var seg = new Border { Height = 5, CornerRadius = new CornerRadius(2.5), Background = fill };
                Grid.SetColumn(seg, rCol++);
                roleTrack.Children.Add(seg);
            }
            roleStack.Children.Add(roleTrack);
            roleBox.Child = roleStack;
            stack.Children.Add(roleBox);
        }

        // Filter Pills + Search Box
        var toolbar = new Grid { ColumnSpacing = 10 };
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(210) });

        var desktopCount = allOnline.Count(u => u.OnDesktop);
        var mobileCount = allOnline.Count(u => u.OnMobile);
        var webCount = allOnline.Count(u => u.OnWeb);

        var filterStrip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        filterStrip.Children.Add(BuildRosterFilterChip($"All ({allOnline.Count})", "all", null, health));
        filterStrip.Children.Add(BuildRosterFilterChip($"Desktop ({desktopCount})", "desktop", KoPlatformColors.GetBrush(this, "desktop"), health));
        filterStrip.Children.Add(BuildRosterFilterChip($"Mobile ({mobileCount})", "mobile", KoPlatformColors.GetBrush(this, "mobile"), health));
        filterStrip.Children.Add(BuildRosterFilterChip($"Web ({webCount})", "web", KoPlatformColors.GetBrush(this, "web"), health));
        Grid.SetColumn(filterStrip, 0);
        toolbar.Children.Add(filterStrip);

        var searchBox = new TextBox
        {
            PlaceholderText = "Filter name, email, role…",
            Text = _itRosterSearchQuery,
            Height = 30,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };
        searchBox.TextChanged += (_, _) =>
        {
            _itRosterSearchQuery = searchBox.Text ?? string.Empty;
            PopulateItRosterList(health);
        };
        Grid.SetColumn(searchBox, 1);
        toolbar.Children.Add(searchBox);
        stack.Children.Add(toolbar);

        _itRosterListHost = new StackPanel { Spacing = 0 };
        var scroller = new ScrollViewer
        {
            MaxHeight = 340,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = _itRosterListHost,
        };
        stack.Children.Add(scroller);

        PopulateItRosterList(health);

        card.Child = stack;
        return card;
    }

    private Button BuildRosterFilterChip(string label, string key, Brush? dotBrush, DashboardEcosystemHealthDto health)
    {
        var active = string.Equals(_itRosterPlatformFilter, key, StringComparison.OrdinalIgnoreCase);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        if (dotBrush is not null)
        {
            row.Children.Add(new Ellipse { Width = 6, Height = 6, Fill = dotBrush, VerticalAlignment = VerticalAlignment.Center });
        }
        var labelTb = new TextBlock
        {
            Text = label,
            FontSize = 11,
            FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = BrushOf(active ? "TextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush"),
        };
        row.Children.Add(labelTb);

        var btn = new Button
        {
            Height = 26,
            Padding = new Thickness(9, 0, 9, 0),
            CornerRadius = new CornerRadius(13),
            Background = active ? BrushOf("KoSurfaceSubtleBrush") : new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
            BorderBrush = BrushOf(active ? "KoBrandAccentBrush" : "KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
            Content = row,
        };
        AutomationProperties.SetName(btn, $"Online Roster Filter {label}");
        _itRosterChips[key] = (btn, labelTb);
        btn.Click += (_, _) =>
        {
            _itRosterPlatformFilter = key;
            UpdateItChipStyles(_itRosterChips, key);
            PopulateItRosterList(health);
        };
        return btn;
    }

    private void PopulateItRosterList(DashboardEcosystemHealthDto health)
    {
        if (_itRosterListHost is null) return;
        _itRosterListHost.Children.Clear();

        var query = _itRosterSearchQuery.Trim();
        var filtered = (health.OnlineUsers ?? []).Where(u =>
        {
            var platformMatch = _itRosterPlatformFilter switch
            {
                "desktop" => u.OnDesktop,
                "mobile" => u.OnMobile,
                "web" => u.OnWeb,
                _ => true,
            };
            if (!platformMatch) return false;
            if (string.IsNullOrEmpty(query)) return true;

            return u.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(u.Email) && u.Email.Contains(query, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrWhiteSpace(u.RoleLabel) && u.RoleLabel.Contains(query, StringComparison.OrdinalIgnoreCase));
        }).ToList();

        if (_itRosterCountHint is not null)
        {
            var totalCount = health.OnlineUsers?.Count ?? 0;
            _itRosterCountHint.Text = filtered.Count == totalCount
                ? $"{totalCount:N0} active accounts tracked across Web, Mobile, and Desktop"
                : $"Showing {filtered.Count:N0} of {totalCount:N0} active accounts";
        }

        if (filtered.Count == 0)
        {
            _itRosterListHost.Children.Add(new Border
            {
                Padding = new Thickness(12, 18, 12, 18),
                Child = new TextBlock
                {
                    Text = (health.OnlineUsers?.Count ?? 0) == 0
                        ? "No active sessions reported within the current 15-minute window."
                        : "No online accounts match the current platform filter or search query.",
                    FontSize = 12,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                },
            });
            return;
        }

        for (var i = 0; i < filtered.Count; i++)
        {
            var u = filtered[i];
            var rowGrid = new Grid { ColumnSpacing = 10 };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(76) });

            // Avatar with live dot
            var avatarHost = new Grid { Width = 30, Height = 30, VerticalAlignment = VerticalAlignment.Center };
            avatarHost.Children.Add(new Border
            {
                Width = 28,
                Height = 28,
                CornerRadius = new CornerRadius(14),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = BuildInitials(u.Name),
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = BrushOf("TextFillColorPrimaryBrush"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            });
            avatarHost.Children.Add(new Ellipse
            {
                Width = 8,
                Height = 8,
                Fill = BrushOf("KoSuccessBrush"),
                Stroke = BrushOf("CardBackgroundFillColorDefaultBrush"),
                StrokeThickness = 1.5,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
            });
            Grid.SetColumn(avatarHost, 0);
            rowGrid.Children.Add(avatarHost);

            // Name + Role + Email
            var identityStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            var nameRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            nameRow.Children.Add(new TextBlock
            {
                Text = u.Name,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            if (!string.IsNullOrWhiteSpace(u.RoleLabel))
            {
                nameRow.Children.Add(new Border
                {
                    Padding = new Thickness(5, 1, 5, 1),
                    CornerRadius = new CornerRadius(4),
                    Background = BrushOf("KoSurfaceSubtleBrush"),
                    Child = new TextBlock
                    {
                        Text = u.RoleLabel,
                        FontSize = 10,
                        Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    },
                });
            }
            identityStack.Children.Add(nameRow);
            if (!string.IsNullOrWhiteSpace(u.Email))
            {
                identityStack.Children.Add(new TextBlock
                {
                    Text = u.Email,
                    FontSize = 11,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
            }
            Grid.SetColumn(identityStack, 1);
            rowGrid.Children.Add(identityStack);

            // Platform + Version Badges
            var badges = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
            if (u.OnDesktop)
            {
                var osName = string.IsNullOrWhiteSpace(u.DesktopPlatform) ? "Desktop" : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(u.DesktopPlatform);
                var compactVer = FormatCompactVersion(u.ActiveDesktopVersion);
                var ver = string.IsNullOrEmpty(compactVer) ? string.Empty : $" {compactVer}";
                badges.Children.Add(BuildClientVersionPill(
                    "\uE7F4",
                    $"{osName}{ver}",
                    KoPlatformColors.GetBrush(this, "desktop"),
                    KoPlatformColors.GetBrush(this, "desktop", 0x22),
                    $"Desktop ({osName}) · {u.ActiveDesktopVersion ?? "unknown"} · {(string.IsNullOrWhiteSpace(u.DesktopVariant) ? "official" : u.DesktopVariant)}"));
            }
            if (u.OnMobile)
            {
                var mobLabel = string.Equals(u.MobilePlatform, "ios", StringComparison.OrdinalIgnoreCase) ? "iOS" : "Android";
                var compactVer = FormatCompactVersion(u.ActiveMobileVersion);
                var ver = string.IsNullOrEmpty(compactVer) ? string.Empty : $" {compactVer}";
                badges.Children.Add(BuildClientVersionPill(
                    "\uE8EA",
                    $"{mobLabel}{ver}",
                    KoPlatformColors.GetBrush(this, "mobile"),
                    KoPlatformColors.GetBrush(this, "mobile", 0x22),
                    $"Mobile ({mobLabel}) · {u.ActiveMobileVersion ?? "unknown"} · {(string.IsNullOrWhiteSpace(u.AppVariant) ? "official" : u.AppVariant)}"));
            }
            if (u.OnWeb)
            {
                var isStale = string.Equals(u.ActiveWebVersion, "Previous build", StringComparison.OrdinalIgnoreCase);
                var compactVer = FormatCompactVersion(u.ActiveWebVersion);
                var ver = isStale
                    ? "Web · Old build"
                    : (string.IsNullOrEmpty(compactVer) ? "Web" : $"Web {compactVer}");
                badges.Children.Add(BuildClientVersionPill(
                    "\uE774",
                    ver,
                    isStale ? BrushOf("KoWarningBrush") : KoPlatformColors.GetBrush(this, "web"),
                    isStale ? BrushOf("KoWarningSoftBrush") : KoPlatformColors.GetBrush(this, "web", 0x22),
                    isStale ? "User tab is running an older web asset bundle" : $"Web Portal · {u.ActiveWebVersion ?? "live"}"));
            }
            Grid.SetColumn(badges, 2);
            rowGrid.Children.Add(badges);

            // Last seen label
            var seenTb = CreateTabularText(
                string.IsNullOrWhiteSpace(u.LastSeenLabel) ? "Active now" : u.LastSeenLabel,
                11,
                BrushOf(string.Equals(u.LastSeenLabel, "Active now", StringComparison.OrdinalIgnoreCase) ? "KoSuccessBrush" : "TextFillColorSecondaryBrush"),
                string.Equals(u.LastSeenLabel, "Active now", StringComparison.OrdinalIgnoreCase) ? FontWeights.SemiBold : FontWeights.Normal);
            seenTb.HorizontalAlignment = HorizontalAlignment.Right;
            seenTb.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(seenTb, 3);
            rowGrid.Children.Add(seenTb);

            var rowBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(6, 7, 6, 7),
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = i < filtered.Count - 1 ? new Thickness(0, 0, 0, 1) : new Thickness(0),
                Content = rowGrid,
            };
            rowBtn.Click += (_, _) => NavigateToRoute("administration");
            _itRosterListHost.Children.Add(rowBtn);
        }
    }

    private static Border BuildClientVersionPill(string glyph, string text, Brush fg, Brush bg, string tooltip)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(new FontIcon { Glyph = glyph, FontSize = 10, Foreground = fg, VerticalAlignment = VerticalAlignment.Center });
        sp.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 10.5,
            FontFamily = MonoFont,
            FontWeight = FontWeights.SemiBold,
            Foreground = fg,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var pill = new Border
        {
            Padding = new Thickness(7, 2.5, 7, 2.5),
            CornerRadius = new CornerRadius(10),
            Background = bg,
            BorderBrush = fg,
            BorderThickness = new Thickness(0.75),
            Child = sp,
        };
        ToolTipService.SetToolTip(pill, tooltip);
        return pill;
    }

    // -------------------------------------------------------------------------
    // Left 3: Severity-Filtered Live Security & Audit Event Stream
    // -------------------------------------------------------------------------
    private Border BuildItFilteredAuditStreamCard(DashboardEcosystemHealthDto health)
    {
        var card = CreateCardBorder(new Thickness(16, 14, 16, 14));
        var stack = new StackPanel { Spacing = 10 };
        var events = health.RecentAuditEvents ?? [];

        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftTitle = new StackPanel { Spacing = 1 };
        leftTitle.Children.Add(CreateEyebrow("LIVE SECURITY & AUDIT STREAM"));
        leftTitle.Children.Add(new TextBlock
        {
            Text = "Privileged operations, policy edits, and account events",
            FontSize = 11.5,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
        });
        Grid.SetColumn(leftTitle, 0);
        header.Children.Add(leftTitle);

        var sevStrip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        var critCount = events.Count(e => string.Equals(e.Severity, "danger", StringComparison.OrdinalIgnoreCase));
        var warnCount = events.Count(e => string.Equals(e.Severity, "warning", StringComparison.OrdinalIgnoreCase));
        sevStrip.Children.Add(BuildAuditSevChip($"All ({events.Count})", "all", null, health));
        if (critCount > 0 || _itAuditSeverityFilter == "danger")
        {
            sevStrip.Children.Add(BuildAuditSevChip($"Critical ({critCount})", "danger", BrushOf("KoDangerBrush"), health));
        }
        if (warnCount > 0 || _itAuditSeverityFilter == "warning")
        {
            sevStrip.Children.Add(BuildAuditSevChip($"Warning ({warnCount})", "warning", BrushOf("KoWarningBrush"), health));
        }
        sevStrip.Children.Add(BuildAuditSevChip("Info", "info", BrushOf("KoInfoBrush"), health));
        Grid.SetColumn(sevStrip, 1);
        header.Children.Add(sevStrip);
        stack.Children.Add(header);

        _itAuditListHost = new StackPanel { Spacing = 4 };
        PopulateItAuditList(health);
        stack.Children.Add(_itAuditListHost);

        card.Child = stack;
        return card;
    }

    private Button BuildAuditSevChip(string label, string key, Brush? dotBrush, DashboardEcosystemHealthDto health)
    {
        var active = string.Equals(_itAuditSeverityFilter, key, StringComparison.OrdinalIgnoreCase);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        if (dotBrush is not null)
        {
            row.Children.Add(new Ellipse { Width = 6, Height = 6, Fill = dotBrush, VerticalAlignment = VerticalAlignment.Center });
        }
        var labelTb = new TextBlock
        {
            Text = label,
            FontSize = 10.5,
            FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = BrushOf(active ? "TextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush"),
        };
        row.Children.Add(labelTb);

        var btn = new Button
        {
            Height = 24,
            Padding = new Thickness(8, 0, 8, 0),
            CornerRadius = new CornerRadius(12),
            Background = active ? BrushOf("KoSurfaceSubtleBrush") : new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
            BorderBrush = BrushOf(active ? "KoBrandAccentBrush" : "KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
            Content = row,
        };
        AutomationProperties.SetName(btn, $"Audit Severity Filter {label}");
        _itAuditChips[key] = (btn, labelTb);
        btn.Click += (_, _) =>
        {
            _itAuditSeverityFilter = key;
            UpdateItChipStyles(_itAuditChips, key);
            PopulateItAuditList(health);
        };
        return btn;
    }

    private void PopulateItAuditList(DashboardEcosystemHealthDto health)
    {
        if (_itAuditListHost is null) return;
        _itAuditListHost.Children.Clear();

        var filtered = (health.RecentAuditEvents ?? [])
            .Where(ev => _itAuditSeverityFilter == "all"
                || string.Equals(ev.Severity, _itAuditSeverityFilter, StringComparison.OrdinalIgnoreCase))
            .Take(8)
            .ToList();

        if (filtered.Count == 0)
        {
            _itAuditListHost.Children.Add(new TextBlock
            {
                Text = "No audit events match the selected severity filter.",
                FontSize = 12,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                Margin = new Thickness(0, 4, 0, 4),
            });
            return;
        }

        foreach (var ev in filtered)
        {
            var sevBrush = BrushOf(ResolveSeverityBrushKey(ev.Severity));
            var outer = new Border
            {
                CornerRadius = new CornerRadius(6),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(0),
            };
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var rail = new Border { Background = sevBrush, CornerRadius = new CornerRadius(6, 0, 0, 6) };
            Grid.SetColumn(rail, 0);
            row.Children.Add(rail);

            var txt = new StackPanel { Spacing = 1, Padding = new Thickness(10, 6, 8, 6) };
            txt.Children.Add(new TextBlock
            {
                Text = FormatItAuditEventTitle(ev.Event),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            var meta = string.Join(" · ", new[] { ev.Actor, ev.Subject }.Where(s => !string.IsNullOrWhiteSpace(s)));
            txt.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(meta) ? "System" : meta,
                FontSize = 11,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            Grid.SetColumn(txt, 1);
            row.Children.Add(txt);

            var timeTb = CreateTabularText(FormatItAuditTime(ev.CreatedAt), 10.5, BrushOf("TextFillColorSecondaryBrush"));
            timeTb.VerticalAlignment = VerticalAlignment.Center;
            timeTb.Margin = new Thickness(0, 0, 10, 0);
            Grid.SetColumn(timeTb, 2);
            row.Children.Add(timeTb);

            outer.Child = row;
            _itAuditListHost.Children.Add(outer);
        }
    }

    // -------------------------------------------------------------------------
    // Right 1: Client Fleet & Release Version Distribution Matrix
    // -------------------------------------------------------------------------
    private Border BuildItClientFleetMatrixCard(DashboardEcosystemHealthDto health)
    {
        var body = new StackPanel { Spacing = 12 };

        body.Children.Add(BuildFleetVersionGroup(
            "Windows Desktop Fleet",
            "\uE7F4",
            KoPlatformColors.GetBrush(this, "desktop"),
            health.OnlineDesktop,
            health.LatestDesktopVersion,
            health.OnlineDesktopVersions));

        body.Children.Add(BuildFleetVersionGroup(
            "Mobile App Fleet",
            "\uE8EA",
            KoPlatformColors.GetBrush(this, "mobile"),
            health.OnlineMobile,
            health.LatestMobileVersion,
            health.OnlineAppVersions));

        body.Children.Add(BuildFleetVersionGroup(
            "Web Portal Builds",
            "\uE774",
            KoPlatformColors.GetBrush(this, "web"),
            health.OnlineWeb,
            health.WebCurrentVersion,
            health.OnlineWebVersions));

        return BuildCardWithHeader(
            "CLIENT FLEET & RELEASE MATRIX",
            "Active app builds currently connected to this server",
            body);
    }

    private Border BuildFleetVersionGroup(
        string title,
        string glyph,
        Brush accentBrush,
        int onlineCount,
        string? latestVersion,
        List<DashboardClientVersionDto>? versions)
    {
        var box = new Border
        {
            Padding = new Thickness(10, 9, 10, 9),
            CornerRadius = new CornerRadius(7),
            Background = BrushOf("KoSurfaceSubtleBrush"),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
        };

        var sp = new StackPanel { Spacing = 6 };
        var head = new Grid { ColumnSpacing = 6 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new FontIcon { Glyph = glyph, FontSize = 12, Foreground = accentBrush, VerticalAlignment = VerticalAlignment.Center };
        var titleTb = new TextBlock { Text = title, FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        var compactLatest = FormatCompactVersion(latestVersion);
        var rightText = !string.IsNullOrEmpty(compactLatest)
            ? $"{onlineCount:N0} online · {compactLatest}"
            : $"{onlineCount:N0} online";
        var countTb = CreateTabularText(rightText, 11, BrushOf("TextFillColorSecondaryBrush"));
        countTb.VerticalAlignment = VerticalAlignment.Center;
        if (!string.IsNullOrWhiteSpace(latestVersion) && !string.Equals(compactLatest, latestVersion, StringComparison.OrdinalIgnoreCase))
        {
            ToolTipService.SetToolTip(countTb, $"Full build identifier: {latestVersion}");
        }

        Grid.SetColumn(icon, 0);
        Grid.SetColumn(titleTb, 1);
        Grid.SetColumn(countTb, 2);
        head.Children.Add(icon);
        head.Children.Add(titleTb);
        head.Children.Add(countTb);
        sp.Children.Add(head);

        if (versions is not { Count: > 0 })
        {
            sp.Children.Add(new TextBlock
            {
                Text = onlineCount > 0 ? "Version telemetry unavailable for current sessions." : "No active sessions in the last 15 minutes.",
                FontSize = 11,
                Foreground = BrushOf("TextFillColorTertiaryBrush"),
            });
        }
        else
        {
            foreach (var v in versions.Take(4))
            {
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });

                var verLabel = string.Equals(v.Version, "Previous build", StringComparison.OrdinalIgnoreCase)
                    ? v.Version
                    : FormatCompactVersion(v.Version);

                var leftVer = new StackPanel { Spacing = 3 };
                var verTop = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                var verTb = new TextBlock
                {
                    Text = verLabel,
                    FontSize = 11.5,
                    FontFamily = MonoFont,
                    FontWeight = FontWeights.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                if (!string.IsNullOrWhiteSpace(v.Version) && !string.Equals(verLabel, v.Version, StringComparison.OrdinalIgnoreCase))
                {
                    ToolTipService.SetToolTip(verTb, v.Version);
                }
                verTop.Children.Add(verTb);
                verTop.Children.Add(new Border
                {
                    Padding = new Thickness(5, 0.5, 5, 1),
                    CornerRadius = new CornerRadius(4),
                    Background = BrushOf(v.IsLatest ? "KoSuccessSoftBrush" : "KoWarningSoftBrush"),
                    Child = new TextBlock
                    {
                        Text = v.IsLatest ? "Latest" : "Update",
                        FontSize = 9.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = BrushOf(v.IsLatest ? "KoSuccessBrush" : "KoWarningBrush"),
                    },
                });
                leftVer.Children.Add(verTop);
                leftVer.Children.Add(BuildThinMeterBar(v.SharePercent, v.IsLatest ? accentBrush : BrushOf("KoWarningBrush")));

                var usersTb = CreateTabularText($"{v.Users:N0}u", 11, BrushOf("TextFillColorSecondaryBrush"));
                usersTb.VerticalAlignment = VerticalAlignment.Center;
                var pctTb = CreateTabularText($"{v.SharePercent}%", 11, BrushOf("TextFillColorPrimaryBrush"), FontWeights.SemiBold);
                pctTb.HorizontalAlignment = HorizontalAlignment.Right;
                pctTb.VerticalAlignment = VerticalAlignment.Center;

                Grid.SetColumn(leftVer, 0);
                Grid.SetColumn(usersTb, 1);
                Grid.SetColumn(pctTb, 2);
                row.Children.Add(leftVer);
                row.Children.Add(usersTb);
                row.Children.Add(pctTb);
                sp.Children.Add(row);
            }
        }

        box.Child = sp;
        return box;
    }

    // -------------------------------------------------------------------------
    // Right 2: Dual Ring Gauges (Disk + MFA) & Queue / Failed Jobs Diagnostics
    // -------------------------------------------------------------------------
    private Border BuildItInfrastructureAndQueueCard(DashboardEcosystemHealthDto health)
    {
        var body = new StackPanel { Spacing = 12 };

        // Dual Ring Gauges
        var ringsGrid = new Grid { ColumnSpacing = 12 };
        ringsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ringsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var diskPct = health.DiskUsedPercent;
        var diskTone = diskPct >= 85 ? "danger" : (diskPct >= 70 ? "warning" : "accent");
        var diskRing = new KoRingGaugeControl { RingSize = 86, StrokeThickness = 7 };
        diskRing.SetValue(diskPct, title: "Disk Used", tone: diskTone);
        var rt = health.Runtime;
        var diskSub = rt is { DiskTotalGb: > 0 }
            ? $"{rt.DiskFreeGb:0.#} GB free of {rt.DiskTotalGb:0.#} GB"
            : "Primary storage volume";
        var diskWrap = BuildGaugeColumn(diskRing, diskSub);

        var sec = health.SecurityPosture;
        Border secondGaugeWrap;
        if (sec is not null)
        {
            var mfaPct = sec.MfaAdoptionPercent;
            var mfaTone = mfaPct >= 70 ? "success" : (mfaPct >= 40 ? "warning" : "danger");
            var mfaRing = new KoRingGaugeControl { RingSize = 86, StrokeThickness = 7 };
            mfaRing.SetValue(mfaPct, title: "MFA Active", tone: mfaTone);
            var mfaSub = $"{sec.MfaEnabledUsers:N0} / {sec.TotalUsers:N0} · {sec.ActiveTokensCount:N0} tokens";
            secondGaugeWrap = BuildGaugeColumn(mfaRing, mfaSub);
        }
        else
        {
            var queueHealthPct = health.FailedJobs == 0
                ? 100.0
                : Math.Max(5.0, 100.0 - Math.Min(95.0, health.FailedJobs * 3.0));
            var qTone = health.FailedJobs == 0 ? "success" : (health.FailedJobs <= 5 ? "warning" : "danger");
            var qRing = new KoRingGaugeControl { RingSize = 86, StrokeThickness = 7 };
            qRing.SetValue(queueHealthPct, title: "Queue Health", tone: qTone);
            var qSub = $"{health.FailedJobs:N0} failed · {health.PendingJobs:N0} pending";
            secondGaugeWrap = BuildGaugeColumn(qRing, qSub);
        }

        Grid.SetColumn(diskWrap, 0);
        Grid.SetColumn(secondGaugeWrap, 1);
        ringsGrid.Children.Add(diskWrap);
        ringsGrid.Children.Add(secondGaugeWrap);
        body.Children.Add(ringsGrid);

        // Divider
        body.Children.Add(new Border { Height = 1, Background = BrushOf("KoHairlineBorderBrush") });

        // Queue & Security Metrics Rows
        var metricsStack = new StackPanel { Spacing = 6 };
        metricsStack.Children.Add(CreateEyebrow("WORKER QUEUE & FAILED JOBS"));

        var pillsRow = new Grid { ColumnSpacing = 8 };
        pillsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pillsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var pPending = CreateStatusPillRow(
            "Pending",
            health.PendingJobs.ToString("N0", CultureInfo.InvariantCulture),
            health.PendingJobs > 25 ? "KoWarningBrush" : "KoInfoBrush",
            health.PendingJobs > 25 ? "KoWarningSoftBrush" : "KoInfoSoftBrush");
        var pFailed = CreateStatusPillRow(
            "Failed",
            health.FailedJobs.ToString("N0", CultureInfo.InvariantCulture),
            health.FailedJobs > 0 ? "KoDangerBrush" : "KoSuccessBrush",
            health.FailedJobs > 0 ? "KoDangerSoftBrush" : "KoSuccessSoftBrush");
        Grid.SetColumn(pPending, 0);
        Grid.SetColumn(pFailed, 1);
        pillsRow.Children.Add(pPending);
        pillsRow.Children.Add(pFailed);
        metricsStack.Children.Add(pillsRow);

        if (health.RecentFailedJobs is { Count: > 0 } failedList)
        {
            foreach (var job in failedList.Take(4))
            {
                var jobBox = new Border
                {
                    Padding = new Thickness(9, 6, 9, 6),
                    CornerRadius = new CornerRadius(6),
                    Background = BrushOf("KoDangerSoftBrush"),
                    BorderBrush = BrushOf("KoDangerBrush"),
                    BorderThickness = new Thickness(0.75),
                };
                var jsp = new StackPanel { Spacing = 2 };
                var jTop = new Grid();
                jTop.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                jTop.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var jName = new TextBlock
                {
                    Text = $"{job.JobName ?? "Failed Job"} · {job.Queue ?? "default"}",
                    FontSize = 11,
                    FontFamily = MonoFont,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = BrushOf("KoDangerBrush"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                var jTime = CreateTabularText(FormatItAuditTime(job.FailedAt), 10, BrushOf("TextFillColorSecondaryBrush"));
                Grid.SetColumn(jName, 0);
                Grid.SetColumn(jTime, 1);
                jTop.Children.Add(jName);
                jTop.Children.Add(jTime);
                jsp.Children.Add(jTop);

                if (!string.IsNullOrWhiteSpace(job.ExceptionSummary))
                {
                    jsp.Children.Add(new TextBlock
                    {
                        Text = job.ExceptionSummary,
                        FontSize = 10.5,
                        Foreground = BrushOf("TextFillColorSecondaryBrush"),
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    });
                }

                ToolTipService.SetToolTip(jobBox, $"{job.JobName} ({job.Connection}/{job.Queue})\n{job.ExceptionSummary}");
                jobBox.Child = jsp;
                metricsStack.Children.Add(jobBox);
            }
        }
        else if (health.FailedJobs > 0)
        {
            var alertRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            alertRow.Children.Add(new FontIcon { Glyph = "\uE7BA", FontSize = 12, Foreground = BrushOf("KoDangerBrush"), VerticalAlignment = VerticalAlignment.Center });
            var alertText = new StackPanel { Spacing = 1 };
            alertText.Children.Add(new TextBlock
            {
                Text = $"{health.FailedJobs:N0} failed background {(health.FailedJobs == 1 ? "job" : "jobs")} require attention",
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = BrushOf("KoDangerBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
            alertText.Children.Add(new TextBlock
            {
                Text = "Inspect traces in Horizon / Pulse below, or deploy the latest server telemetry update for inline job previews.",
                FontSize = 10.5,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
            alertRow.Children.Add(alertText);
            metricsStack.Children.Add(new Border
            {
                Padding = new Thickness(9, 7, 9, 7),
                CornerRadius = new CornerRadius(6),
                Background = BrushOf("KoDangerSoftBrush"),
                BorderBrush = BrushOf("KoDangerBrush"),
                BorderThickness = new Thickness(0.75),
                Child = alertRow,
            });
        }
        else
        {
            var healthyRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            healthyRow.Children.Add(new FontIcon { Glyph = "\uE73E", FontSize = 11.5, Foreground = BrushOf("KoSuccessBrush") });
            healthyRow.Children.Add(new TextBlock
            {
                Text = "0 failed background jobs — worker pipeline healthy",
                FontSize = 11,
                Foreground = BrushOf("KoSuccessBrush"),
            });
            metricsStack.Children.Add(new Border
            {
                Padding = new Thickness(9, 6, 9, 6),
                CornerRadius = new CornerRadius(6),
                Background = BrushOf("KoSuccessSoftBrush"),
                Child = healthyRow,
            });
        }

        body.Children.Add(metricsStack);
        var cardSub = health.SecurityPosture is not null
            ? "Storage headroom, MFA posture, and background jobs"
            : "Storage headroom, queue reliability, and worker pipeline";
        return BuildCardWithHeader("INFRASTRUCTURE & QUEUE DIAGNOSTICS", cardSub, body);
    }

    private Border BuildGaugeColumn(KoRingGaugeControl gauge, string caption)
    {
        var sp = new StackPanel { Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center };
        gauge.HorizontalAlignment = HorizontalAlignment.Center;
        sp.Children.Add(gauge);
        sp.Children.Add(new TextBlock
        {
            Text = caption,
            FontSize = 10.5,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        return new Border
        {
            Padding = new Thickness(8, 10, 8, 8),
            CornerRadius = new CornerRadius(7),
            Background = BrushOf("KoSurfaceSubtleBrush"),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
            Child = sp,
        };
    }

    // -------------------------------------------------------------------------
    // Right 4: IT Action Queues (Tickets / MFA / Overdue)
    // -------------------------------------------------------------------------
    private Border BuildItActionQueuesCard(List<DashboardQueueItemDto> queues)
    {
        var stack = new StackPanel { Spacing = 6 };
        foreach (var q in queues.Take(5))
        {
            var toneBrushKey = (q.Severity ?? "info").Trim().ToLowerInvariant() switch
            {
                "danger" or "critical" => "KoDangerBrush",
                "warning" => "KoWarningBrush",
                _ => "KoInfoBrush",
            };
            var softBgKey = (q.Severity ?? "info").Trim().ToLowerInvariant() switch
            {
                "danger" or "critical" => "KoDangerSoftBrush",
                "warning" => "KoWarningSoftBrush",
                _ => "KoInfoSoftBrush",
            };

            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var textStack = new StackPanel { Spacing = 1 };
            textStack.Children.Add(new TextBlock
            {
                Text = q.Title,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            if (!string.IsNullOrWhiteSpace(q.Description))
            {
                textStack.Children.Add(new TextBlock
                {
                    Text = q.Description,
                    FontSize = 11,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
            }

            var badge = new Border
            {
                Padding = new Thickness(8, 2, 8, 2),
                CornerRadius = new CornerRadius(10),
                Background = BrushOf(softBgKey),
                VerticalAlignment = VerticalAlignment.Center,
                Child = CreateTabularText(q.Count.ToString("N0", CultureInfo.InvariantCulture), 11, BrushOf(toneBrushKey), FontWeights.SemiBold),
            };

            Grid.SetColumn(textStack, 0);
            Grid.SetColumn(badge, 1);
            row.Children.Add(textStack);
            row.Children.Add(badge);

            var route = string.IsNullOrWhiteSpace(q.EffectiveDesktopRoute) ? "administration" : q.EffectiveDesktopRoute;
            var btn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(10, 7, 10, 7),
                CornerRadius = new CornerRadius(6),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1),
                Content = row,
            };
            btn.Click += (_, _) => NavigateToRoute(route);
            stack.Children.Add(btn);
        }

        return BuildCardWithHeader("OPERATIONAL ACTION QUEUES", "Active technical incidents & security items", stack);
    }

    private Button CreateItSegmentButton(string label, bool isActive, Action onClick)
    {
        var btn = new Button
        {
            Height = 24,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(5),
            Background = isActive ? BrushOf("CardBackgroundFillColorDefaultBrush") : new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
            BorderBrush = isActive ? BrushOf("KoHairlineBorderBrush") : new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
            BorderThickness = new Thickness(1),
            Content = new TextBlock
            {
                Text = label,
                FontSize = 11,
                FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = BrushOf(isActive ? "TextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush"),
            },
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private void UpdateItChipStyles(Dictionary<string, (Button Button, TextBlock Label)> chips, string activeKey)
    {
        foreach (var (key, pair) in chips)
        {
            var active = string.Equals(key, activeKey, StringComparison.OrdinalIgnoreCase);
            pair.Button.Background = active ? BrushOf("KoSurfaceSubtleBrush") : new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
            pair.Button.BorderBrush = BrushOf(active ? "KoBrandAccentBrush" : "KoHairlineBorderBrush");
            pair.Label.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            pair.Label.Foreground = BrushOf(active ? "TextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush");
        }
    }

    private static string FormatCompactVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var clean = raw.Trim();
        if (string.Equals(clean, "Previous build", StringComparison.OrdinalIgnoreCase))
        {
            return clean;
        }

        // Strip long build metadata like +sha.641fc9d0ca28 while preserving full string in tooltip
        var plusIdx = clean.IndexOf('+');
        if (plusIdx > 0)
        {
            clean = clean[..plusIdx];
        }

        clean = clean.TrimStart('v', 'V');
        return string.IsNullOrEmpty(clean) ? string.Empty : $"v{clean}";
    }

    private static string BuildInitials(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "?";
        var parts = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 1) return parts[0][..Math.Min(2, parts[0].Length)].ToUpperInvariant();
        return $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[^1][0])}";
    }

    private static string FormatItSyncTime(string? isoTimestamp)
    {
        if (!string.IsNullOrWhiteSpace(isoTimestamp) && DateTimeOffset.TryParse(isoTimestamp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
        {
            return dto.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        }

        return DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
    }

    private static string FormatItAuditEventTitle(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "System Activity";
        var trimmed = raw.Trim();
        // If already human-formatted (contains spaces and mixed case), keep verbatim
        if (trimmed.Contains(' ') && !trimmed.Contains('_'))
        {
            return trimmed;
        }

        var normalized = trimmed.Replace('_', ' ').Replace('-', ' ');
        return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(normalized.ToLowerInvariant());
    }

    private static string FormatItAuditTime(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "—";
        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
        {
            var local = dto.ToLocalTime();
            var diff = DateTimeOffset.Now - local;
            if (diff.TotalSeconds is >= -60 and < 90) return "Just now";
            if (diff.TotalMinutes is >= 1 and < 60) return $"{(int)diff.TotalMinutes}m ago";
            if (diff.TotalHours is >= 1 and < 24) return $"{(int)diff.TotalHours}h ago";
            return local.ToString("MMM d, HH:mm", CultureInfo.InvariantCulture);
        }

        return raw;
    }
}
