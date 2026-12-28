# Changelog

All notable changes to **KoAkademy Desktop** are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [0.39.1] - 2026-12-28

### Fixed
- **Enrollment Options Loading Error (`EnrollmentManagementModels`, `StudentManagementModels`)**: Added an AOT-safe `FlexibleDoubleJsonConverter` for nullable/string numeric fee fields (`miscellaneous_fee`, `miscellaneous_fee_fallback`, `lec_per_unit`, `lab_per_unit`, and billing defaults) so `GET /api/v1/admin/enrollments/options` no longer fails with `"Unable to load enrollment options."` when a course or school has unconfigured fees returning `null`.

## [0.39.0] - 2026-12-27

### Changed
- **Revamped Windows Updater Dialog (`UpdateAvailableDialog`)**: Replaced nested gray boxes, raw filename labels, and monospace version badges with a clean Fluent 2 header, plain-language metadata subtitle (`From vX.Y.Z · Date · Size`), `What's new` section with an explicit `Release notes` link, 3-step live progress tracker (`Download` → `Verify` → `Install`), live MB downloaded/speed/ETA readout, state-aware buttons (`Update now`, `Downloading…`, `Cancel download`, single `Done` button on completion), and an auto-restart hint.
- **Friendlier Update Progress & Highlight Filtering (`AppUpdateService`, `UpdateSummaryFormatter`)**: Replaced raw installer filenames and SHA-256 jargon with concise human-readable stages (`Connecting to update server…`, `Downloading update…`, `Verifying update…`), throttled progress updates for smoother rendering, and filtered generic packaging/tagline boilerplate from release note highlights.

## [0.38.0] - 2026-12-26

### Added
- **Visual Program & Curriculum Picker (`CourseOptionCatalogParser.cs`, `StudentFormPage`)**: Replaced the flat `AutoSuggestBox` + `ComboBox` course dropdown on Student Creation with an inline Fluent 2 Selected Program Card, 1-click sibling track quick-switcher (`ABM` / `NON-ABM`), and a visual grouped Program & Curriculum browser flyout with automatic family grouping, newest-first curriculum sorting, `Latest curricula only` toggle, per-card legacy curriculum expansion, category filter pills (`Degree`, `Associate`, `SHS`, `TESDA`), and instant search.
- **Dismiss-All Toast Action (`AppFeedbackService.cs`, `InAppNotificationHost`)**: Added `DismissAll()` and a floating `Dismiss all (N)` pill when 3+ dismissible notifications are stacked.

### Changed
- **Fluent 2 Notification System Redesign (`InAppNotificationHost`, `MainWindow`)**: Redesigned floating in-app toasts with elevated `12px` `ThemeShadow` cards, `28×28` circular semantic icon badges, GPU-accelerated enter/exit and sibling reposition animations, inset `2px` hover-pausing countdown hairlines, swipe-right-to-dismiss with left rubber-band resistance, live theme repainting, and workspace-anchored placement above the status bar. Redesigned the TitleBar Notification Center flyout with unread pill, live connection indicator, native `ToggleButton` category filters, compact relative timestamps with full-date tooltips, independent per-item mark-as-read buttons, and a polished empty state.
- **Revamped Student Creation Form (`StudentFormPage`, `QuickCreateStudentDialog`)**: Consolidated single-student intake into a horizontal 4-step Fluent 2 studio (`Essentials`, `Family & Demographics`, `Education & Grants`, `Review & Notes`) with a sticky Live Student Card & Intake Checklist rail, drag-and-drop 1×1 photo support, dynamic Student Type adaptation (College/SHS/JHS/Elementary/TESDA), auto-clearing validation warnings, and visual polish on `QuickCreateStudentDialog`.

## [0.37.0] - 2026-12-17

### Added
- **Shared Fluent 2 Skeleton Loader (`SkeletonView.cs`, `DesignTokens.xaml`)**: Added Light/Dark skeleton brush tokens (`KoSkeletonBaseBrush`, `KoSkeletonStrongBrush`) and a reusable `SkeletonView` control with 17 layout-matched presets, GPU-composited staggered pulse animations, lazy visual-tree creation, automatic stop when hidden/unloaded, optional opaque backdrop, live theme switching, and reduced-motion support.

### Changed
- **Skeleton Loading States Across All Data-Fetching Pages**: Replaced full-page spinners and blank loading placeholders with layout-matched skeleton loaders across all 21 data-fetching pages (Dashboard, Reports & Exports, Classes & Faculty, Class Detail, Enrollments, Enrollment Detail/Edit/Create/Batch/Period/Waitlists, Students, Student Detail/Form/Documents Hub/Documents/Duplicates, Finance & Billing including POS tuition balances and payment history, Users & Access, Profile active devices, and Settings Grading Policy), while keeping background refreshes non-disruptive.

## [0.36.0] - 2026-12-16

### Added
- Dashboard desks refresh automatically and show when their data was last updated. Encrypted snapshots keep recent figures available during slow connections and outages.

### Changed
- Role dashboards put priority queues beside key metrics and trends, with faster load times as finance and enrollment details arrive independently.

## [0.35.0] - 2026-12-16

### Fixed
- **Windows File Explorer Save-As Picker (`DesktopFilePickerService.cs`, `DesktopFileSaveHelper.cs`)**: Replaced legacy WinRT `Windows.Storage.Pickers.FileSavePicker` and C# `[".ext"]` collection expressions with Windows App SDK `Microsoft.Windows.Storage.Pickers.FileSavePicker` using `XamlRoot.ContentIslandEnvironment.AppWindowId` and trim-safe `List<string>` filters so Save As works reliably across packaged MSIX, unpackaged, elevated Administrator, and popped-out windows.
- **Class Roster Excel Export (`ClassDetailPage.xaml.cs`, `ClassManagementModels.cs`, `AdminWorkspaceModels.cs`, `ClassRosterExcel.cs`)**: Enabled `JsonNumberHandling.AllowReadingFromString` on `ClassManagementJsonContext` and `AdminWorkspaceJsonContext` so Laravel `decimal:2` string grades deserialize cleanly for graded rosters, fixed strict `ReferenceEquals` session aborts, surfaced actionable error messages, and added XML declarations and multi-letter column support to generated `.xlsx` workbooks.
- **Reports & Exports CHED `.xlsx` Queue (`AdminReportingService.cs`, `ReportsPage.xaml.cs`)**: Prevented missing `/api/v1/active-jobs` 404 responses from wiping queued/completed CHED exports by falling back to `/api/v1/admin/reports/catalog`'s `active_jobs`, and prompted File Explorer Save As on CHED `.xlsx` downloads and tab CSV exports.
- **Consistent Save-As Prompts Across Desktop Exports**: Upgraded Class, Student, Enrollment, Document Preview, Activity Log, Settings Profile, and ID Maker export actions to prompt Windows File Explorer Save As with UTF-8 BOM CSV output and clean cancellation handling.

## [0.34.0] - 2026-12-15

### Fixed
- **Enrollment Intake, Edit, Batch & Term Propagation (`EnrollmentManagementService.cs`, `EnrollmentCreatePage.xaml.cs`, `EnrollmentEditPage.xaml.cs`, `EnrollmentBatchPage.xaml.cs`)**: Raised enrollment HTTP timeout to 90s, forwarded explicit `school_year` and `semester` parameters to student-context and section lookup endpoints, parsed full per-student batch execution results, preserved `₱0` miscellaneous fees, reloaded sections on program/semester changes, re-hydrated saved draft section schedules and timetables, wired `F5` refresh on `EnrollmentsPage`, and refreshed Period/Waitlist/Batch pages on campus or term switches.
- **Compound Schedule Day Parsing & Timetable Plotting (`ScheduleConflictEngine.cs`, `WeeklyTimetableControl.xaml.cs`)**: Added `ExpandDays()` to parse compact and delimited multi-day strings (`MWF`, `TTh`, `M/W/F`, `Mon, Wed`) consistently across both conflict detection and Mon–Sat weekly timetable block plotting.
- **SHS Grade 11/12 Support, Cashier Guardrails & Role Scoping (`QuickCreateStudentDialog.xaml`, `EnrollmentDetailPage.xaml.cs`, `EnrollmentBatchPage.xaml`)**: Added Grade 11 (SHS) and Grade 12 (SHS) support across Quick-Create Student, Batch Cohort, and Transfer year controls, restricted `Quick Enroll` to `super_admin`/`developer`, preserved cashier form state across theme changes, and enforced positive settlement and separate-fee receipt validation.
- **Assessment & Official Receipt PDF Accuracy (`EnrollmentAssessmentPdf.Institutional.cs`, `EnrollmentCounterPdf.cs`)**: Stamped cancelled assessments with a `CANCELLED / VOID` badge, suppressed `Discount (0%)` lines, surfaced `Total Payments Posted` whenever payments exist, and rendered itemized settlement breakdowns on official counter receipts.

## [0.33.0] - 2026-12-15

### Added
- **Dedicated IT & Operations NOC Telemetry Console (`AdminOverviewPage.ItMonitor.cs`)**: Replaced the standard 4-card desk template on the **IT & Monitor** desk with a dedicated Fluent 2 telemetry wall featuring a live NOC posture & runtime stack strip (`PHP`, `Laravel`, `DB`, `Cache`, `Queue`, `Session`, `WS`, memory, and a **Live 30s** auto-refresh toggle), 5 semantic vital instrument tiles, a **Multi-Platform Traffic & Adoption (7D)** studio with clickable series isolation (`All`, `Web`, `Mobile`, `Desktop`) and `Total Curve` switcher, an interactive searchable **Live Online Users Console** with Students/Faculty/Admins role-distribution bar and per-user client version pills, a **Client Fleet & Release Matrix** (`Latest` vs. `Update`), dual **Disk Used + MFA Active / Queue Health** ring gauges with failed-job diagnostics, and a severity-filtered **Live Security & Audit Stream**.
- **Native WinUI 3 Multi-Platform Stacked Bar Chart (`KoStackedPlatformChartControl`)**: Added a theme-reactive 3-platform stacked column chart (`Web` Emerald, `Mobile` Cobalt, `Desktop` Violet) in `KoDashboardCharts.cs` with daily bar totals, hover breakdowns, `Avg / Peak` readout, and automatic Y-axis rescaling when isolating a single platform.
- **First-Class Desktop Presence Telemetry & Reverb Presence Channel**: Attached `X-KoAkademy-App-Version` and `X-KoAkademy-App-Variant` headers in `SecureApiDelegatingHandler`, triggered immediate `/api/v1/auth/heartbeat` pings on connect, reconnect, and workstation unlock in `MainWindow`, joined Reverb's `presence-online-users` channel in `RealtimeNotificationStreamClient`, and added automatic `/api/v1/admin/presence` fallback enrichment plus 77 passing `AdminDashboardContracts.Tests` checks covering all telemetry DTOs and numeric IDs.

## [0.32.0] - 2026-12-15

### Added
- **Web-Portal-Matching Program/Course → Subject Assignment (`ClassDetailsEditorControl`, `AcademicsPage`, `ClassDetailPage`)**: Added a unified Fluent 2 class editor supporting College multi-select **Associated Programs / Courses** (`course_codes`) cascading into filtered multi-select **Associated Subjects** (`subject_ids`) with auto-generated editable `subject_code`, primary `subject_id`, unanimous year inference, and automatic fallback Year Level expansion for multi-year shared classes, plus **Senior High (SHS)** cascading **Track → Strand → Subject** and Grade Level pickers backed by `GET /api/v1/admin/records/classes-form-options` and `PATCH /api/v1/admin/records/classes/{classId}`.
- **Auditable Schedule & Class Change History (`ClassDetailPage`)**: Surfaced live server-side Spatie `activity_log` and `class_schedule_changes` records directly inside the Class Dossier's **Schedule & Class Audit History** panel (showing `Created`, `Updated`, and `Deleted` badges, actor, timestamp, and change summary) alongside `Associated Programs` / `SHS Track & Strand` metadata in the dossier header and right operational rail.
- **Redesigned Classes & Class Dossier Editing Experience**: Added a docked side-by-side Fluent 2 Quick Edit Inspector on `AcademicsPage` (with `Class Details` and `Schedule & Rooms` tabs, opaque slide-over fallback on narrower windows, and pinned `Save Changes` footer), a slide-in `Edit Class Details` drawer on `ClassDetailPage`, and expanded unit coverage in `ClassDossierSchedule.Tests` (86 checks).

### Changed
- **Streamlined Class Actions**: Removed the redundant `Enroll Student` header action in `ClassDetailPage` in favor of a primary `Edit Class` trigger, polished Dark & Light theme contrast on triage pills and drawer surfaces, and ensured Quick Edit opens cleanly scrolled to the top curriculum controls.

## [0.31.0] - 2026-12-15

### Added
- **Current-Room Schedule Occupancy Overlay (`ClassDetailPage` & `WeeklyTimetableControl`)**: The Class Dossier's Weekly Timetable Grid now plots sibling classes assigned to the same room as unhighlighted, grayed-out blocks alongside the active class's highlighted schedule, complete with subject code, title, meeting window, section/instructor details, a Dark/Light muted Fluent 2 palette, a `Show other room schedules` toggle, and live room-specific schedule fetching (`/api/v1/admin/records/room-schedules?term=current&room_id={id}`) so large campuses never truncate room bookings.
- **Automatic Multi-Room Timetable Tabs (`ClassDossierRoomTimetable`)**: When a class spans 2 or more distinct rooms (or physical room + Online), a Fluent 2 `SelectorBar` tab bar automatically appears inside the Weekly Timetable Grid (`{Room A}`, `{Room B}`, `All Class Slots`) with an updated active-room context bar and `+ Add Slot in {Room}` shortcut, while single-room classes stay clean and tab-free.
- **Interactive Timetable Block Details & Quick Actions Flyout**: Clicking any schedule block (grayed-out sibling or active class) opens an anchored Fluent 2 `Flyout` with full meeting details and quick actions — **Open Class Dossier**, **View Class Roster**, **Edit / Reschedule Schedule Slot**, **Copy Schedule Details**, **Add Another Slot in Room**, and confirmed **Remove Slot** — plus clear distinction between clashes involving the active class (red danger banner) and overlaps strictly between other room classes (amber notice).

## [0.30.0] - 2026-12-15

### Added
- **Fluent Action Deck Checklist Workspace (`StudentDetailPage`)**: Redesigned the student Checklist & Grades workflow into a calm Fluent 2 Action Deck featuring a pinned 5-item workspace Pivot bar, a collapsed-by-default contextual Action Banner & Term Publishing/Clearance Drawer, a 3-tile KPI ribbon (`Overall GWA` with visual counted-vs-excluded proportion bar and collapsible inline `Math` preview, `Progress` circular ring gauge, and interactive `Portal Visibility Filter` pills), fused Year GWA inside the year tabs bar, inline per-semester Publish/Clearance actions, and crisp left status rails.
- **Desktop Grading & Grade Release Policy Settings (`SettingsPage`)**: Added a dedicated **Grading & Release** settings category backed by `/api/v1/admin/settings/grading` so admins can configure Manual Publish vs. Direct Visibility, Clearance Requirements, Partial/Force Publish, Active Grade Holds enforcement, GWA formulas, and school-configured Excluded Keywords (such as `NSTP`) directly from Desktop without leaving the app.
- **Transparent GWA Calculation Breakdown (`GwaBreakdownDialog` & `ChecklistGwa`)**: Added interactive step-by-step GWA breakdown dialogs showing the exact weighted sum, divisor, per-subject `Grade × Units = Contribution` rows, and explicit callouts distinguishing school-configured keyword/subject exclusions (such as `NSTP`) from hardcoded behavior — with 35 automated checks in `ChecklistGwa.Tests`.
- **Full Grading, Publishing, Clearance & Policy Auditability**: Recorded local workstation audit entries via `WorkstationActivityService` for every checklist grade edit, term clearance change, publish/force-publish, unpublish, notification retry, and grading/release policy save, paired with live server-side Spatie `activity_log` records surfaced directly inside the Student **Audit Trail** tab and linked from the Release Drawer.

### Changed
- **Simplified & Calmed Checklist Visual Hierarchy**: Eliminated redundant clearance banners, hid zero-count visibility filter chips until needed, stripped noisy `Subject:` prefixes from missing-grade summaries with `+N more` overflow + full hover tooltips, fused Year GWA cleanly into the year tabs bar, and calmed default `Internal` and `Passed` row styles so `Admin Grade`, `Student Sees`, and `Excl. ("NSTP")` stand out at a glance.
- **Actionable Post-Save Guidance (`ChecklistSubjectEditorDialog`)**: Added clear live workflow hints showing whether a saved grade is immediately visible, held as an unpublished draft, or waiting on semester clearance — plus direct shortcuts to open Grading & Release Policy or publish the term.

## [0.29.0] - 2026-12-14

### Added
- **Role-Aware 7-Desk Institutional Command Center (`AdminOverviewPage`)**: Replaced the single enrollment summary screen with a dynamic Fluent UI 2 desk switcher (`Executive`, `Registrar`, `Accounting`, `Academics`, `Student Affairs`, `HR & Staffing`, and `IT & Monitor`) backed by the server's `DashboardRegistry`, with time-range filtering (`7D` / `30D` / `90D` / `This Term`), context-aware primary actions, clickable deep-link exception queues, and automatic fallback to existing endpoints on older servers.
- **Native Fluent UI 2 WinUI 3 Chart Primitives (`KoDashboardCharts`)**: Added four zero-dependency, theme-reactive vector visualization controls (`KoTrendChartControl` area/line/bar charts with tooltips, `KoProportionBarControl`, `KoRingGaugeControl`, and `KoSparklineControl`) powering KPI pulse strips, 3-way revenue mix reconciliation, CHED data quality scores, grade publication tracking, and live ecosystem monitoring.
- **Live IT & Ecosystem Monitoring Wall**: Surfaced real-time concurrent presence (`Students` / `Faculty` / `Admins`), 7-day Web/Mobile/Desktop platform adoption, background queue & disk utilization gauges, connected observability tools (`Laralyze`, `Pulse`, `Horizon`, `Trail AI`), security audit stream, and portal feature status flags.
- **Institutional Reporting & Export Studio (`ReportsPage`)**: Added a dedicated **Reports & Exports** workspace in the sidebar and `Ctrl+K` Command Palette with 4 tabs — **Regulatory & CHED** (server-queued Excel workbooks, CHED readiness pre-flight gauge, and auto-refreshing Export Jobs Queue with Download/Retry/Cancel/Dismiss), **Financial & Audit** (Z-Reading KPIs, channel/category reconciliation, cashier leaderboard, and clickable Current-vs-Prior-Arrears AR aging), **Academic & Registrar** (Program × Year-Level census matrix and faculty grade release compliance), and **Multi-Campus Executive** (cross-campus scope chips and consolidated rollup).
- **Local 1-Click PDF Briefing Packs & Formula-Safe CSV Exports**: Added `DashboardReportPdf` and `InstitutionalReportPackExporter` to generate local A4 Executive Snapshot, Financial Audit, Academic Census, and Multi-Campus PDFs inside `DocumentPreviewDialog` alongside UTF-8 BOM CSV exports neutralized against spreadsheet formula injection.
- **Contract & Exporter Test Suites**: Added 134 new automated checks across `AdminDashboardContracts.Tests` (71 checks) and `AdminReportingContracts.Tests` (63 checks), plus `DashboardReportPdf` rendering checks in `Phase3NativeTools.Tests`.

## [0.28.0] - 2026-12-14

### Added
- **Multi-Term Tuition Balances & Prior Semester Arrears**: The Cashier Desk now displays every unpaid `StudentTuition` record across previous semesters and the current term with `Prior Balance` vs `Current Term` badges, an amber prior-arrears notice on the student's standing card, per-semester `Full`/`50%` allocation controls, and 1-click **Pay Prior Arrears** and **Pay Full Balance** actions.
- **Multi-Service & Campus Store Single-Receipt Checkout**: Cashiers can combine multiple school fees (`Transcript of Records`, `Certification`, `Special Exam`, `ID Replacement`, `Lace Replacement`, `Registration Fee`, `Miscellaneous Fee`, `Diploma / Certificate`, `Other Fee`) and active Campus Store inventory items (with quantity steppers) alongside tuition — or by themselves — on a single Official Receipt.
- **Per-Institution Cashier Desk Workflow Modes & Local A5 Official Payment Receipt PDF**: Added 4 configurable per-institution modes (**Official Receipt (A5 PDF)** default, **Pre-Printed Paper O.R. Booklet** with auto-incrementing BIR serial tracking, **Digital / Paperless**, and opt-in **Thermal Counter POS**) plus fast local QuestPDF A5 landscape Official Receipt generation listing every itemized charge.
- **Student Payment History & Quick Account Links**: Added inline Student Payment History with 1-click PDF reprint buttons plus direct **Student Profile** and **Statement of Account** shortcuts on the Cashier Desk.

### Changed
- **Eliminated Redundant Amount Double-Entry**: Line-item amounts roll up into one authoritative **Receipt Total**, keeping the Cash Change Calculator collapsed behind an unobtrusive **Need change calculator?** toggle by default (auto-expanded only in `Thermal Counter POS` mode).
- **Compact Fluent 2 Cashier Desk Layout**: Replaced the supermarket POS layout with a calm, institutional Fluent 2 workspace where **Payment Method** and **O.R. / Reference Number** sit side-by-side, quick remark tags sit inline, student lookup collapses cleanly after selection, and the primary **Record Payment & Open Receipt (F9)** action stays comfortably above the fold.

### Fixed
- **Account Standing Badges & Middle-Name Artifacts**: Cleaned trailing/inline `N/A` middle-name artifacts across Cashier Desk student displays and replaced misleading `Cleared` badges on students with unpaid balances with accurate `Cleared · Balance Due` / `Fully Paid` / `Holds` indicators.
- **Modal Concurrency & Post-Payment Button State**: Guarded Finance `ContentDialog` presentations against overlapping modal exceptions and reset the **Record Payment** spinner before opening the generated A5 Official Receipt preview.

## [0.27.0] - 2026-12-13

### Changed
- **Authentic Fluent UI 2 Main Shell & Restrained Monochrome Iconography**: Replaced the 9-color icon overrides across the TitleBar, sidebar `NavigationView`, `TabView`, Quick Search, Settings rail, Profile, and core admin workspaces with clean Windows 11 monochrome glyphs driven by WinUI 3's native visual states, while reserving calm Fluent 2 semantic colors strictly for real status indicators and alerts.
- **Layered Fluent 2 Surfaces, Elevation & Smooth Navigation**: Upgraded design tokens to translucent layered surfaces that let `Mica`/`Acrylic` depth breathe through, based `KoPrimaryButtonStyle` on WinUI 3's `AccentButtonStyle`, added quiet ghost toolbar buttons (`KoSubtleButtonStyle` / `KoIconButtonStyle`), added `ThemeShadow` elevation to Quick Search, Shift-Lock, and Sign-In cards, unified Dashboard program bars to a tiered accent ramp, and enabled smooth `EntranceNavigationTransitionInfo` transitions without per-navigation visual-tree walks.

### Fixed
- **Enrollments Filter Search Clipping**: Switched the Enrollments stage `SelectorBar` to sleek text-only tabs so the inline student search box renders cleanly without horizontal squishing.
- **Academics Room Badge Clipping & Sign-In Backdrop Bleed**: Wrapped the room/capacity badge line in `FlowWrapPanel` so `Room Full` pills wrap instead of clipping, and removed unblurred negative-margin background ellipses from Sign-In and Shift-Lock overlays.

## [0.26.0] - 2026-12-13

### Added
- **Seamless Automatic Background Update Checks**: Separated silent startup update checks from manual checks so the app checks for updates in the background without blocking startup or showing intrusive dialogs when up to date or offline, deferring prompts cleanly until active modals, lock screens, or tray states clear.
- **Redesigned Fluent 2 Update Prompt (`UpdateAvailableDialog`)**: Upgraded the update dialog with a polished hero header (`NEW UPDATE` badge, release date, installer/size pill, and version jump badge), concise release highlights condensed via `UpdateSummaryFormatter`, subtle **Release notes** and **Skip this version** links, clear **Update** and **Later** actions, and smooth in-dialog download/install progress.
- **Update Workflow Contract Test Suite**: Added 138 automated checks covering automatic/manual update evaluation, release-note summarization, cancellation/timeouts, and download URL security, wired into CI.

### Fixed
- **Update Download Cancellation & Cleanup**: Hardened download cancellation handling (`IsCancelled`) and ensured partial `*.downloading` installer files are cleaned up cleanly on cancel or failure.

## [0.25.0] - 2026-12-13

### Added
- **Redesigned Students Split-View Summary Bento**: Rebuilt the Students master-detail Summary tab into a responsive 2-column operational Bento with semantic progress-bar KPI cards (Documents, Balance with 1-click Cashier POS **Collect** jump, and Profile readiness with missing-field preview), a contextual Needs-Attention blocker banner, a live Current Term & Study Load snapshot, copyable Email/Mobile actions, Portal/Emergency/Latest Payment summary, and a compact right-hand Standing & Clearance + Workflow Actions rail without duplicate header buttons.
- **Interactive Split-View Curriculum Checklist**: Added an on-demand lazy-hydrated **Checklist** tab directly inside the Students Split View with Overall/Year/Semester GWA calculations, Admin View vs. Student View preview toggle, instant local subject search, visibility filter pills, Year-Level tabs, retake history rows, non-credited external subjects, and a click-any-row **Insert / Update / Remove Subject Record** modal (`ChecklistSubjectEditorDialog`) matching web portal behavior.

### Fixed
- **Blank Quick-Edit Dropdowns in Split View**: Fixed the async race between `LoadOptionsAsync()` and `RenderMasterDossier()` that left Enrollment Status and Academic Level dropdowns blank on load.
- **Split-View Chrome, Roster & Theme Polish**: Normalized raw lowercase `none` scholarship labels, switched left master-roster rows to exception-first badges with `Student ID · Year Level · Program` ordering, prevented top-right Refresh clipping and multi-line hero metadata wrapping, reset dossier scroll on tab switch, and subscribed to `ThemeService.AppearanceChanged` so live Dark/Light theme switching cleanly repaints all dynamic badges and tabs.

## [0.24.0] - 2026-12-13

### Added
- **Local SQLite FTS5 Mirror & Incremental Delta Sync**: Added per-tenant SQLite + FTS5 local read mirror (`LocalMirrorStore`), background delta synchronization (`DeltaSyncService` against `GET /api/v1/admin/sync/delta`), and transparent HTTP ETag `304 Not Modified` caching (`ConditionalGetEtagHandler`) for `<2 ms` Quick Search and walk-up lookups over WAN connections.
- **Instant Local Counter PDFs (`PDFsharp-MigraDoc`)**: Added local workstation vector PDF generators (`EnrollmentCounterPdf`) for Certificate of Enrollment (COR), Registration Form (Study Load), Term Grade Report, and A5 Official Receipts (~4–15 ms render time with zero VPS Gotenberg wait), while preserving a **Server-Signed Copies (Gotenberg)** submenu and summary-only fallback.
- **Excel-Paste Bulk Grading**: Added `GradePasteParser` and a **Paste Excel** dialog in Class Detail → Grades & Verify supporting keyed (`Student ID [Name] | P | M | F`) and positional pastes, automatic clipboard prefill, blank-cell grade preservation, and alignment protection across finalized/verified rows.
- **Cashier POS Batch Payment Import**: Added `PosBatchPaymentParser` and a **Batch Payments** dialog in Finance & Cashier for pasting Excel, bank deposit, and GCash rows with currency/header normalization, instant local mirror student-name preview, live posting progress, and automatic shift tracking.
- **Automated Test Coverage**: Added `LocalMirrorSync.Tests` (SQLite FTS5 search, tenant isolation, delta deletion, and ETag `304` replay) and `Phase3NativeTools.Tests` (local PDF rendering, grade-paste parser, and POS batch payment parser).

### Performance
- **HTTP/2 Connection Pooling & Non-Blocking UI I/O**: Consolidated API services onto shared `SocketsHttpHandler` HTTP/2 keep-alive pools, parallelized split-view dossier fetches, eliminated double renders and `O(N^2)` conflict scans, restored Quick Search virtualization, enabled `NavigationCacheMode` on core workspaces, and optimistically patched Cashier POS balances immediately after payment posting.

### Fixed
- **Parity & Safety Hardening**: Bound class batch actions and modal saves to the displayed section, verified KoAkademy API readiness before showing connected, bound bulk enrollment submission to its reviewed cohort preview, scoped document reminders to confirmed pages, read exact class publication status, and bound POS receipts strictly to the submitted payment.

### Deployment
- Delta sync (`GET /api/v1/admin/sync/delta`), ETag conditional caching, unified Scout search (`GET /api/v1/admin/search`), and N+1 billing/grade optimizations require the matching KoAkademy server update (`9ea92273`).

## [0.23.0] - 2026-12-11

### Added
- **Student Workflow Parity**: Full Desktop support for server-backed duplicate scanning and safe merging (including Documents, Holds, and Status Records impact counts and `safe_to_proceed` guards), program shifts, student ID updates and rollback, permanent deletion safeguards, bulk student emails, and server-backed Transcript of Records (TOR), Statement of Account (SOA), and Documents ZIP downloads.
- **Documents Compliance Hub API Integration**: Wired Desktop Documents Hub directly to `GET /api/v1/admin/students/documents/hub` for server-side compliance filtering, school-configured matrix columns, cohort KPIs, and Sanctum-authenticated preview/download links.
- **Student Workflow Contract Test Suite**: Added automated contract checks for duplicate payloads, target curriculum parsing, ID-change undo history, Documents Hub payloads, and same-origin document URL security.

### Fixed
- **Batch Student Import & Stale Preview Guard**: Aligned batch import validation/commit payloads with KoAkademy's shared importer and automatically invalidate stale validation previews when spreadsheet input changes.
- **Semester-Specific Grade Release & Clearance**: Routed semester-scoped grade clearance, publish, unpublish, and notification retries through the web grade-release workflow instead of the current-term clearance endpoint.
- **Same-Origin Document Downloads**: Resolved absolute same-origin API document links returned by KoAkademy while rejecting external hosts, HTTP downgrades, mismatched ports, and embedded credentials.
- **Student Documents Studio**: Fixed `Official Registrar PDFs` tab count, added `expected_file_revision` support on document reviews, and filtered ID rollback choices to active un-reverted changes.

### Deployment
- Student batch import, bulk email, Documents Hub/dossier APIs, duplicate merging, program shifts, ID rollback, force delete, grade-release actions, and TOR/SOA PDF endpoints require the matching KoAkademy server update (`d75ea95b`).

## [0.22.0] - 2026-12-11

### Added
- **Student Profile Academic Schedule & Weekly Timetable**: Redesigned the student schedule tab with a responsive subject rail paired with an interactive weekly timetable, term switcher, hover-synchronized highlighting, clickable subject/block navigation to Class Details, and direct View Enrollment access.
- **Local Student Study Schedule PDF**: Added native local PDF rendering for student study schedules (both from Student Profile and Students list preview) with formatted timetable blocks, room/online metadata, and unit totals.

### Fixed
- **Student Weekly Timetable Plotting & Hydration**: Hydrate current-term enrolled classes, lecture/lab units, and structured schedule slots from enrollment and class detail endpoints (including offline-cached profile normalization), and hardened schedule summary parsing so sections with TBA rooms, comma-separated days, multi-segment schedules, or online tags plot accurately instead of showing `0 plotted`.
- **Timetable TBA Chips Overflow**: Wrapped unscheduled/TBA section chips into a multi-row flow layout with overflow badges instead of clipping horizontally.

## [0.21.4] - 2026-12-11

### Added
- Export a class roster to Excel with only the columns you select.

### Fixed
- Plot saved weekly meetings in the class timetable and calculate weekly hours even when the server returns a display-only time range.
- Classes and room schedules follow the selected school year and semester. Edit existing meetings without recreating them.
- Historical subject edits save to the selected attempt without moving its term or publishing the grade.

### Deployment
- Term filtering and historical subject editing require the matching KoAkademy server updates.

## [0.21.3] - 2026-12-11

### Fixed
- Classes and room schedules follow the selected school year and semester. Edit existing meetings from the class Schedule tab, with room and instructor conflict checks.
- Historical subject edits save to the selected attempt without moving it to another term or publishing the grade.

### Deployment
- Requires the matching KoAkademy server updates for term filtering and historical subject editing.

## [0.21.2] - 2026-12-11

### Fixed
- Classes and room schedules now use the school year and semester selected in Desktop.
- Edit an existing meeting from the class Schedule tab without removing and recreating it. The server still checks for room and instructor conflicts.
- Install the matching KoAkademy server update before upgrading Desktop.

## [0.21.1] - 2026-12-11

### Fixed
- Saving a historical subject now targets the selected attempt and keeps its original term.
- The editor keeps changes on screen if the server rejects the save and refreshes the checklist after a successful save.
- Historical subject editing requires a KoAkademy server with the matching write API. Saving does not publish the grade.

## [0.21.0] - 2026-12-10

### Added
- **Reusable 6-Digit Segmented OTP Input (`OtpCodeInput`):**
  - Added a tactile `3 – 3` segmented monospace verification code control with focus rings, Emerald filled-cell indicators, auto-advance, Backspace step-back, arrow navigation, smart full-code paste, auto-submit on completion, and reduced-motion-aware error shake animations.
- **Redesigned Authentication & MFA Experience (`SignInView`, `MainWindow` Shift-Lock, `ProfilePage` Password & 2FA):**
  - Upgraded `SignInView` into a Compact Enterprise Workspace Card with a live Server Connection & Security/Step status strip, smooth step entrance transitions, semantic icon input headers, compact DPAPI session card, brand-colored Social OAuth provider buttons, and a visual Browser OAuth waiting state.
  - Upgraded the MFA challenge step with a 2-step progress indicator (`Credentials → 2FA Verification`), method-colored hero icon tile, segmented colored Method Switcher (`Authenticator`, `Email Code`, `Recovery`), 1-click clipboard Paste, segmented 6-digit `OtpCodeInput`, and a live 30-second email resend cooldown timer.
  - Revamped the Workstation Shift-Lock overlay with matching Compact Enterprise Card chrome (`Workstation Locked` / `Tabs Preserved` status pills, ringed avatar with lock badge, error shake feedback, Windows Hello Cyan CTA, and Switch Operator footer).
  - Upgraded **Profile → Password & 2FA** with header icon tiles, a live 4-chip password rule checklist (`8+ chars`, `Upper`, `Number`, `Symbol`), tinted 2FA factor cards, a 3-step inline TOTP QR setup flow powered by `OtpCodeInput`, and a 2-column Recovery Codes vault with 1-click Copy All.

### Changed
- Bumped application, manifest, and Windows EXE/MSI installer versions from `0.20.0` to `0.21.0`.

---
## [0.20.0] - 2026-12-10

### Added
- **Semantic Colored Icons Across Navigations & Actions (`DesignTokens`, `SemanticIconHelper`):**
  - Introduced a 9-tone Light/Dark theme-reactive semantic icon palette (`Blue`, `Emerald`, `Amber`, `Purple`, `Rose`, `Teal`, `Indigo`, `Cyan`, `Orange`) with automatic Light/Dark theme switching.
  - Added distinct semantic colored icons across the sidebar `NavigationView` (Dashboard, Enrollments + sub-items, Students + sub-items, Finance & Billing, Classes & Faculty, Users & Access, ID Maker, Settings), workspace tabs, TitleBar controls, sidebar footer actions, and Quick Search chrome.
  - Added colored icons to the Settings category rail and all in-page `SelectorBar` / dossier tab bars across **Students**, **Enrollments**, **Finance**, **Academics**, **Administration**, **Profile**, and **ID Maker**.
  - Added semantic colored icons across command headers, `CommandBar` buttons, `MenuFlyout` action menus, common dialogs, and dynamic row actions across every workspace while preserving high-contrast foregrounds on solid primary buttons.

### Changed
- Bumped application, manifest, and Windows EXE/MSI installer versions from `0.19.1` to `0.20.0`.

---
## [0.19.1] - 2026-12-10

### Fixed
- **Student Checklist GWA & Real Grade Hydration (`StudentManagementService`, `ChecklistGwa`, `StudentDetailPage`):**
  - Consumed authoritative `checklist` grades and school `grading_config` directly from `GET /api/v1/admin/records/students/{student}` so Overall, Year, Semester, and TOR GWAs compute accurately instead of showing `GWA Not available` with status-only `"Passed"` grades.
  - Upgraded fallback checklist hydration to paginate `/api/enrollments` and `/api/class-enrollments` and resolve numeric grades before falling back to status labels.
- **Checklist Subject & Unit Totals:**
  - Aligned Overall, Year, and Semester checklist headers to count all listed curriculum subjects (including GWA-excluded subjects such as NSTP) while keeping policy exclusions applied to GWA math and noting the excluded count.
- **Failed College Subject Units:**
  - Displayed `0` earned units for failed college subjects and failed retake history rows across the checklist, history, and TOR views while preserving curriculum units in total required units and GWA weighting.

### Changed
- Bumped application, manifest, and Windows EXE/MSI installer versions from `0.19.0` to `0.19.1`.

---
## [0.19.0] - 2026-12-10

### Added
- **Global In-App Notification System, Live Action Progress & Standardized Modals (`AppFeedbackService`, `InAppNotificationHost`, `ActionModalHelper`, `ApiErrorParser`):**
  - Added a floating Fluent 2 toast notification stack embedded in both `MainWindow` and `SecondaryWorkspaceWindow` with semantic color accents, live progress pills that transition in-place to success/error, action CTAs, sound cues, hover-to-pause auto-dismiss, reduced-motion support, and optional native Windows toast escalation.
  - Added `ActionModalHelper` for consistent Fluent 2 confirmation modals, inline-validated reason prompts (preventing silent dialog closes on blank/invalid input), structured batch/error outcome modals, and tactile button busy spinners (`RunButtonBusyAsync`).
  - Added `ApiErrorParser` across all 5 API services (`EnrollmentManagementService`, `StudentManagementService`, `AdminWorkspaceService`, `ClassManagementService`, `ProfileAccountService`) to surface full Laravel `errors` validation messages, actionable HTTP status messages, and transport/timeout descriptions, plus consistent post-mutation cache invalidation.
- **Local Enrollment Assessment PDF Generator (`EnrollmentAssessmentPdf`, `DesktopDocumentService`):**
  - Renders enrollment assessment forms natively in the desktop app from the loaded enrollment record (subjects, schedules, fees, payments, balances, and installments) for preview, print, and direct save to Downloads without fetching rendered PDFs from the server.
- **Configurable Assessment PDF Layout Settings (`SettingsPage` → `Printers & Hardware` → `Enrollment Assessment PDF`):**
  - Choose between the **Standard** layout and the **Institutional weekly timetable** layout (subjects and weekly schedule grid on the left; fee breakdown, payment summary, and signature block on the right) per campus/server profile on the workstation.
  - Configure landscape paper size (**A4**, **Letter**, or **Long bond**), custom institution heading, institution logo toggle, signature lines toggle, and live **Preview Sample** before saving.

### Changed
- Upgraded action feedback, busy states, inline modal validation, and confirmation prompts across all **Enrollments**, **Students**, **Classes & Academics**, **Finance**, **Administration**, **Profile**, **Settings**, **Dashboard**, and **Shell** workspaces.
- Bumped application, manifest, and Windows EXE/MSI installer versions from `0.18.0` to `0.19.0`.

### Fixed
- Fixed wiped `InfoBar` banners after post-action reloads, scrolled-off feedback banners on `AcademicsPage` / `ClassDetailPage` (pinned outside `ScrollViewer`s), nested dialog crashes, school-wide document reminder fallback risks, `Save & Enroll` student navigation, and the Default Finance Tab settings tag mismatch.

---
## [0.18.0] - 2026-12-10

### Changed
- Rebranded the app as **KoAkademy** (previously "KoAkademy Desktop"): package identity is now `Koamishin.KoAkademy`, with updated display names, Start menu and desktop shortcuts, and installer metadata. Existing "KoAkademy Desktop" shortcuts are removed on upgrade; uninstall any older MSIX/"KoAkademy Desktop" install first, since Windows treats the renamed package as a new app.
- Use the Koamishin logo for the EXE icon, shortcuts, uninstall entry, tiles/splash, and installer wizard/MSI banner images.
- EXE and installer metadata (product name, company, copyright, description, support and update URLs) now come from a single `brand.properties` file.

### Added
- Zero-fork white-label builds: pass `-p:BrandFile=<school>.properties` to produce an institution-branded app, installer, and update channel (see `docs/WHITE_LABELING.md`), plus a `build-branded` workflow and template.

### Fixed
- Empty values in `brand.properties` no longer pick up the following line's value, and generated brand files are written to `obj/brand` instead of the repository root.

---
## [0.17.1] - 2026-12-10

### Fixed
- Show overall, year, and semester GWA in the Student Checklist using numeric grades weighted by actual subject units, including in Student View Preview when the grades are published.
- Include the matching version changelog in GitHub release descriptions above the download links.

---

## [0.17.0] - 2026-12-10

### Added
- **KoAkademy Classes Studio, Expandable Ledger & Full Class Dossier (`AcademicsPage`, `ClassDetailPage`, `ClassManagementService`):**
  - Unified command header with **Classes | Faculty** mode switcher, proportional campus capacity fill bar (`College` / `SHS` breakdown), clickable triage queue pills (**Needs Faculty**, **No Schedule**, **Over Cap**, **Conflicts**), and keyboard shortcuts (`J`/`K` step, `E` enroll, `S` schedule, `/` search, `Esc` close, `F5` refresh).
  - Live multi-page class hydration combining `/api/v1/admin/classes`, `/api/v1/admin/records/room-schedules`, `/api/v1/admin/records/faculty`, `/api/class-enrollments/*`, `/api/class-posts/*`, `/api/v1/admin/grade-releases/*`, and `/api/v1/admin/records/schedules*`, with automatic room/faculty double-booking and room overcrowding detection, compact grouped schedule chips, weekly hours calculation, and DPAPI offline caching.
  - **3-Way View Switcher (`Ledger` | `Cards` | `Section Studio`)**: Expandable Ledger rows with inline roster, live Prelim/Midterm/Finals editing, Finalize/Verify governance, sibling transfer, drop/restore, and CSV export; responsive **Dual-Mode Class Studio** (side-by-side dock on wide windows, right overlay on narrow viewports) for **Enroll & Cohort** (live search + batch IDs) and **Schedule & Rooms** CRUD; visual **Class Cards** grid; and **Parallel Section Rebalancer Studio** with staged transfers.
  - **Floating Multi-Class Bulk Action Dock** (`Enroll Cohort`, `Batch Pattern`, `Publish Grades`, `Compare`, `Export CSV`), **Side-by-Side Class Roster Compare Dialog**, **Campus Weekly Schedule Planner** with room availability toggling, and upgraded **Teaching Faculty** directory with status controls and **View Classes** filter jump.
  - **Full Class Dossier Page (`ClassDetailPage`)**: Opens in its own tab (and directly from `Ctrl+K` Quick Search) with Sibling Section Switcher pills, 4-Card Operational Health Strip, 5 operational tabs (**Roster**, **Schedule & Timetable**, **Grades & Verify**, **Class Posts**, **Grade Analytics**), and Right Operational Rail.

### Changed
- Bumped application, manifest, and Windows EXE/MSI installer versions from `0.16.0` to `0.17.0`.

---

## [0.16.0] - 2026-12-10

### Added

- Offline editing for previously loaded student profiles, with encrypted storage for pending name, email, gender, and remarks changes.
- Automatic sync on reconnect and a review screen for changes to the same field. The server can merge edits to different fields and safely retry a request after a lost response.

---

## [0.15.0] - 2026-12-10

### Added
- **Persistent Windows DPAPI Session & Instant Cold Reopen (`CredentialVaultService`, `AuthSessionService`):**
  - Stores bearer tokens and encrypted bootstrap snapshots under `%LocalAppData%\KoAkademyDesktop\Session\` (`CurrentUser` DPAPI) with automatic migration from legacy WinRT `PasswordVault` entries and normalized `BaseUrl` fallback across profile IDs.
  - Restores authenticated sessions immediately on reopen without prompting Sign-In, revalidates live in the background without resetting open tabs, stays signed in gracefully during transient network/IPv6 outages (`Offline · Saved Session`), and verifies `401` responses against `/api/v1/desktop/bootstrap` before clearing credentials.
  - Added **"Keep me signed in on this PC"** on Sign-In and **"Keep Me Signed In"** under **Settings → Security & Connection**, plus IPv4-first socket connect ordering in `SecureConnectionService`.
- **Two-Tier Hybrid Global Quick Search (`GlobalQuickSearchService`):**
  - Sub-millisecond DPAPI-persisted local index with Meilisearch-style exact-ID, word-prefix, multi-token `AND`, and 1-edit typo-tolerant ranking across Students, Enrollments, Classes, Faculty, Users, Courses, and Subjects.
  - Automatically probes KoAkademy's Laravel Scout unified endpoint (`GET /api/v1/admin/search`) once per host and falls back to lightweight parallel `per_page=8` live searches, merging hits into the local index and invalidating on mutations, `F5` refreshes, and realtime notifications so newly created records appear immediately.
- **Desktop ID Maker (`IdMakerPage`, `CardPrinterService`, `IdMakerShortcutService`):**
  - Includes PR #1's desktop ID card designer with duplex CR80 card PDF/printer support, CardDesiree template importing, local media/template libraries, and standalone launch shortcut.

### Fixed
- **Quick Search Dropdown Rendering (`MainWindow`):**
  - Fixed header text overlap between the hint label and result count/source badge, and disabled `ListView` `ItemContainerTransitions` + virtualization recycling so rapid per-keystroke searches never drop row visuals.

### Changed
- Bumped application, manifest, and Windows EXE/MSI installer versions from `0.14.0` to `0.15.0`.

---

## [0.14.0] - 2026-12-09

### Added
- **Live Student Checklist Hydration (`StudentManagementService`):**
  - Hydrates full curriculum checklists on live KoAkademy servers when `/api/v1/admin/records/students/{student}` omits `checklist` or `grade_release_periods`, combining `/api/v1/admin/enrollments/intake/subjects`, `/api/enrollments`, and `/api/class-enrollments` with graceful fallbacks for SHS students without a college `course_id` and `403`/`404` endpoints.
  - Added live student document dossier synthesis and preview URL fallback (`BuildFixedDocumentPreviewUrl`) across Student Profile, Documents Studio, and Documents Hub.
- **Responsive `FlowWrapPanel` (`Views/Common/FlowWrapPanel.cs`):**
  - Lightweight native WinUI 3 wrapping layout panel for filter chips, visibility status pills, inline GWA bars, and year-level checklist tabs.

### Changed
- **KoAkademy Web Parity on Student Checklist (`StudentDetailPage`):**
  - Redesigned the Student Profile Checklist section 1:1 with KoAkademy Admin Web Portal's `student-checklist-section.tsx`: top header with segmented `Admin View (Live)` / `Student View Preview` switcher and `Grade releases & clearance`, `Transcript of Records`, and `+ Add Non-Credited Subject` actions; Student View Preview callout banner; inline **Student Grade Visibility & Quick Publish** card with live visibility counts (`visible`, `unpublished`, `blocked / clearance`, `missing grade`) and inline `Publish grades` / `Force publish` / `Clearance →` controls; sleek inline **Overall GWA**, **Year GWA**, and semester-card header GWA bars; rounded visibility quick-filter chips with live counts; **Year-Level Tabs** (`1st Year`, `2nd Year`, `3rd Year`, `4th Year` / `Grade 11–12`); structured 7-column clickable semester tables (`Code`, `Title`, `Units`, `Classification`, `Status`, `Admin Grade` / `Student Grade`, and `Student View` in Admin mode); and nested retake history sub-rows.
- Bumped application, manifest, and Windows EXE/MSI installer versions from `0.13.0` to `0.14.0`.

---

## [0.13.0] - 2026-12-09

### Changed
- **KoAkademy Web Parity on New Enrollment (`EnrollmentCreatePage`):**
  - Aligned the create flow 1:1 with KoAkademy Admin Web Portal's `create.tsx` ReUI workbench: compact header (`New Enrollment`, active term, window badge, `Back to Enrollments`), full-width contextual `GuardBanners` (duplicate check with `Open Existing`, closed/late window with inline override, active blocking holds with office badges and audited justification), 4-step horizontal stepper (`Student & Term` → `Subjects & Load` → `Sections & Time` → `Tuition & Confirm`), sticky right **Assessment & Load** rail, and persistent bottom tally & navigation dock.
  - **Step 1 (`Find Student` + `Selected Student & Term`):** Instant search list with circular initials, `✓ Selected` badges, `+ Quick-Create Student`, and inline profile/curriculum progress/term verification card right below.
  - **Step 2 (`Subject Catalog` + `Draft Subject Load`):** Added `/` keyboard shortcut to focus subject search, `Load Recommended (N)`, live-count filter pills (`Recommended`, `All`, `Has Classes`, `Retakes`), `+ Add` / `✓ Added` actions, and hairline-divided load rows with inline Lec/Lab **Units**, **Mod**, **Excl**, fee, and remove controls.
  - **Step 3 (`Section Assignment & Capacity` + `Weekly Schedule Matrix`):** Hairline-divided subject rows with inline section picker showing capacity & overlaps, Quick Blocks, `Auto-Assign`, and bidirectional hover-to-highlight with the timetable.
  - **Step 4 (`Additional Fees` + `Pre-Submission Review Checklist`):** Inline additional-fee row editor, structured key-value readiness checklist, 3 financial summary tiles, and **Confirm Class Capacity Overload** dialog on submit.
- **KoAkademy Web Parity on Edit Enrollment (`EnrollmentEditPage`):**
  - Aligned `EnrollmentEditPage` 1:1 with KoAkademy's `edit.tsx` workbench: compact header (`Edit Enrollment #id`, status, term, live diff pill, `Add/Drop (COL)`, `Shift / Transfer`, `Dossier`), `Identity & Term` strip with active-holds indicator, collapsible **Subject Catalog** drawer with `/` shortcut, `Load Recommended (N)` and live-count filter pills, hairline-divided subject rows with timetable hover-highlight, `Removed in this draft` restore bar, 4-tab dock (`Schedule Preview`, `Additional Fees`, `Transactions`, `Audit History`), and the unified 4-panel **Assessment & Load** diff rail (`Pending Changes`, `Paid` & `Projected Balance`, `Overpayment credit`, `Remarks`, `Notify student of changes` toggle switch, `Change reason / audit note`, and grade-loss + capacity-overload confirmation dialogs).
- Bumped application, manifest, and Windows EXE/MSI installer versions from `0.12.0` to `0.13.0`.

---

## [0.12.0] - 2026-12-09

### Changed
- **Fluid 3-Stage New Enrollment Studio (`EnrollmentCreatePage`):**
  - Replaced the rigid 4-step boxed wizard and empty right billing sidebar with a seamless **3-stage studio** (`1. Student` → `2. Subjects & Load` → `3. Schedule & Billing`) featuring compact pill breadcrumbs and smooth 160 ms stage cross-fades.
  - **Stage 1 — Full-Canvas Student Spotlight:** Centered search spotlight (*"Who are we enrolling today?"*) with instant Enter-to-enroll, prominent **Register Walk-In Student** button, scrollable **Program Quick-Filter Chips**, and a spacious 2-column student card grid that glides directly into Stage 2 on click.
  - **Stage 2 — Side-by-Side Dual-Pane Subject Studio:** Compact 2-row **Student & Term Ribbon** (avatar, ID/program/scholarship badges, checklist progress bar, **Switch Student**, and full-width Course/Year/Semester/Intake selectors) above independent left (**Subject Catalog**) and right (**Selected Study Load Cart** + sticky **Estimated Assessment** bar) panes—eliminating up-and-down scrolling while building study loads, adjusting Lec/Lab units, toggling Modular/Exclude, or picking class sections.
  - **Stage 3 — Schedule, Billing & Finalize Studio:** Full-width **Quick Blocks** strip + **Auto-Assign Free**, horizontal clickable **Class Section** chips, interactive **Weekly Timetable**, and right-hand **Final Assessment**, **Readiness Check**, **Discounts & Adjustments**, and **Additional Fees** dock.
- **Draft Recovery Polish (`EnrollmentCreatePage`):** Auto-dismisses the saved-draft banner as soon as a student is selected and prevents offline demo previews from writing local drafts.
- Bumped application, manifest, and Windows EXE/MSI installer versions from `0.11.1` to `0.12.0`.

---

## [0.11.1] - 2026-12-09

### Changed
- **High-Contrast Visual Clarity on Enrollment Create & Edit (`EnrollmentCreatePage`, `EnrollmentEditPage`):**
  - Added color-coded 32×32 icon tiles to every major section header, solid colored step banner icons, bold active/completed stepper highlights, and semantic status pills across Create and Edit views.
  - Upgraded subject cards to a spacious 2-line layout with 4px left semantic accent strips, colored monospace subject code pills, full untruncated subject titles, guaranteed warm-amber highlights for **Lab Only / Lec Only / Custom** unit modes, glowing blue **`Modular (+₱2,400)`** buttons, crimson **`Excluded`** pills, and green/amber/red **Section** picker badges.
  - Enhanced student search rows and identity cards with search-match highlighting, deterministic color-coded **Program badges**, and ID/Year pills.
  - Added color-coded **Unit Breakdown Chips** (`Lec`, `Lab`, `Modular`, `Excl`), icon-coded fee breakdown rows, highlighted **Estimated Total / Assessment Diff** cards, live tab counters, and boxed **Readiness Checklist** rows (`Ready` / `Review` / `Action Needed`).

### Fixed
- **Subject Units & Modifiers Dialog Layout (`SubjectUnitEditorDialog`):** Added missing column definitions so the Modular and Exclude switches align cleanly beside their descriptions without overlapping text.
- **Subject Price Resolution on Older Servers (`EnrollmentManagementService`, `EnrollmentCreatePage`, `EnrollmentEditPage`, `EnrollmentDetailPage`):** Added cached `ProbeCourseRatesAsync` rate derivation via the server's fee calculator so per-subject prices and the Units dialog never default to `₱0.00` when `/options` omits per-unit rates.
- **Clearer Server Compatibility Feedback (`EnrollmentManagementService`):** Replaced raw Laravel `405 Method Not Allowed` / `404` route errors with a plain-English prompt to deploy the latest KoAkademy enrollment edit API on the target server.
- Bumped application, manifest, and Windows EXE/MSI installer versions from `0.11.0` to `0.11.1`.

---

## [0.11.0] - 2026-12-09

### Added
- **Guided 4-Step Enrollment Creation Wizard (`EnrollmentCreatePage`, `QuickCreateStudentDialog`):**
  - Replaced the unguided create form with an interactive 4-step workflow (**1. Student & Term** → **2. Subjects & Units** → **3. Classes & Schedule** → **4. Billing & Confirm**) paired with a persistent **Live Assessment Summary** rail.
  - Added walk-in student quick registration, student preselection from `StudentsPage` and **Re-enroll Next Term**, Quick Blocks, Auto-Assign Conflict-Free, live `WeeklyTimetableControl` schedule clash detection, inline discount preset creation, additional fees management, pre-submission readiness checklist with audited policy overrides, and DPAPI draft auto-save/recovery.
- **Unified Enrollment Edit Workbench (`EnrollmentEditPage`):**
  - Added full KoAkademy parity for editing existing enrollments: live diff badge, contextual guard banners (Terminal Lock, Finance Revision Lock, Payments Recorded / Overpayment Credit, Add/Drop Window, Blocking Holds), inline subject catalog drawer, Quick Blocks, section picker flyout with live clash detection, removed-subject restore bar, 4-tab secondary dock (**Schedule & Clashes**, **Additional Fees**, **Transactions**, **Audit History**), sticky **Live Assessment Diff** rail (`Before → After`, `Δ`, projected balance/credit), and automatic grade-loss confirmation dialog.
- **Per-Subject Unit Modifying, Modular Mode & Exclusions (`SubjectUnitEditorDialog`, `EnrollmentSubjectDraft`):**
  - Added **Full**, **Lecture-Only**, **Laboratory-Only**, and **Custom** lecture/laboratory unit editing, optional manual fee overrides, one-click **Modular** (`+₱2,400` non-discounted surcharge) and **Exclude from Tuition** toggles across Create, Edit, and Detail views.
- **Inline Billing, Transaction & Section Controls (`EnrollmentDetailPage`, `TransactionEditorDialog`, `EnrollmentsPage`):**
  - Added **Edit Enrollment** quick actions on enrollment rows and the detail header, **Retry Auto-Enroll** for unassigned seats, clickable section-swap flyouts and inline unit editors on detail subject rows, **Quick Enroll (No Receipt)**, **Recalculate Balance**, **+ Record Payment**, and per-transaction **Edit** with itemized settlements.

### Fixed
- Fixed discount display on `EnrollmentDetailPage` Billing tab showing percentage and peso savings instead of formatting the discount rate as currency.
- Fixed modular surcharge calculations so modular fees are never reduced by scholarship/discount percentages.
- Bumped application, manifest, and Windows EXE/MSI installer versions from `0.10.0` to `0.11.0`.

---

## [0.10.0] - 2026-12-09

### Changed
- **Restructured Sidebar Navigation & Fluent 2 Layout (`MainWindow`, `SettingsPage`, `AdminOverviewPage`):**
  - Reorganized the left navigation rail using industry-standard SIS/ERP grouping and plain-English labels: top-level **Dashboard**, **Student Services** (**Enrollments** → *New Enrollment*, *Bulk Enrollment*, *Waitlists*, *Enrollment Period*; **Students** → *Add Student*, *Import Students*, *Documents*, *Duplicate Records*), role-adaptive **Finance & Academics** (**Finance & Billing**, **Classes & Faculty**), and **Administration** (**Users & Access**).
  - Enabled single-section accordion behavior so **Enrollments** and **Students** start collapsed and automatically collapse the sibling group when expanded, keeping the sidebar compact and ensuring **Settings** stays visible.
  - Added Fluent 2 hairline separators (`NavigationViewItemSeparator`), live theme-aware Title-Case section headers, wider `248px` pane width, descriptive tooltips, distinct Segoe Fluent icons per workflow, and a clean rounded Account Card footer with Lock and Sign Out actions.
  - Aligned tab titles, Command Palette (`Ctrl+K`, retaining legacy search keywords in subtitles), **Settings → Startup Landing Page** options, and Dashboard quick workflow buttons with the updated navigation labels.
- Bumped application, manifest, and Windows EXE/MSI installer versions from `0.9.1` to `0.10.0`.

---

## [0.9.1] - 2026-12-09

### Added
- **Live Records in Global Quick Search (`Ctrl+K`) & Direct Redirects (`MainWindow`, `AcademicsPage`, `AdminWorkspaceService`):**
  - Quick Search now fetches and displays live **Students**, **Enrollments**, and **Classes** records immediately on focus (from warm cache + parallel live refresh) and for 1+ character queries, prioritized above static pages and actions.
  - Added `/api/v1/admin/records/classes/{classId}` detail fetching (`GetClassDetailAsync`) and clickable class rows in `AcademicsPage` that open a **Class Detail & Enrolled Student Roster** dialog where clicking any student jumps straight to `StudentDetailPage`.
  - Clicking a Student, Enrollment, or Class in Quick Search now redirects cleanly to the target record and preserves its custom tab title.
  - Added double-click navigation on `StudentsPage` Master Roster rows to open `StudentDetailPage`.

### Changed
- **Fast Search & Data Fetching Performance (`App`, `SecureConnectionService`, `StudentManagementService`, `EnrollmentManagementService`, `StudentsPage`, `EnrollmentsPage`):**
  - Kept HTTP/2 connection pools warm (`SetHandlerLifetime(Timeout.InfiniteTimeSpan)`, `EnableMultipleHttp2Connections`, `MaxConnectionsPerServer = 16`) and added host-scoped endpoint capability caches to eliminate repeated 404 fallback round-trips.
  - Added in-memory TTL caches across Students, Enrollments, and Classes with instant cache-first rendering, parallel page startup, request cancellation while typing, zero-rebuild roster selection highlighting, lazy right-click context menus, and deferred dossier fetches during search typing.
- Bumped application, manifest, and Windows EXE/MSI installer versions from `0.9.0` to `0.9.1`.

### Fixed
- **Live Student & Enrollment Fetch Reliability (`StudentManagementService`, `EnrollmentManagementService`, `StudentManagementModels`, `AdminWorkspaceModels`):**
  - Eliminated null-reference crashes in legacy student directory mapping (`FromLegacyItem`) and client-side filtering, stopped double-filtering server-queried student results, mapped Laravel's `class_id`, `room_name`, `schedule_summary`, `*_year_graduated`, `lrn`, `gender`, `student_type`, `academic_year`, and `course_id` fields, and added full null-safe detail normalization plus offline cache fallback.
  - Added a graceful `/api/v1/admin/records/enrollments` detail fallback when `/api/v1/admin/enrollments/{id}` is unavailable on a server.
  - Surfaced directory fetch errors in `StudentsPage` via `PageActionInfoBar` instead of failing silently, and prevented Quick Search re-focus events from clearing active search results on click.

---

## [0.9.0] - 2026-12-09

### Changed
- **Seamless Silent In-App Updates (`AppUpdateService`, `UpdateAvailableDialog`, Inno Setup & WiX Installers):**
  - Switched the Inno Setup `.exe` installer default to per-user (`PrivilegesRequired=lowest` with `PrivilegesRequiredOverridesAllowed=dialog commandline`) so future in-app updates run with zero UAC prompts while still supporting All Users installs.
  - Added silent auto-relaunch support to both the Inno Setup `.exe` installer (`/RELAUNCH=1` with `runasoriginaluser`) and the WiX `.msi` installer (`RELAUNCHAPP=1` post-finalize custom action).
  - Updated `AppUpdateService` to detect the current installation channel (`InnoSetup`, `Msi`, `Msix`, or `Portable`), download the matching installer format, launch silent zero-wizard upgrades (`/VERYSILENT ...` for `.exe`, `msiexec /passive /norestart RELAUNCHAPP=1` for `.msi`), cleanly exit the running app (bypassing Minimize to Tray), handle cancelled UAC prompts gracefully, and prune stale update downloads.
  - Displayed the active installation channel in **Settings → Software Updates**.
- Bumped application, manifest, and Windows EXE/MSI installer versions from `0.8.0` to `0.9.0`.

---

## [0.8.0] - 2026-12-09

### Added
- **Accessible Account Sign-Out Controls:**
  - Added a dedicated **Sign Out** button (`SidebarSignOutButton`) in the main sidebar profile footer with confirmation dialog.
  - Added a **Sign Out** button in the **My Profile** hero header, the system tray right-click menu, and the `Ctrl+K` Command Palette.
- **Realtime Native Windows Notifications (`RealtimeNotificationStreamClient`, `DesktopNotificationService`):**
  - Added a trim-safe Pusher Protocol v7 / Laravel Reverb WebSocket client authenticating private channels (`private-App.Models.User.{id}`) via `/api/v1/broadcasting/auth` with automatic keepalive and exponential-backoff reconnect.
  - Dispatches every incoming realtime server notification (and 20-second live polling fallback updates) immediately as a local native Windows 10/11 toast notification via `AppNotificationManager.Default.Register(displayName, iconUri)` with an automatic Win32 `Shell_NotifyIconW` Action Center fallback for unpackaged `.exe`/`.msi` installations.
  - Clicking a native notification restores the window, navigates to the matching workspace section, and marks the notification read.

### Changed
- **Windows Default Appearance:** Updated default accent color and fallback ramp from `"Amber"` to `"System"` (Windows system accent color) alongside `AppThemePreference.System` (Follow Windows Light/Dark).
- Bumped application, manifest, and Windows EXE/MSI installer versions from `0.7.0` to `0.8.0`.

### Fixed
- Hardened `AuthSessionService.SignOutAsync` and `ForceLocalSignOut` to clear saved Windows Credential Manager tokens across active profiles, enforce a 3-second remote logout timeout so sign-out never hangs offline, close popped-out secondary windows, and reset password/MFA inputs on `SignInView`.

---

## [0.7.0] - 2026-12-09

Full Student Management suite achieving complete feature parity with the KoAkademy Admin workspace, redesigned into a native Windows 11 / Fluent Design 2 desktop experience across three milestones.

### Added
- **Full Student Management Suite & API Parity (`StudentManagementService` & Models):**
  - Complete Student Detail workspace (`StudentDetailPage`) with 8 tabs (**Academic & Schedule** with live weekly timetable, **Checklist & Grades** with Live/Student preview & inline grade editor, **Clearance & Grade Releases**, **Parents & Family**, **Education**, **Contact & Equity**, **Documents Studio**, and **Tuition & Audit**), plus a 6-card contextual sidebar and administrative dialogs.
  - Batch Spreadsheet Intake workspace (`StudentBatchIntakePage`) with CSV/TSV parsing, column mapping, server validation preview, and bulk commit workflow.
  - Duplicate Student Scanner & Merge workbench (`StudentDuplicatesPage`) with email and Name + DOB cluster detection, side-by-side Target/Source role toggles, 7-category transfer impact preview, and guarded merge confirmation.
  - Wired all Student sub-pages into the main navigation sidebar, multi-tab workspace, command palette (`Ctrl+K`), and quick search.
- **Milestone 1 — Native Guided Student Intake Studio & Quick Walk-In (`StudentFormPage`, `StudentsPage`):**
  - Redesigned `StudentFormPage` into a 2-pane Windows 11 Settings Studio with a pinned 6-section outline rail, live Student ID Card preview, `KoSettingsCardStyle` guided property rows, segmented option pills, native `CalendarDatePicker` with live age badge, `ToggleSwitch` toggles (Auto-ID, Same Address, Equity, Portal Provisioning), collapsible `Expander` optional groups, `AutoSuggestBox` program filter, Explorer drag-and-drop 1×1 photo upload, live duplicate warnings, draft recovery, and `Ctrl+S` save.
  - Upgraded the Quick Walk-In Student dialog with segmented pills, `CalendarDatePicker` + age badge, guided `ToggleSwitch` rows, and collapsible optional details.
- **Milestone 2 — Native Master-Detail Student Hub, Command Bar & Context Menus (`StudentsPage`):**
  - Elevated Students into an always-live **Master-Detail Split Hub** (`Split` default | `Table` | `Cards` segmented switcher) with zero modal overlays blocking the roster.
  - Added a native desktop Command Header (`+ New Student` `Ctrl+N`, `Walk-In` `Ctrl+Shift+Q`, `Verify Docs` with live pending count badge, `Tools ▾`, `Refresh` `F5`), 1-click triage chips, unified Filter & Saved Views flyout, and keyboard roster browsing (`↑`/`↓`, `J`/`K`, `Ctrl+Enter` open in new tab, `/` search).
  - Built a live 6-tab Student Dossier (**Summary** with clickable KPI tiles, inline Status/Level quick-edit, and 1-click `ToggleSwitch` Term Clearance; **Docs**; **Holds**; **Portal**; **Tuition**; **Profile**) with official PDF print previews (SOA, TOR, Study Schedule).
  - Attached full native Right-Click `ContextFlyout` menus across Split, Table, and Card Grid views while preserving full Table/Cards multi-select bulk operations.
- **Milestone 3 — Explorer Drag-and-Drop Documents Desk & Keyboard Triage (`StudentDocumentsHubPage`, `StudentDocumentsPage`):**
  - Upgraded the 3-pane Split Triage Desk with a sticky rapid-decision bar and keyboard triage shortcuts (**`V`** Verify, **`R`** Reject, **`P`** Physical Copy, **`W`** Waive, **`Space`/`Enter`** Lightbox, **`Alt+←/→`** Prev/Next Student, **`J`/`K`** Prev/Next Slot) plus an **`Auto`** advance toggle.
  - Added native Windows Explorer drag-and-drop upload & auto-verification onto the Split Preview Stage, right-rail checklist cards, Matrix requirement pills, every Required Checklist card in `StudentDocumentsPage`, and a multi-file **Additional Vault** drop zone with filename-based category auto-detection.
  - Added Right-Click context menus, guided segmented review dialogs with clickable rejection preset chips and notification `ToggleSwitch`, and `Ctrl+1/2/3` tab accelerators.

### Changed
- Bumped application, manifest, and Windows EXE/MSI installer versions from `0.6.0` to `0.7.0`.

---

## [0.6.0] - 2026-12-09

### Changed
- Replaced MSIX distribution packaging with self-contained Windows Setup `.exe` (Inno Setup) and enterprise `.msi` (WiX) installers with SHA-256 verification.
- Updated release workflow and auto-updater pipeline for EXE/MSI delivery.

---

## [0.5.0] - 2026-12-09

### Added
- Live WinUI 3 Fluent 2 theming engine with real-time visual tree refresh and system accent overrides.
- Redesigned `SettingsPage` into a categorized, searchable Windows 11 Fluent 2 studio.
- Redesigned `ProfilePage` with hero banner, live receipt signature preview, and password strength meter.

### Fixed
- Avoided mutating `XamlControlsResources` and polished high-DPI titlebar and profile banner rendering.

---

## [0.4.0] - 2026-12-09

### Added
- Modern transport security and secure API delegating handler hardening.
- My Profile self-service customization, avatar upload, 2FA/TOTP setup, and active device management.
- Rich desktop preferences: live accent presets, backdrop materials, startup & tab persistence, audio cues, and profile import/export.

---

## [0.3.0] - 2026-12-08

### Added
- Counter superpowers, walk-up document OCR scanning, desktop ergonomics, and offline resilience enhancements.

---

## [0.2.0] - 2026-12-08

### Added
- Multi-tab desktop shell, command palette, quick search, and initial Enrollment, Finance, Academics, and Administration workspaces.

---

## [0.1.0] - 2026-12-08

### Added
- Initial WinUI 3 / Windows App SDK desktop application foundation for KoAkademy.

[0.7.0]: https://github.com/koamishin/koakademy-desktop/compare/v0.6.0...v0.7.0
[0.6.0]: https://github.com/koamishin/koakademy-desktop/compare/v0.5.0...v0.6.0
[0.5.0]: https://github.com/koamishin/koakademy-desktop/compare/v0.4.0...v0.5.0
[0.4.0]: https://github.com/koamishin/koakademy-desktop/compare/v0.3.0...v0.4.0
[0.3.0]: https://github.com/koamishin/koakademy-desktop/compare/v0.2.0...v0.3.0
[0.2.0]: https://github.com/koamishin/koakademy-desktop/compare/v0.1.0...v0.2.0
[0.1.0]: https://github.com/koamishin/koakademy-desktop/releases/tag/v0.1.0
