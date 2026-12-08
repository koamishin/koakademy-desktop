# KoAkademy Desktop

Native **WinUI 3** enterprise administrative workspace for **KoAkademy** on Windows 10/11, built with .NET 11 and the Windows App SDK.

## Highlights

- **Interactive Enrollment Studio:** Two-pane subject selector with real-time weekly timetable plotting, live clash detection, block auto-load, fee assessment breakdown, and waitlist/batch cohort workflows.
- **Native Document Preview, Print & Downloads:** Render Assessment Forms, Certificates of Enrollment (COR), Registration Forms, Grade Reports, Official eReceipts, and requirement attachments natively via `Windows.Data.Pdf`, print directly to Windows printers, or save to `Downloads` in one click.
- **Multi-Campus & Enterprise Security:** Multi-server profiles, Windows Credential Manager token vault, optional Windows Hello unlock, MFA/Passkey support, and Light/Dark Mica themes.
- **Signed MSIX Distribution & Automatic Updates:** Self-contained signed MSIX installer with native Windows `.appinstaller` background updates and an in-app GitHub Releases auto-updater with SHA-256 checksum verification.

## Installation (Windows 10/11 x64)

Download the latest release assets from [GitHub Releases](https://github.com/koamishin/koakademy-desktop/releases/latest):

1. **One-time certificate trust** (required when signed with Koamishin's self-signed organizational certificate; skip if signed with a publicly trusted CA):
   Run PowerShell **as Administrator**:
   ```powershell
   Import-Certificate -FilePath .\Koamishin-KoAkademyDesktop.cer -CertStoreLocation Cert:\LocalMachine\TrustedPeople
   ```
2. **Install KoAkademy Desktop:**
   - Double-click **`KoAkademyDesktop.appinstaller`** (recommended — enables automatic OS-level updates on launch), **or**
   - Double-click **`KoAkademyDesktop-<version>-win-x64.msix`** directly.

## Automatic Updates

KoAkademy Desktop checks [GitHub Releases](https://github.com/koamishin/koakademy-desktop/releases) automatically on startup (configurable in **Settings → Software Updates**):

- Compares the installed semantic version against the latest published release.
- Downloads the architecture-matched `.msix` installer with live progress.
- Verifies the downloaded installer against the release's **`SHA256SUMS.txt`** digest before applying the update.
- Uses Windows `PackageManager` + `RegisterApplicationRestart` for in-place MSIX upgrades (with graceful fallback to the Windows App Installer UI).

## Local Development

Prerequisites: Windows 10/11, [.NET 11 SDK](https://dotnet.microsoft.com/), and the [WinApp CLI](https://github.com/microsoft/WinAppCli) (`winget install Microsoft.winappcli`).

```powershell
# Build Debug
dotnet build KoAkademyDesktop.csproj

# Launch with MSIX debug identity
dotnet run

# Build & package a locally signed self-contained Release MSIX
winapp cert generate --manifest Package.appxmanifest --output devcert.pfx --export-cer
winapp package .\KoAkademyDesktop.csproj -c Release --arch x64 --self-contained --cert devcert.pfx --output dist\KoAkademyDesktop-dev-win-x64.msix
```

## CI/CD & Release Signing

- **`.github/workflows/ci.yml`** runs on pushes and pull requests to `main` to verify Release builds and MSIX packaging.
- **`.github/workflows/release.yml`** runs on version tags (`v*`, e.g., `v0.1.0`) or manual dispatch:
  - Stamps `Package.appxmanifest` and assembly metadata from the release tag.
  - Builds, packages, and signs a self-contained `win-x64` `.msix` installer via `winapp package` / `winapp sign`.
  - Generates `KoAkademyDesktop.appinstaller`, `Koamishin-KoAkademyDesktop.cer`, and `SHA256SUMS.txt`.
  - Publishes all assets to the GitHub Release.

### Repository Secrets for Code Signing

| Secret | Required | Purpose |
| --- | --- | --- |
| `WINDOWS_SIGNING_CERT_BASE64` | Recommended | Base64-encoded `.pfx` code-signing certificate whose Subject matches `Package.appxmanifest` (`CN=Koamishin`). Persistent across releases so in-place MSIX updates succeed seamlessly. |
| `WINDOWS_SIGNING_CERT_PASSWORD` | Recommended | Password for the `.pfx` certificate. |
| `WINDOWS_SIGNING_TIMESTAMP_URL` | Optional | RFC 3161 timestamp server URL (defaults to `http://timestamp.digicert.com`). |

To cut a new release:

```powershell
git tag -a v0.2.0 -m "KoAkademy Desktop v0.2.0"
git push origin v0.2.0
```
