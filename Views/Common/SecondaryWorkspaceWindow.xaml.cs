using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Theming;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Windows.Graphics;
using Windows.UI;

namespace KoAkademyDesktop.Views.Common;

public sealed partial class SecondaryWorkspaceWindow : Window
{
    private readonly ThemeService _themeService;
    private readonly AppBrandingService _brandingService;
    private readonly string _routeTag;
    private readonly string _tabGlyph;
    private readonly string _tabTitle;
    private Type _currentPageType;
    private object? _currentParameter;

    public SecondaryWorkspaceWindow(
        string routeTag,
        Type pageType,
        object? parameter,
        string tabTitle,
        string tabGlyph)
    {
        InitializeComponent();

        _themeService = App.Services.GetRequiredService<ThemeService>();
        _brandingService = App.Services.GetRequiredService<AppBrandingService>();
        _routeTag = routeTag;
        _currentPageType = pageType;
        _currentParameter = parameter;
        _tabTitle = tabTitle;
        _tabGlyph = tabGlyph;

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(SecondaryTitleBar);

        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        }

        AppWindow.Resize(new SizeInt32(1180, 780));
        ApplyBranding();
        _themeService.RegisterSecondaryWindow(this);

        _themeService.AppearanceChanged += ThemeService_AppearanceChanged;
        _brandingService.BrandingChanged += BrandingService_BrandingChanged;
        RootGrid.ActualThemeChanged += RootGrid_ActualThemeChanged;
        Closed += SecondaryWorkspaceWindow_Closed;

        SecondaryFrame.Navigate(pageType, parameter);
    }

    public event Action<string, Type, object?, string, string>? DockRequested;

    private void ApplyBranding()
    {
        var appName = _brandingService.CurrentAppName;
        Title = $"{_tabTitle} · {appName}";
        WindowHeaderTitle.Text = $"{_tabTitle} · {appName}";

        var icoPath = !string.IsNullOrWhiteSpace(_brandingService.CurrentIconIcoPath)
            ? _brandingService.CurrentIconIcoPath
            : Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(icoPath))
        {
            try
            {
                AppWindow.SetIcon(icoPath);
            }
            catch
            {
            }
        }

        if (_brandingService.HasCustomIcon && !string.IsNullOrWhiteSpace(_brandingService.CurrentIconPngPath))
        {
            try
            {
                BrandImage.Source = new BitmapImage
                {
                    CreateOptions = BitmapCreateOptions.IgnoreImageCache,
                    UriSource = new Uri(_brandingService.CurrentIconPngPath),
                };
                BrandImage.Visibility = Visibility.Visible;
                FallbackBadge.Visibility = Visibility.Collapsed;
                return;
            }
            catch
            {
            }
        }

        BrandImage.Source = null;
        BrandImage.Visibility = Visibility.Collapsed;
        FallbackBadge.Visibility = Visibility.Visible;
        FallbackGlyph.Text = _brandingService.CurrentBrandInitial;
    }

    private void ApplyTheme()
    {
        RootGrid.RequestedTheme = _themeService.CurrentTheme switch
        {
            AppThemePreference.Light => ElementTheme.Light,
            AppThemePreference.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
        UpdateCaptionColors(RootGrid.ActualTheme);
    }

    private void UpdateCaptionColors(ElementTheme actualTheme)
    {
        if (!AppWindowTitleBar.IsCustomizationSupported())
        {
            return;
        }

        var tb = AppWindow.TitleBar;
        tb.ButtonBackgroundColor = Colors.Transparent;
        tb.ButtonInactiveBackgroundColor = Colors.Transparent;
        if (actualTheme == ElementTheme.Dark)
        {
            tb.ButtonForegroundColor = Colors.White;
            tb.ButtonHoverForegroundColor = Colors.White;
            tb.ButtonHoverBackgroundColor = Color.FromArgb(24, 255, 255, 255);
            tb.ButtonPressedBackgroundColor = Color.FromArgb(40, 255, 255, 255);
            tb.ButtonInactiveForegroundColor = Color.FromArgb(140, 255, 255, 255);
        }
        else
        {
            tb.ButtonForegroundColor = Color.FromArgb(255, 24, 24, 27);
            tb.ButtonHoverForegroundColor = Colors.Black;
            tb.ButtonHoverBackgroundColor = Color.FromArgb(16, 0, 0, 0);
            tb.ButtonPressedBackgroundColor = Color.FromArgb(28, 0, 0, 0);
            tb.ButtonInactiveForegroundColor = Color.FromArgb(120, 24, 24, 27);
        }
    }

    private void ThemeService_AppearanceChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(ApplyTheme);
    }

    private void BrandingService_BrandingChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(ApplyBranding);
    }

    private void RootGrid_ActualThemeChanged(FrameworkElement sender, object args)
    {
        if (_themeService.IsRefreshingTheme)
        {
            return;
        }

        UpdateCaptionColors(sender.ActualTheme);
    }

    private void SecondaryFrame_Navigated(object sender, NavigationEventArgs e)
    {
        _currentPageType = e.SourcePageType;
        _currentParameter = e.Parameter;
        SecondaryTitleBar.IsBackButtonVisible = SecondaryFrame.CanGoBack;
        if (e.Content is FrameworkElement navigatedPage)
        {
            DispatcherQueue.TryEnqueue(() => SemanticIconHelper.EnhanceVisualTree(navigatedPage));
        }
    }

    private void SecondaryTitleBar_BackRequested(TitleBar sender, object args)
    {
        if (SecondaryFrame.CanGoBack)
        {
            SecondaryFrame.GoBack();
            SecondaryTitleBar.IsBackButtonVisible = SecondaryFrame.CanGoBack;
        }
    }

    private void DockBackButton_Click(object sender, RoutedEventArgs e)
    {
        DockRequested?.Invoke(_routeTag, _currentPageType, _currentParameter, _tabTitle, _tabGlyph);
        Close();
    }

    private void SecondaryWorkspaceWindow_Closed(object sender, WindowEventArgs args)
    {
        _themeService.UnregisterSecondaryWindow(this);
        _themeService.AppearanceChanged -= ThemeService_AppearanceChanged;
        _brandingService.BrandingChanged -= BrandingService_BrandingChanged;
        RootGrid.ActualThemeChanged -= RootGrid_ActualThemeChanged;
    }
}
