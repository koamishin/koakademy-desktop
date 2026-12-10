# Brand Metadata & White-Labeling Guide

KoAkademy for Windows supports **Two-Tier Brand White-Labeling** (mirroring KoAkademy Mobile):

| Capability | Tier 1: Official KoAkademy App (Runtime Branding) | Tier 2: Zero-Fork White-Label Build |
|---|---|---|
| **Installed Identity** | Registered as **KoAkademy** by **Koamishin** with the official **Koamishin logo** | Compiled with your institution's exact name, publisher, logo, GUID, and installer graphics |
| **Server Connection** | Multi-server with optional **Lock Default Server** in Sign-In / Settings | Pre-locked to `brand.lockedServerUrl`; server switching UI hidden |
| **Live Icon & Name** | Auto-syncs institution name, logo, tagline, support contact, and accent color across TitleBar, Sign-In, Taskbar, System Tray, Notifications, and on-demand branded Desktop shortcuts | Compiled into PE file metadata, Start Menu, Desktop, Installed Apps (ARP), Inno Setup wizard, and WiX MSI wizard, plus live server sync |
| **Updates** | Automatic via `koamishin/koakademy-desktop` GitHub Releases | Automatic via your own `brand.updateRepo` GitHub Releases |

---

## Building a Tier 2 White-Label Release Locally

1. Copy [`docs/white-label-template/school-brand.properties`](./white-label-template/school-brand.properties) and edit your institution's metadata.
2. Generate matching Windows icons and installer banners from a local logo PNG (or directly from your running KoAkademy server):

   ```powershell
   python scripts/generate_brand_assets.py `
     --logo path/to/school-logo.png `
     --out-dir path/to/school-assets `
     --app-name "St. Jude Portal" `
     --publisher "St. Jude College" `
     --primary-color "#1B6B4A"
   ```

   *(Or pass `--server-url https://portal.stjude.edu.ph` instead of `--logo` to auto-fetch your server logo.)*

3. Publish the self-contained Windows app with `-p:BrandFile=...` and `-p:BrandAssetsDir=...`:

   ```powershell
   dotnet publish KoAkademyDesktop.csproj `
     -c Release -r win-x64 -p:Platform=x64 `
     -p:WindowsPackageType=None -p:WindowsAppSDKSelfContained=true -p:SelfContained=true `
     -p:BrandFile=path/to/school-brand.properties `
     -p:BrandAssetsDir=path/to/school-assets `
     -o publish\win-x64
   ```

4. Build the branded `.msi` and `.exe` installers:

   ```powershell
   dotnet build installer\msi\KoAkademyDesktop.Installer.wixproj `
     -c Release `
     -p:BrandFile=path/to/school-brand.properties `
     -p:BrandAssetsDir=path/to/school-assets `
     -p:ProductVersion=1.0.0.0 `
     -p:PublishDir=publish\win-x64 `
     -p:OutputName=StJudePortal-1.0.0-win-x64 `
     -p:OutputPath=dist
   ```

---

## Automated Zero-Fork CI Releases

Institutions never need to fork this repository. Create a small config repository containing:

- `school-brand.properties` (from [`docs/white-label-template/school-brand.properties`](./white-label-template/school-brand.properties))
- `.github/workflows/release.yml` (from [`docs/white-label-template/release-desktop.yml`](./white-label-template/release-desktop.yml))
- Optional `logo.png` or `brand-assets/` overlay

GitHub Actions invokes `koamishin/koakademy-desktop/.github/workflows/build-branded.yml@main` and produces signed, branded `.exe` + `.msi` installers with `SHA256SUMS.txt`.
