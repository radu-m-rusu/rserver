# rserver

Personal server and web apps hosted on Google Cloud Run (`https://rserver.cloud.run`).

## Modules

### `/wiki` — Personal ASP.NET Core Wiki
- **Target URL:** `https://rserver.cloud.run/wiki` (and local Windows offline mode at `http://localhost:5080/wiki`)
- **Versioning:** `<VersionPrefix>.<PrNumber>` in `src/RServer.Web/RServer.Web.csproj` (e.g., `1.0.8` for PR #8), shown in the top-right corner of the wiki and at `/wiki/healthz`; `<PrNumber>` increments with each PR while `<VersionPrefix>` is updated manually.
- **Stack:** ASP.NET Core (.NET 10 LTS), Cloud Firestore (`rserver-wiki-db`) in cloud / **SQLite (`Microsoft.Data.Sqlite`)** for Windows offline mode, Personal Google Drive (`My Drive/bin`) for file/image uploads, Firebase Auth (Username/Password + Google Sign-In)
- **Key Features:** Public-read by default with per-page `Public` checkbox (checked by default), simple email/username & password sign-in (with **Forgot password?** reset link email) plus Google sign-in with auto-renewing persistent login cookies, admin user management (`/wiki/admin/users`, roles: `admin`/`editor`/`viewer`), full-text search box, append-only version history with side-by-side/unified diffs and restore, embedded images & binary file attachments, owner-only **Download Website as ZIP** offline export, **Windows `.NET 10` + SQLite offline copy** (import & edit restored ZIP contents locally with zero cloud sign-in), and **Web Sync (`/wiki/admin/sync`)** to upload and apply offline changes back to the live site with conflict diffing

## Quick Start: Run Offline Locally on Windows (.NET 10 SDK / ASP.NET Core 10)

1. **Install .NET 10 SDK** (includes ASP.NET Core 10 SDK & Runtime `Microsoft.AspNetCore.App 10.0`):
   ```powershell
   winget install Microsoft.DotNet.SDK.10
   ```
   Verify with `dotnet --list-sdks` and `dotnet --list-runtimes`.
2. **Clone and build once while online** (caches NuGet packages for offline use):
   ```powershell
   git clone https://github.com/radu-m-rusu/rserver.git
   cd rserver
   dotnet build RServer.sln
   ```
3. **Run the offline wiki** (optionally importing a downloaded ZIP from `https://rserver.cloud.run/wiki`):
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\scripts\run-offline.ps1 -ImportZip "$env:USERPROFILE\Downloads\rserver-wiki-export-YYYYMMDD-HHmmssZ.zip"
   ```
   Or run directly with `dotnet`:
   ```powershell
   dotnet run --no-restore --project src\RServer.Web -- --offline --sqlite-path .\data\rserver-wiki.db --port 5080
   ```
4. Open **`http://127.0.0.1:5080/wiki`** — you are signed in automatically as the local offline admin (`Offline Mode` badge in the top bar) with zero internet or cloud credentials required.
5. To push offline edits back to the live site, click **Export Offline Changes ZIP** at `http://127.0.0.1:5080/wiki/admin/sync`, then upload it at `https://rserver.cloud.run/wiki/admin/sync`.

See [Windows Offline SQLite Edition & Bidirectional ZIP Sync](docs/wiki/05-offline-windows-sqlite-and-sync.md) for the complete guide and troubleshooting.

## Planning & Implementation Docs

1. [Product & Architecture Plan](docs/wiki/01-product-and-architecture-plan.md)
2. [Data Model & Storage Design](docs/wiki/02-data-model-and-storage.md)
3. [ASP.NET Core Implementation Spec](docs/wiki/03-implementation-spec.md)
4. [Deployment Guide & Phased Roadmap](docs/wiki/04-deployment-and-roadmap.md)
5. [Windows Offline SQLite Edition & Bidirectional ZIP Sync](docs/wiki/05-offline-windows-sqlite-and-sync.md)
