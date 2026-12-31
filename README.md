# KoAkademy Desktop

Native **WinUI 3** enterprise administrative workspace for **[KoAkademy Server](https://github.com/yukazakiri/koakademy)** on Windows 10/11, built with .NET 11 and the Windows App SDK.

[Download for Windows](https://github.com/koamishin/koakademy-desktop/releases/latest) · [Project website](https://koakademy.koamishin.com/) · [Server installation](https://koakademy.koamishin.com/koakademy/self-hosting/installation/) · [Android app](https://github.com/koamishin/koakademy-mobile) · [Report an issue](https://github.com/koamishin/koakademy-desktop/issues)

KoAkademy Desktop is a companion to the school server, not a standalone student information system. Sign in using an authorized account on a compatible server. If you are exploring the project without an institution account, the [Android preview campus](https://github.com/koamishin/koakademy-mobile#preview-demo-accounts-when-not-connected-to-a-live-server) offers a synthetic-data student and faculty experience while you evaluate the server locally.

## Highlights

- **Interactive Enrollment Studio:** Two-pane subject selector with real-time weekly timetable plotting, live clash detection, block auto-load, fee assessment breakdown, and waitlist/batch cohort workflows.
- **Native Document Preview, Print & Downloads:** Render Assessment Forms, Certificates of Enrollment (COR), Registration Forms, Grade Reports, Official eReceipts, and requirement attachments natively via `Windows.Data.Pdf`, print directly to Windows printers, or save to `Downloads` in one click.
- **Multi-Campus & Enterprise Security:** Multi-server profiles, Windows Credential Manager token vault, optional Windows Hello unlock, MFA/Passkey support, and Light/Dark Mica themes.
- **Native Windows Installers (`.exe` & `.msi`) & Automatic Updates:** Self-contained Windows Setup (`.exe`) and Enterprise Windows Installer (`.msi`) packages with no Microsoft Store or separate runtime prerequisite, plus an in-app GitHub Releases auto-updater with SHA-256 checksum verification.

## Working offline

Sign in and open student profiles while the server is reachable. If the connection drops, the student directory can show its last saved page and previously opened profiles can be edited from their cached copies. The desktop app can queue changes to a student's name, email, gender, and remarks. It encrypts the queue for the current Windows user and scopes edits to the signed-in KoAkademy account, server, and campus.

Open **Settings → Notifications & Cache → Pending Student Edits** to check the queue or sync immediately. The server applies edits to fields that still match their original values and holds the entire edit for review if a field has a different value. Review shows the original value, your edit, and the latest server value for each conflicting field. Choosing **Keep My Changes** retries against the values you reviewed.

The server needs the matching offline profile API and its database migration. New sign-ins, student creation, enrollments, payments, file uploads, and grades require a connection. Pending edits persist across app restarts. A previously saved session can reopen cached profiles without a connection.

## Editing the Student Checklist

Open the student profile, select a subject on **Student Checklist**, then choose the exact attempt to edit or use **Add New Historical Record / Retake**. Existing attempts keep their original term; choose the school year and semester when adding a new attempt. Saving requires an online KoAkademy server with the historical subject write API and does not publish a grade.

## Classes and schedules

**Classes** lists the school year and semester shown in the app's term selector. To change an existing meeting, open a class and choose **Schedule → Edit Slot**. You can change its day, times, room, or delivery mode. Server-side room and instructor conflict checks still apply. Install the matching server update before this Desktop build.

## Installation (Windows 10/11 x64)

Download the latest release assets from [GitHub Releases](https://github.com/koamishin/koakademy-desktop/releases/latest):

- **Windows Setup Installer (`.exe` — Recommended):**
  Download and run **`KoAkademyDesktop-<version>-win-x64-setup.exe`** for a guided installation with Start Menu & Desktop shortcuts, per-machine or per-user installation, and automatic in-place upgrades.
- **Windows Enterprise Installer (`.msi`):**
  Download **`KoAkademyDesktop-<version>-win-x64.msi`** for IT, Group Policy (GPO), Microsoft Intune, or unattended deployment:
  ```powershell
  msiexec /i KoAkademyDesktop-<version>-win-x64.msi /qn
  ```

## Automatic Updates

KoAkademy Desktop checks [GitHub Releases](https://github.com/koamishin/koakademy-desktop/releases) automatically on startup (configurable in **Settings → Software Updates**):

- Compares the installed semantic version against the latest published release.
- Downloads the architecture-matched `.exe` setup installer (or `.msi` fallback) with live progress.
- Verifies the downloaded installer against the release's **`SHA256SUMS.txt`** digest before launching.
- Launches the verified installer and registers with Windows Restart Manager for seamless in-place upgrades.

## Local Development

Prerequisites: Windows 10/11, [.NET 11 SDK](https://dotnet.microsoft.com/), and optionally [Inno Setup 6](https://jrsoftware.org/isinfo.php) (for building the `.exe` setup installer locally).

```powershell
# Build Debug
dotnet build KoAkademyDesktop.csproj

# Launch locally
dotnet run

# Publish self-contained unpackaged Release (win-x64)
dotnet publish KoAkademyDesktop.csproj `
  -c Release -r win-x64 -p:Platform=x64 `
  -p:WindowsPackageType=None -p:WindowsAppSDKSelfContained=true -p:SelfContained=true `
  -p:DebugSymbols=false -p:DebugType=None `
  -o publish\win-x64

# Build the .msi installer (WiX Toolset v5 via NuGet — no global install required)
dotnet build installer\msi\KoAkademyDesktop.Installer.wixproj `
  -c Release -p:ProductVersion=0.5.0.0 -p:PublishDir=publish\win-x64 `
  -p:OutputName=KoAkademyDesktop-0.5.0-win-x64 -p:OutputPath=dist

# Build the .exe setup installer (requires Inno Setup 6 / ISCC.exe)
ISCC.exe /DMyAppVersion=0.5.0 /DMyFileVersion=0.5.0.0 /DMyPublishDir=publish\win-x64 /DMyOutputDir=dist installer\inno\KoAkademyDesktop.iss
```

## CI/CD & Release Signing

- **`.github/workflows/ci.yml`** runs on pushes and pull requests to `main` to verify Debug builds, self-contained Release publishing, WiX `.msi` packaging, and Inno Setup `.exe` packaging.
- **`.github/workflows/release.yml`** runs on version tags (`v*`, e.g., `v0.6.0`) or manual dispatch:
  - Stamps `app.manifest` and assembly/file version metadata from the release tag.
  - Publishes a self-contained unpackaged `win-x64` Release build (`.NET 11` + `Windows App SDK`).
  - Builds **`KoAkademyDesktop-<version>-win-x64.msi`** (WiX Toolset v5) and **`KoAkademyDesktop-<version>-win-x64-setup.exe`** (Inno Setup 6).
  - Authenticode-signs the app executable and both installers via `signtool.exe` when signing secrets are configured.
  - Generates **`SHA256SUMS.txt`** and publishes all assets to the GitHub Release.

### Repository Secrets for Code Signing (Optional)

| Secret | Required | Purpose |
| --- | --- | --- |
| `WINDOWS_SIGNING_CERT_BASE64` | Optional | Base64-encoded `.pfx` Authenticode code-signing certificate used to sign `KoAkademyDesktop.exe`, the `.msi`, and the `.exe` setup installer. When omitted, installers are published unsigned. |
| `WINDOWS_SIGNING_CERT_PASSWORD` | Required if cert set | Password for the `.pfx` certificate. |
| `WINDOWS_SIGNING_TIMESTAMP_URL` | Optional | RFC 3161 timestamp server URL (defaults to `http://timestamp.digicert.com`). |

To cut a new release:

```powershell
git tag -a v0.6.0 -m "KoAkademy Desktop v0.6.0"
git push origin v0.6.0
```
