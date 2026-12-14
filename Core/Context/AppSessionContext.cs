using CommunityToolkit.Mvvm.ComponentModel;
using KoAkademyDesktop.Core.Models;

namespace KoAkademyDesktop.Core.Context;

public sealed partial class AppSessionContext : ObservableObject
{
    [ObservableProperty]
    public partial bool IsAuthenticated { get; set; }

    [ObservableProperty]
    public partial bool IsDemoPreview { get; set; }

    [ObservableProperty]
    public partial ServerProfile? ActiveServer { get; set; }

    [ObservableProperty]
    public partial string? AccessToken { get; set; }

    [ObservableProperty]
    public partial DesktopUserDto? User { get; set; }

    [ObservableProperty]
    public partial DesktopBrandingDto? Branding { get; set; }

    [ObservableProperty]
    public partial DesktopContextDto? Context { get; set; }

    [ObservableProperty]
    public partial List<DeskOptionDto> Desks { get; set; } = [];

    [ObservableProperty]
    public partial string? DefaultDeskId { get; set; }

    [ObservableProperty]
    public partial DesktopModulesDto? Modules { get; set; }

    [ObservableProperty]
    public partial SidebarCountsDto? SidebarCounts { get; set; }

    [ObservableProperty]
    public partial ConnectionState ConnectionState { get; set; } = ConnectionState.Disconnected;

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = "Not signed in";

    [ObservableProperty]
    public partial string? BannerMessage { get; set; }

    [ObservableProperty]
    public partial DateTimeOffset? LastSyncedAt { get; set; }

    public bool IsHistoricalTerm => Context?.IsHistoricalTerm ?? false;

    public string ActiveTermDisplay =>
        Context is null
            ? "Select Term"
            : $"SY {Context.SchoolYearString} · {Context.SemesterLabel}";

    public string ActiveSchoolDisplay =>
        Context?.CurrentSchool is not null
            ? (string.IsNullOrWhiteSpace(Context.CurrentSchool.Code)
                ? Context.CurrentSchool.Name
                : $"{Context.CurrentSchool.Name} ({Context.CurrentSchool.Code})")
            : (Branding?.OrganizationShortName ?? "All Campuses");

    public string EnvironmentBadge =>
        IsDemoPreview
            ? "PREVIEW"
            : (Branding?.Environment?.ToUpperInvariant() switch
            {
                "LOCAL" => "LOCAL",
                "STAGING" => "STAGING",
                "DEMO" => "DEMO",
                "PRODUCTION" => string.Empty,
                var env when !string.IsNullOrWhiteSpace(env) => env,
                _ => ActiveServer?.EnvironmentTag?.ToUpperInvariant() ?? string.Empty,
            });

    public event EventHandler? SessionChanged;
    public event EventHandler? ContextChanged;

    public void ApplyBootstrap(
        DesktopBootstrapData data,
        ServerProfile server,
        string token,
        ConnectionState initialState = ConnectionState.Connected,
        string? customStatusMessage = null,
        DateTimeOffset? syncedAt = null)
    {
        var wasAuthenticated = IsAuthenticated && !IsDemoPreview;

        ActiveServer = server;
        AccessToken = token;
        IsDemoPreview = false;
        User = data.User;
        Branding = data.Branding;
        Context = data.Context;
        Desks = data.Desks;
        DefaultDeskId = data.DefaultDeskId;
        Modules = data.Modules;
        SidebarCounts = data.SidebarCounts;
        IsAuthenticated = true;
        ConnectionState = initialState;
        LastSyncedAt = syncedAt ?? DateTimeOffset.Now;
        StatusMessage = !string.IsNullOrWhiteSpace(customStatusMessage)
            ? customStatusMessage
            : $"Connected to {server.Name}";
        BannerMessage = data.Context.IsHistoricalTerm
            ? $"Viewing historical term (SY {data.Context.SchoolYearString} · {data.Context.SemesterLabel}). Switch back to the active term before entering live records."
            : null;

        NotifyComputedProperties();
        if (!wasAuthenticated)
        {
            SessionChanged?.Invoke(this, EventArgs.Empty);
        }

        ContextChanged?.Invoke(this, EventArgs.Empty);
    }

    public void MarkOffline(string statusMessage)
    {
        if (!IsAuthenticated || IsDemoPreview)
        {
            return;
        }

        ConnectionState = ConnectionState.Offline;
        StatusMessage = statusMessage;
        ContextChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ApplyContextUpdate(DesktopContextDto updatedContext, SidebarCountsDto updatedCounts)
    {
        Context = updatedContext;
        SidebarCounts = updatedCounts;
        LastSyncedAt = DateTimeOffset.Now;
        ConnectionState = IsDemoPreview ? ConnectionState.DemoPreview : ConnectionState.Connected;
        BannerMessage = updatedContext.IsHistoricalTerm
            ? $"Viewing historical term (SY {updatedContext.SchoolYearString} · {updatedContext.SemesterLabel}). Switch back to the active term before entering live records."
            : null;

        NotifyComputedProperties();
        ContextChanged?.Invoke(this, EventArgs.Empty);
    }

    public void UpdateCurrentUserProfile(string name, string email, string? avatarUrl)
    {
        if (User is null)
        {
            return;
        }

        User = User with
        {
            Name = string.IsNullOrWhiteSpace(name) ? User.Name : name.Trim(),
            Email = string.IsNullOrWhiteSpace(email) ? User.Email : email.Trim(),
            AvatarUrl = avatarUrl,
        };

        ContextChanged?.Invoke(this, EventArgs.Empty);
    }

    public void EnterDemoPreview(ServerProfile server)
    {
        ActiveServer = server;
        AccessToken = null;
        IsDemoPreview = true;
        User = new DesktopUserDto(
            Id: 1,
            Name: "Dr. Elena Reyes",
            Email: "registrar@koakademy.edu",
            Role: "super_admin",
            RoleLabel: "Super Administrator",
            AvatarUrl: null,
            CanAccessAllOrganizations: true,
            Permissions: ["*"]);
        var previewAppName = server.EffectiveAppName;
        var previewShortName = !string.IsNullOrWhiteSpace(server.BrandingShortName)
            ? server.BrandingShortName!
            : (previewAppName.Length <= 4 ? previewAppName.ToUpperInvariant() : "KOA");
        Branding = new DesktopBrandingDto(
            AppName: previewAppName,
            AppShortName: previewShortName,
            OrganizationName: previewAppName == "KoAkademy" ? "KoAkademy University System" : previewAppName,
            OrganizationShortName: previewAppName,
            LogoUrl: server.BrandingLogoUrl,
            ThemeColor: server.BrandingThemeColor ?? "#F59E0B",
            Currency: "PHP",
            Version: "2.4.0",
            Environment: "preview");
        var sas = new SchoolSummaryDto(1, "School of Arts & Sciences", "SAS", true, 6, 48);
        var coe = new SchoolSummaryDto(2, "College of Engineering", "COE", true, 5, 39);
        var cba = new SchoolSummaryDto(3, "School of Business", "SBA", true, 4, 27);
        Context = new DesktopContextDto(
            CurrentSchoolId: 1,
            CurrentSchool: sas,
            AccessibleSchools: [sas, coe, cba],
            Semester: 1,
            SemesterLabel: "1st Semester",
            SchoolYearStart: 2025,
            SchoolYearString: "2025 - 2026",
            InstitutionSemester: 1,
            InstitutionSchoolYearStart: 2025,
            IsHistoricalTerm: false,
            AvailableSemesters:
            [
                new SemesterOptionDto(1, "1st Semester"),
                new SemesterOptionDto(2, "2nd Semester"),
            ],
            AvailableSchoolYears:
            [
                new SchoolYearOptionDto(2023, "2023 - 2024"),
                new SchoolYearOptionDto(2024, "2024 - 2025"),
                new SchoolYearOptionDto(2025, "2025 - 2026"),
                new SchoolYearOptionDto(2026, "2026 - 2027"),
            ]);
        Desks =
        [
            new DeskOptionDto("executive", "Executive Desk", "Institutional enrollment, tuition collection, and campus health", null),
            new DeskOptionDto("registrar", "Registrar Desk", "Admissions queue, head-dept verification, holds, and clearances", null),
            new DeskOptionDto("accounting", "Accounting & Cashier Desk", "Daily collections, payment posting, and tuition update requests", null),
            new DeskOptionDto("academic", "Academic Desk", "Sections, faculty load, curriculum, and room schedules", null),
            new DeskOptionDto("student-affairs", "Student Affairs Desk", "Student welfare, clearances, holds, and campus engagement", null),
            new DeskOptionDto("hr", "Human Resources Desk", "Faculty staffing, department rosters, and personnel compliance", null),
            new DeskOptionDto("it-admin", "IT & System Desk", "Live presence, background queues, observability, and audit trails", null),
        ];
        DefaultDeskId = "executive";
        Modules = new DesktopModulesDto(
            Library: true,
            Inventory: true,
            Cashier: true,
            Announcements: true,
            MedicalRecords: true,
            NotificationCenter: true,
            EnterpriseReporting: true,
            AiAssistant: true);
        SidebarCounts = new SidebarCountsDto(
            Students: 1248,
            Enrollments: 28,
            Faculties: 84,
            Users: 114,
            Classes: 158,
            Rooms: 42,
            Departments: 15,
            UnreadNotifications: 5);
        IsAuthenticated = true;
        ConnectionState = ConnectionState.DemoPreview;
        LastSyncedAt = DateTimeOffset.Now;
        StatusMessage = "Offline UI Preview Mode";
        BannerMessage = "Preview Mode — Sign in to a running KoAkademy server to load live institutional data.";

        NotifyComputedProperties();
        SessionChanged?.Invoke(this, EventArgs.Empty);
        ContextChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SignOut()
    {
        IsAuthenticated = false;
        IsDemoPreview = false;
        AccessToken = null;
        User = null;
        Context = null;
        Desks = [];
        DefaultDeskId = null;
        Modules = null;
        SidebarCounts = null;
        ConnectionState = ConnectionState.Disconnected;
        StatusMessage = "Signed out";
        BannerMessage = null;
        LastSyncedAt = null;

        NotifyComputedProperties();
        SessionChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool IsSystemAdmin =>
        User?.Role is "developer" or "super_admin" or "admin";

    public bool CanAccessDomain(string domainKey)
    {
        if (!IsAuthenticated || User is null)
        {
            return false;
        }

        if (IsSystemAdmin)
        {
            return true;
        }

        var role = User.Role;
        return domainKey switch
        {
            "desks" => true,
            "academics" => role is "registrar" or "assistant_registrar" or "dean" or "associate_dean"
                or "department_head" or "program_chair" or "president" or "vice_president",
            "finance" => role is "cashier" or "accounting_officer" or "bursar_officer" or "president" or "vice_president",
            "campus" => role is "hr_manager" or "dean" or "associate_dean" or "department_head"
                or "student_affairs_officer" or "administrative_assistant" or "president" or "vice_president",
            "extensions" => true,
            "system" => role is "it_support",
            _ => true,
        };
    }

    private void NotifyComputedProperties()
    {
        OnPropertyChanged(nameof(IsHistoricalTerm));
        OnPropertyChanged(nameof(ActiveTermDisplay));
        OnPropertyChanged(nameof(ActiveSchoolDisplay));
        OnPropertyChanged(nameof(EnvironmentBadge));
        OnPropertyChanged(nameof(IsSystemAdmin));
    }
}
