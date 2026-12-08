using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Theming;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace KoAkademyDesktop.Views.Academics;

public sealed partial class AcademicsPage : Page
{
    private readonly AdminWorkspaceService _workspaceService;
    private readonly AppSessionContext _session;
    private bool _showingClasses = true;
    private List<ClassItemDto> _classes = [];
    private List<FacultyItemDto> _faculty = [];
    private CancellationTokenSource? _searchDebounceCts;

    public AcademicsPage()
    {
        InitializeComponent();

        _workspaceService = App.Services.GetRequiredService<AdminWorkspaceService>();
        _session = App.Services.GetRequiredService<AppSessionContext>();

        EnterpriseVisualHelper.AttachSmoothOpacityTransition(AcademicsListView, 170);

        Loaded += AcademicsPage_Loaded;
        Unloaded += AcademicsPage_Unloaded;
        ActualThemeChanged += AcademicsPage_ActualThemeChanged;
    }

    private Brush BrushOf(string key) => ThemeBrushHelper.GetBrush(this, key);

    private void AcademicsPage_ActualThemeChanged(FrameworkElement sender, object args)
    {
        RenderTable();
    }

    private async void AcademicsPage_Loaded(object sender, RoutedEventArgs e)
    {
        _session.ContextChanged += Session_ContextChanged;
        SubtitleText.Text = $"{_session.ActiveSchoolDisplay} · {_session.ActiveTermDisplay}";
        await LoadDataAsync();
    }

    private void AcademicsPage_Unloaded(object sender, RoutedEventArgs e)
    {
        _searchDebounceCts?.Cancel();
        _session.ContextChanged -= Session_ContextChanged;
    }

    private void Session_ContextChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(async () =>
        {
            SubtitleText.Text = $"{_session.ActiveSchoolDisplay} · {_session.ActiveTermDisplay}";
            await LoadDataAsync();
        });
    }

    private async void AcademicsSelectorBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!IsLoaded) return;

        var wantClasses = sender.SelectedItem?.Tag?.ToString() != "faculty";
        if (wantClasses == _showingClasses)
        {
            return;
        }

        _showingClasses = wantClasses;
        Col0Header.Text = _showingClasses ? "SUBJECT & SECTION" : "FACULTY MEMBER";
        Col1Header.Text = _showingClasses ? "SCHEDULE" : "DEPARTMENT";
        Col2Header.Text = _showingClasses ? "CAPACITY" : "TEACHING LOAD";
        await LoadDataAsync(isSoftRefresh: true);
    }

    private async Task LoadDataAsync(bool isSoftRefresh = false, CancellationToken ct = default)
    {
        if (isSoftRefresh)
        {
            SearchProgressBar.Visibility = Visibility.Visible;
            AcademicsListView.Opacity = 0.62;
        }
        else
        {
            LoadingRing.IsActive = true;
            LoadingRing.Visibility = Visibility.Visible;
            EmptyStateText.Visibility = Visibility.Collapsed;
        }

        if (_showingClasses)
        {
            var res = await _workspaceService.GetClassesAsync(SearchBox.Text, ct);
            if (ct.IsCancellationRequested) return;
            _classes = res.IsSuccess && res.Data is not null ? res.Data : [];
            CountText.Text = $"{_classes.Count:N0} {(_classes.Count == 1 ? "section" : "sections")}";
        }
        else
        {
            var res = await _workspaceService.GetFacultyAsync(SearchBox.Text, ct);
            if (ct.IsCancellationRequested) return;
            _faculty = res.IsSuccess && res.Data is not null ? res.Data : [];
            CountText.Text = $"{_faculty.Count:N0} faculty";
        }

        SearchProgressBar.Visibility = Visibility.Collapsed;
        LoadingRing.IsActive = false;
        LoadingRing.Visibility = Visibility.Collapsed;

        RenderTable();
        AcademicsListView.Opacity = 1.0;
    }

    private void RenderTable()
    {
        AcademicsListView.Items.Clear();
        var query = SearchBox.Text.Trim();
        var monoFont = new FontFamily("Cascadia Mono, Consolas");

        if (_showingClasses)
        {
            foreach (var cls in _classes)
            {
                var accentKey = cls.FillPercent >= 95
                    ? "KoDangerBrush"
                    : (cls.FillPercent >= 80 ? "KoWarningBrush" : "KoSuccessBrush");

                var wrapper = new Border
                {
                    BorderBrush = BrushOf("KoHairlineBorderBrush"),
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Padding = new Thickness(0, 7, 0, 7),
                };

                var row = new Grid { ColumnSpacing = 16 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.6, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(180) });

                var leftGrid = new Grid { ColumnSpacing = 10 };
                leftGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                leftGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                leftGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var strip = new Border
                {
                    Width = 3,
                    Height = 30,
                    CornerRadius = new CornerRadius(2),
                    VerticalAlignment = VerticalAlignment.Center,
                    Background = BrushOf(accentKey),
                };

                var codeBadge = EnterpriseVisualHelper.CreateProgramBadge(this, cls.SubjectCode, query);
                codeBadge.VerticalAlignment = VerticalAlignment.Center;

                var titleStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
                titleStack.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, cls.SubjectTitle, query, fontSize: 13, baseWeight: FontWeights.SemiBold));
                titleStack.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, cls.Subtitle, query, fontSize: 11.5, defaultFgKey: "TextFillColorSecondaryBrush"));

                Grid.SetColumn(strip, 0);
                Grid.SetColumn(codeBadge, 1);
                Grid.SetColumn(titleStack, 2);
                leftGrid.Children.Add(strip);
                leftGrid.Children.Add(codeBadge);
                leftGrid.Children.Add(titleStack);

                var mid = EnterpriseVisualHelper.BuildHighlightedText(this, cls.ScheduleSummary, query, fontSize: 12.5, defaultFgKey: "TextFillColorSecondaryBrush");
                mid.VerticalAlignment = VerticalAlignment.Center;

                var right = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 5 };
                right.Children.Add(new TextBlock
                {
                    Text = $"{cls.CapacityLabel} seats",
                    HorizontalAlignment = HorizontalAlignment.Right,
                    FontSize = 11.5,
                    FontWeight = FontWeights.SemiBold,
                    FontFamily = monoFont,
                    Foreground = BrushOf(cls.FillPercent >= 95 ? "KoDangerBrush" : "TextFillColorPrimaryBrush"),
                });
                right.Children.Add(EnterpriseVisualHelper.CreateMiniBar(this, cls.FillPercent, accentKey, width: 120));

                Grid.SetColumn(leftGrid, 0);
                Grid.SetColumn(mid, 1);
                Grid.SetColumn(right, 2);
                row.Children.Add(leftGrid);
                row.Children.Add(mid);
                row.Children.Add(right);

                wrapper.Child = row;
                AcademicsListView.Items.Add(wrapper);
            }

            EmptyStateText.Visibility = _classes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            foreach (var fac in _faculty)
            {
                var wrapper = new Border
                {
                    BorderBrush = BrushOf("KoHairlineBorderBrush"),
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Padding = new Thickness(0, 7, 0, 7),
                };

                var row = new Grid { ColumnSpacing = 16 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.6, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(180) });

                var identity = new Grid { ColumnSpacing = 10 };
                identity.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                identity.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                identity.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var strip = new Border
                {
                    Width = 3,
                    Height = 30,
                    CornerRadius = new CornerRadius(2),
                    VerticalAlignment = VerticalAlignment.Center,
                    Background = BrushOf("KoInfoBrush"),
                };

                var avatar = new PersonPicture { Width = 30, Height = 30, DisplayName = fac.FullName, VerticalAlignment = VerticalAlignment.Center };
                var left = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
                left.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, fac.FullName, query, fontSize: 13, baseWeight: FontWeights.SemiBold));
                left.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, fac.Email, query, fontSize: 11.5, defaultFgKey: "TextFillColorSecondaryBrush"));

                Grid.SetColumn(strip, 0);
                Grid.SetColumn(avatar, 1);
                Grid.SetColumn(left, 2);
                identity.Children.Add(strip);
                identity.Children.Add(avatar);
                identity.Children.Add(left);
                Grid.SetColumn(identity, 0);
                row.Children.Add(identity);

                var dept = EnterpriseVisualHelper.BuildHighlightedText(this, fac.Subtitle, query, fontSize: 12.5, defaultFgKey: "TextFillColorSecondaryBrush");
                dept.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(dept, 1);
                row.Children.Add(dept);

                var badge = new Border
                {
                    Padding = new Thickness(8, 2, 8, 3),
                    CornerRadius = new CornerRadius(4),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                    Background = BrushOf("KoInfoSoftBrush"),
                    Child = new TextBlock
                    {
                        Text = fac.LoadLabel,
                        FontSize = 11.5,
                        FontWeight = FontWeights.SemiBold,
                        FontFamily = monoFont,
                        Foreground = BrushOf("KoInfoBrush"),
                    },
                };
                Grid.SetColumn(badge, 2);
                row.Children.Add(badge);

                wrapper.Child = row;
                AcademicsListView.Items.Add(wrapper);
            }

            EmptyStateText.Visibility = _faculty.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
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
}
