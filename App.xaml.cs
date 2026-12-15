using System.Net;
using System.Runtime.InteropServices;
using KoAkademyDesktop.Core.Branding;
using KoAkademyDesktop.Core.Context;
using Windows.ApplicationModel;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Auth;
using KoAkademyDesktop.Services.Documents;
using KoAkademyDesktop.Services.Finance;
using KoAkademyDesktop.Services.Hardware;
using KoAkademyDesktop.Services.Notifications;
using KoAkademyDesktop.Services.Resilience;
using KoAkademyDesktop.Services.Search;
using KoAkademyDesktop.Services.Security;
using KoAkademyDesktop.Services.Shell;
using KoAkademyDesktop.Services.Sync;
using KoAkademyDesktop.Services.Theming;
using KoAkademyDesktop.Services.Updates;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;

namespace KoAkademyDesktop;

public partial class App : Application
{
    private Window? _window;

    public static IServiceProvider Services { get; private set; } = null!;

    public static MainWindow? MainWindowInstance { get; private set; }

    public App()
    {
        InitializeComponent();
        Services = ConfigureServices();
    }

    private static ServiceProvider ConfigureServices()
    {
        var services = new ServiceCollection();

        services.AddSingleton<AppSessionContext>();
        services.AddSingleton<CredentialVaultService>();
        services.AddSingleton<ServerProfileService>();
        services.AddSingleton<SecureConnectionService>();
        services.AddSingleton<DesktopEtagCache>();
        services.AddTransient<SecureApiDelegatingHandler>();
        services.AddTransient<ConditionalGetEtagHandler>();
        services.AddSingleton<LocalResilienceStore>();
        services.AddSingleton<LocalMirrorStore>();
        services.AddSingleton<OfflineStudentSyncService>();
        services.AddSingleton<WorkstationActivityService>();
        services.AddSingleton<DesktopSocialOAuthService>();
        services.AddSingleton<ThemeService>();

        services.AddHttpClient<KoAkademyApiClient>()
            .ConfigurePrimaryHttpMessageHandler(sp => sp.GetRequiredService<SecureConnectionService>().GetSharedSocketsHandler())
            .AddHttpMessageHandler<SecureApiDelegatingHandler>()
            .AddHttpMessageHandler<ConditionalGetEtagHandler>()
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        services.AddHttpClient<AdminWorkspaceService>()
            .ConfigurePrimaryHttpMessageHandler(sp => sp.GetRequiredService<SecureConnectionService>().GetSharedSocketsHandler())
            .AddHttpMessageHandler<SecureApiDelegatingHandler>()
            .AddHttpMessageHandler<ConditionalGetEtagHandler>()
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        services.AddHttpClient<AdminDashboardService>()
            .ConfigurePrimaryHttpMessageHandler(sp => sp.GetRequiredService<SecureConnectionService>().GetSharedSocketsHandler())
            .AddHttpMessageHandler<SecureApiDelegatingHandler>()
            .AddHttpMessageHandler<ConditionalGetEtagHandler>()
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        services.AddHttpClient<AdminReportingService>()
            .ConfigurePrimaryHttpMessageHandler(sp => sp.GetRequiredService<SecureConnectionService>().GetSharedSocketsHandler())
            .AddHttpMessageHandler<SecureApiDelegatingHandler>()
            .AddHttpMessageHandler<ConditionalGetEtagHandler>()
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        services.AddHttpClient<StudentManagementService>()
            .ConfigurePrimaryHttpMessageHandler(sp => sp.GetRequiredService<SecureConnectionService>().GetSharedSocketsHandler())
            .AddHttpMessageHandler<SecureApiDelegatingHandler>()
            .AddHttpMessageHandler<ConditionalGetEtagHandler>()
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        services.AddHttpClient(nameof(OfflineStudentSyncService))
            .ConfigurePrimaryHttpMessageHandler(sp => sp.GetRequiredService<SecureConnectionService>().GetSharedSocketsHandler())
            .AddHttpMessageHandler<SecureApiDelegatingHandler>()
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        services.AddHttpClient<EnrollmentManagementService>()
            .ConfigurePrimaryHttpMessageHandler(sp => sp.GetRequiredService<SecureConnectionService>().GetSharedSocketsHandler())
            .AddHttpMessageHandler<SecureApiDelegatingHandler>()
            .AddHttpMessageHandler<ConditionalGetEtagHandler>()
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        services.AddHttpClient<ClassManagementService>()
            .ConfigurePrimaryHttpMessageHandler(sp => sp.GetRequiredService<SecureConnectionService>().GetSharedSocketsHandler())
            .AddHttpMessageHandler<SecureApiDelegatingHandler>()
            .AddHttpMessageHandler<ConditionalGetEtagHandler>()
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        services.AddHttpClient<DesktopDocumentService>()
            .ConfigurePrimaryHttpMessageHandler(sp => sp.GetRequiredService<SecureConnectionService>().GetSharedSocketsHandler())
            .AddHttpMessageHandler<SecureApiDelegatingHandler>()
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        services.AddHttpClient<ProfileAccountService>()
            .ConfigurePrimaryHttpMessageHandler(sp => sp.GetRequiredService<SecureConnectionService>().GetSharedSocketsHandler())
            .AddHttpMessageHandler<SecureApiDelegatingHandler>()
            .AddHttpMessageHandler<ConditionalGetEtagHandler>()
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        services.AddHttpClient<GradingSettingsService>()
            .ConfigurePrimaryHttpMessageHandler(sp => sp.GetRequiredService<SecureConnectionService>().GetSharedSocketsHandler())
            .AddHttpMessageHandler<SecureApiDelegatingHandler>()
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        services.AddSingleton<DocumentOcrService>();
        services.AddHttpClient("GitHubUpdates");
        services.AddHttpClient("ServerBranding");
        services.AddHttpClient("RealtimeAuth", client =>
            {
                client.DefaultRequestVersion = HttpVersion.Version20;
                client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
            })
            .ConfigurePrimaryHttpMessageHandler(sp => sp.GetRequiredService<SecureConnectionService>().GetSharedSocketsHandler())
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        services.AddHttpClient("GlobalSearch", client => client.Timeout = TimeSpan.FromSeconds(12))
            .ConfigurePrimaryHttpMessageHandler(sp => sp.GetRequiredService<SecureConnectionService>().GetSharedSocketsHandler())
            .AddHttpMessageHandler<SecureApiDelegatingHandler>()
            .AddHttpMessageHandler<ConditionalGetEtagHandler>()
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        services.AddHttpClient("DeltaSync", client => client.Timeout = TimeSpan.FromSeconds(20))
            .ConfigurePrimaryHttpMessageHandler(sp => sp.GetRequiredService<SecureConnectionService>().GetSharedSocketsHandler())
            .AddHttpMessageHandler<SecureApiDelegatingHandler>()
            .AddHttpMessageHandler<ConditionalGetEtagHandler>()
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        services.AddSingleton<DeltaSyncService>();
        services.AddSingleton<GlobalQuickSearchService>();
        services.AddSingleton<AppBrandingService>();
        services.AddSingleton<DirectPrintService>();
        services.AddSingleton<BarcodeScannerService>();
        services.AddSingleton<CounterSoundService>();
        services.AddSingleton<CashierShiftService>();
        services.AddSingleton<SystemTrayService>();
        services.AddSingleton<RealtimeNotificationStreamClient>();
        services.AddSingleton<DesktopNotificationService>();
        services.AddSingleton<AppFeedbackService>();
        services.AddSingleton<IdleLockMonitorService>();
#if DEBUG
        services.AddSingleton(UpdateSimulationOptions.Resolve(Environment.GetCommandLineArgs()));
#else
        services.AddSingleton(new UpdateSimulationOptions(Enabled: false));
#endif
        services.AddSingleton<AppUpdateService>();
        services.AddSingleton<IAppUpdateService>(sp => sp.GetRequiredService<AppUpdateService>());
        services.AddSingleton<UpdateCheckCoordinator>();
        services.AddSingleton<AuthSessionService>();

        return services.BuildServiceProvider();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        TrySetProcessAppUserModelId();

        var idMakerStandalone = Environment.GetCommandLineArgs().Skip(1)
            .Any(arg => string.Equals(arg, IdMakerShortcutService.LaunchArgument, StringComparison.OrdinalIgnoreCase));
        var mainWindow = new MainWindow(idMakerStandalone);
        MainWindowInstance = mainWindow;
        _window = mainWindow;

        var themeService = Services.GetRequiredService<ThemeService>();
        themeService.AttachWindow(mainWindow);

        var brandingService = Services.GetRequiredService<AppBrandingService>();
        brandingService.AttachWindow(mainWindow);

        mainWindow.Activate();
    }

    private static void TrySetProcessAppUserModelId()
    {
        if (IsPackagedApp() || string.IsNullOrWhiteSpace(BrandConfig.Aumid))
        {
            return;
        }

        try
        {
            _ = SetCurrentProcessExplicitAppUserModelID(BrandConfig.Aumid);
        }
        catch
        {
            // Best-effort Windows shell AUMID binding.
        }
    }

    private static bool IsPackagedApp()
    {
        try
        {
            _ = Package.Current.Id;
            return true;
        }
        catch
        {
            return false;
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);
}
