# rserver Wiki — Windows Offline SQLite Edition & Bidirectional ZIP Sync

> **Status:** Implemented (`SqliteWikiRepository`, `WikiSyncService`, `/wiki/admin/sync`, and `scripts/run-offline.ps1`).  
> **Runtime:** Same ASP.NET Core 10 (`RServer.Web` + `RServer.Wiki`) app running locally on **Windows (.NET 10 SDK)** backed by **SQLite (`Microsoft.Data.Sqlite`)**, with full import/edit of downloaded cloud ZIP archives and upload/apply sync back to `https://rserver.cloud.run/wiki`.

---

## 1. Goals & End-to-End User Workflow

Enable a seamless **work-anywhere offline loop** on a Windows machine with `.NET 10 SDK` installed — requiring **zero internet connection, zero cloud credentials, and zero duplicate frontend code**:

```mermaid
sequenceDiagram
    actor Owner as Owner (Windows PC)
    participant Cloud as Cloud Wiki (rserver.cloud.run/wiki)
    participant Local as Windows Offline Wiki (localhost:5080/wiki + SQLite)

    Owner->>Cloud: 1. Click "Download Website as ZIP"
    Cloud-->>Owner: rserver-wiki-export-YYYYMMDD.zip (static HTML + markdown + files + manifest v2)

    Owner->>Local: 2. Run .\scripts\run-offline.ps1 (or import ZIP in UI)
    Local->>Local: 3. Restore ZIP pages, revisions & files into SQLite (data/rserver-wiki.db)
    Owner->>Local: 4. Browse, search, edit Markdown, toggle Public, view diffs, add images/binaries offline
    Owner->>Local: 5. Click "Export Offline Changes ZIP" (or Full Offline ZIP)
    Local-->>Owner: rserver-wiki-sync-YYYYMMDD.zip (sync-bundle.json + changed files)

    Owner->>Cloud: 6. Open /wiki/admin/sync & upload offline ZIP
    Cloud->>Cloud: 7. 3-way dry-run comparison vs live Firestore (New / Clean Update / Conflict / Delete)
    Cloud-->>Owner: 8. Preview table + inline DiffPlex diffs for any conflicts
    Owner->>Cloud: 9. Select resolutions & click "Apply Selected Changes"
    Cloud->>Cloud: 10. Atomic Firestore revisions + Drive/chunk attachment uploads + search index refresh
```

---

## 2. Step-by-Step Windows PC Setup Guide (.NET 10 SDK & ASP.NET Core 10)

No separate desktop app or cloud credentials are required — the same ASP.NET Core 10 (`RServer.Web` + `RServer.Wiki`) application runs locally on Windows backed by SQLite.

### 2.1 Prerequisites: Install .NET 10 SDK (Includes ASP.NET Core 10)

Installing the **.NET 10 SDK** on Windows automatically includes the **ASP.NET Core 10 SDK & Runtime (`Microsoft.AspNetCore.App 10.0.x`)**, `Microsoft.NETCore.App 10.0.x`, and the `dotnet` CLI.

1. **Install via `winget` (fastest — run in Windows Terminal or PowerShell):**
   ```powershell
   winget install Microsoft.DotNet.SDK.10
   ```
   *Or download the official Windows x64 installer directly from [dotnet.microsoft.com/download/dotnet/10.0](https://dotnet.microsoft.com/download/dotnet/10.0) (choose **.NET SDK 10.0**, not just the Runtime).*

2. **Install Git for Windows** (if not already installed):
   ```powershell
   winget install Git.Git
   ```

3. **Close and reopen PowerShell**, then verify that both the **.NET 10 SDK** and **ASP.NET Core 10 Runtime** are installed:
   ```powershell
   dotnet --list-sdks
   dotnet --list-runtimes
   ```
   You should see lines similar to:
   ```text
   10.0.xxx [C:\Program Files\dotnet\sdk]
   Microsoft.AspNetCore.App 10.0.x [C:\Program Files\dotnet\shared\Microsoft.AspNetCore.App]
   Microsoft.NETCore.App 10.0.x [C:\Program Files\dotnet\shared\Microsoft.NETCore.App]
   ```

### 2.2 Clone the Repository & Restore Packages Once (While Online)

```powershell
git clone https://github.com/radu-m-rusu/rserver.git
cd rserver
dotnet build RServer.sln
```
Running `dotnet build RServer.sln` once while connected to the internet caches all NuGet packages (including `Microsoft.Data.Sqlite`, `Markdig`, and `DiffPlex`) in your local Windows NuGet cache (`%USERPROFILE%\.nuget\packages`). After that, you can run and edit your wiki **100% offline with Wi-Fi turned off** using `--no-restore` or `.\scripts\run-offline.ps1`.

### 2.3 Download Your Latest Cloud Wiki Snapshot (Optional)

1. Open `https://rserver.cloud.run/wiki` and sign in as an admin (`radurusu@yahoo.com`, `radurusu@yhotmail.com`, or Google).
2. On the homepage, click **Download Website as ZIP** to save `rserver-wiki-export-YYYYMMDD-HHmmssZ.zip` to your Windows `Downloads` folder.

### 2.4 Start the Offline Wiki Locally on Windows

| Method | Command on Windows (PowerShell / CMD) |
| :--- | :--- |
| **PowerShell script (recommended)** | `.\scripts\run-offline.ps1` *(starts on `http://127.0.0.1:5080/wiki` and opens your browser)* |
| **PowerShell + import downloaded ZIP** | `.\scripts\run-offline.ps1 -ImportZip "$env:USERPROFILE\Downloads\rserver-wiki-export-YYYYMMDD-HHmmssZ.zip"` |
| **If PowerShell blocks `.ps1` scripts** | `powershell -ExecutionPolicy Bypass -File .\scripts\run-offline.ps1 -ImportZip "$env:USERPROFILE\Downloads\rserver-wiki-export-YYYYMMDD-HHmmssZ.zip"` |
| **Direct `dotnet run` (PowerShell / CMD)** | `dotnet run --project src\RServer.Web -- --offline --sqlite-path .\data\rserver-wiki.db --port 5080` |
| **Direct `dotnet run` (100% offline, no NuGet network check)** | `dotnet run --no-restore --project src\RServer.Web -- --offline --sqlite-path .\data\rserver-wiki.db --port 5080` |
| **Using environment variables** | `$env:Wiki__StorageMode="Sqlite"; $env:Wiki__SqlitePath=".\data\rserver-wiki.db"; dotnet run --project src\RServer.Web` |

### 2.5 Offline Sign-In & Local Editing Behavior
- **Loopback-only binding:** Binds strictly to `http://127.0.0.1:5080` (configurable via `-Port` / `--port`), so your local offline copy is never exposed to external network traffic.
- **Automatic Local Offline Admin (Zero Cloud Sign-In Required):** When running with `--offline` (`Wiki:StorageMode == "Sqlite"`), cloud sign-in is bypassed automatically and your browser is signed in locally as `radu (Offline)` with full admin permissions. You will see an **`Offline Mode`** badge next to the logo in the top bar so you can always distinguish your local PC copy from the live web site.
- **Importing a ZIP After Startup:** You can also open `http://127.0.0.1:5080/wiki/admin/sync` at any time to upload and import a downloaded cloud ZIP (with a choice between **Merge & keep unsynced local edits** or **Clean replace**).
- **Full Feature Parity Offline:**
  - Create, edit, and delete Markdown pages with live preview, `[[wikilinks]]`, tags, and the **`Public` checkbox (checked by default)**
  - Top-bar search box + full `/wiki/search` results page
  - Local version history (`/wiki/p/{slug}/history`), **`DiffPlex`** split/unified diffs, and append-only restore
  - Embedded image & binary file uploads stored inside your single local SQLite file (`.\data\rserver-wiki.db`) and served at `/wiki/files/{id}`
  - Export a compact **Offline Changes ZIP** at `/wiki/admin/sync` (or a full static `file://` website ZIP from the homepage)

### 2.6 Syncing Offline Edits Back to `https://rserver.cloud.run/wiki`

1. On your local offline wiki (`http://127.0.0.1:5080/wiki/admin/sync`), click **Export Offline Changes ZIP** to download `rserver-wiki-sync-YYYYMMDD-HHmmssZ.zip`.
2. Open the live site at `https://rserver.cloud.run/wiki/admin/sync` (signed in as an admin) and upload that ZIP file.
3. Click **Preview Changes** to inspect every New page, Clean Update, Conflict (with side-by-side diffs), Delete, and new attachment.
4. Click **Apply Selected Changes** to save approved changes as new versions (`vN+1`) without overwriting previous cloud history.
5. Optionally click **Mark All Synced** on your local offline `/wiki/admin/sync` page once applied.

### 2.7 Windows Troubleshooting
- **PowerShell says *"running scripts is disabled on this system"*:** Run with bypass:
  `powershell -ExecutionPolicy Bypass -File .\scripts\run-offline.ps1`
- **Port `5080` is already in use:** Pick another port:
  `.\scripts\run-offline.ps1 -Port 5090`
- **`dotnet` is not recognized or only .NET 8/9 shows up:** Install the **.NET 10 SDK** (`winget install Microsoft.DotNet.SDK.10`) and open a fresh PowerShell window. Note that the *.NET Runtime* alone cannot run `dotnet run`; the **.NET 10 SDK** is required.
- **Completely offline launch fails during NuGet restore:** Run `dotnet build RServer.sln` once while online, then launch offline with `dotnet run --no-restore --project src\RServer.Web -- --offline`.

---

## 3. Local SQLite Storage Design (`SqliteWikiRepository`)

Uses **`Microsoft.Data.Sqlite`** (pure ADO.NET, zero EF Core migration overhead, cross-platform Windows/Linux native binary via `SQLitePCLRaw.bundle_e_sqlite3`, WAL mode enabled, auto-bootstrapped schema on startup).

### 3.1 SQLite Tables (`./data/rserver-wiki.db`)

```sql
PRAGMA journal_mode = WAL;
PRAGMA foreign_keys = ON;

CREATE TABLE IF NOT EXISTS wiki_pages (
    slug                TEXT PRIMARY KEY,
    title               TEXT NOT NULL,
    content             TEXT NOT NULL,
    excerpt             TEXT NOT NULL DEFAULT '',
    is_public           INTEGER NOT NULL DEFAULT 1,
    tags_json           TEXT NOT NULL DEFAULT '[]',
    current_version     INTEGER NOT NULL DEFAULT 1,
    content_hash        TEXT NOT NULL,
    owner_id            TEXT NOT NULL DEFAULT 'offline-admin',
    created_at          TEXT NOT NULL,
    created_by          TEXT NOT NULL DEFAULT '',
    updated_at          TEXT NOT NULL,
    updated_by          TEXT NOT NULL DEFAULT '',
    is_deleted          INTEGER NOT NULL DEFAULT 0,
    -- Sync baseline fields (populated on ZIP import, preserved across offline edits)
    base_cloud_version  INTEGER NULL,
    base_content_hash   TEXT NULL,
    is_dirty            INTEGER NOT NULL DEFAULT 0
);

CREATE TABLE IF NOT EXISTS wiki_revisions (
    slug                   TEXT NOT NULL,
    version                INTEGER NOT NULL,
    title                  TEXT NOT NULL,
    content                TEXT NOT NULL,
    is_public              INTEGER NOT NULL DEFAULT 1,
    tags_json              TEXT NOT NULL DEFAULT '[]',
    change_summary         TEXT NOT NULL DEFAULT '',
    restored_from_version  INTEGER NULL,
    content_hash           TEXT NOT NULL,
    size_bytes             INTEGER NOT NULL DEFAULT 0,
    owner_id               TEXT NOT NULL DEFAULT 'offline-admin',
    created_at             TEXT NOT NULL,
    created_by             TEXT NOT NULL DEFAULT '',
    PRIMARY KEY (slug, version)
);

CREATE TABLE IF NOT EXISTS wiki_attachments (
    id                  TEXT PRIMARY KEY,
    page_slug           TEXT NOT NULL,
    file_name           TEXT NOT NULL,
    stored_name         TEXT NOT NULL DEFAULT '',
    content_type        TEXT NOT NULL,
    size_bytes          INTEGER NOT NULL,
    is_image            INTEGER NOT NULL DEFAULT 0,
    storage_provider    TEXT NOT NULL DEFAULT 'SqliteLocal',
    external_id         TEXT NOT NULL DEFAULT '',
    storage_folder      TEXT NOT NULL DEFAULT 'local',
    drive_web_view_link TEXT NOT NULL DEFAULT '',
    sha256              TEXT NOT NULL DEFAULT '',
    owner_id            TEXT NOT NULL DEFAULT 'offline-admin',
    uploaded_at         TEXT NOT NULL,
    uploaded_by         TEXT NOT NULL DEFAULT '',
    content_blob        BLOB NULL,
    is_deleted          INTEGER NOT NULL DEFAULT 0,
    is_dirty            INTEGER NOT NULL DEFAULT 0
);

CREATE INDEX IF NOT EXISTS ix_wiki_attachments_page_slug
    ON wiki_attachments (page_slug) WHERE is_deleted = 0;

CREATE TABLE IF NOT EXISTS sync_metadata (
    key    TEXT PRIMARY KEY,
    value  TEXT NOT NULL
);
```

### 3.2 How Dirty Tracking & Sync Baselines Work
- **When importing a cloud ZIP snapshot:**
  - Each imported page is stored with `base_cloud_version = page.version`, `base_content_hash = page.contentHash`, `is_dirty = 0`.
  - Each imported attachment is stored with `content_blob` (exact file bytes from `files/`), `sha256`, `is_dirty = 0`.
- **When editing, creating, restoring, or deleting offline:**
  - Editing an existing page increments local `current_version`, appends a local revision in `wiki_revisions`, keeps `base_cloud_version` / `base_content_hash` **unchanged**, and sets `is_dirty = 1` (if edited back to match `base_content_hash`, `is_dirty` returns to `0`).
  - Creating a brand-new offline page sets `base_cloud_version = NULL`, `base_content_hash = NULL`, `is_dirty = 1`.
  - Soft-deleting an imported page sets `is_deleted = 1`, `is_dirty = 1`.
  - Uploading a new image/binary offline stores its bytes in `content_blob` (preserving its generated `attachmentId` so `![img](/wiki/files/{id})` links stay valid after syncing to cloud!) and sets `is_dirty = 1`.

---

## 4. ZIP Format v2 & Importing Restored ZIP Contents

### 4.1 Backward-Compatible `manifest.json` (Schema v2)
The **"Download Website as ZIP"** archive produced by `https://rserver.cloud.run/wiki` remains **100% viewable offline directly via `file://index.html`**, and adds two clean fields/files so the Windows SQLite app can restore exact state and perform accurate 3-way diffs later:

- **`manifest.json` (`schemaVersion: 2`):**
  - `exportedFrom`: `"https://rserver.cloud.run/wiki"`
  - `exportedAtUtc`: ISO-8601 UTC timestamp
  - `snapshotId`: unique snapshot GUID
  - `pages[]`: `{ slug, title, isPublic, tags, version, contentHash, createdAt, createdBy, updatedAt, updatedBy, htmlPath, markdownPath }`
  - `files[]`: `{ id, pageSlug, fileName, storedName, contentType, sizeBytes, isImage, sha256, zipPath, storageProvider, externalId, storageFolder }`
- **`revisions/{slug}.json` (optional toggle, enabled by default):** Lightweight JSON array of historical revisions per page so you can browse historical diffs in the Windows offline SQLite copy too!
- **`sync-bundle.json` (included in exports from the Windows Offline copy):** Lists exact dirty changes (`upsertedPages[]`, `deletedPageSlugs[]`, `addedAttachments[]`, `deletedAttachmentIds[]`) with `baseCloudVersion` and `baseContentHash` for every modified page.

### 4.2 Restoring a Downloaded ZIP into Windows SQLite
Available both via CLI (`--import-zip <path>`) and in the offline UI (`/wiki/admin/sync`):

1. **Safety check:** If the local SQLite database already has unsynced edits (`is_dirty = 1`), the UI warns and offers:
   - **Merge / Keep Unsynced Local Edits** *(default — updates clean pages from the new cloud ZIP while preserving dirty local pages)*
   - **Clean Replace (Reset Local DB from ZIP)** *(explicit confirmation required; clears local DB and loads the ZIP cleanly)*
2. **Zip-slip & Integrity Validation:** Rejects any ZIP entry containing `..`, rooted paths, or exceeding configured size bounds.
3. **Import Execution (Single SQLite Transaction):**
   - Reads `manifest.json` (also supports legacy v1 ZIPs by parsing `markdown/*.md` frontmatter and `files/*` gracefully!).
   - Restores every page's Markdown body, title, tags, `isPublic`, `base_cloud_version`, `base_content_hash`, optional revision history (`revisions/*.json`), and all bundled images/binary attachments into SQLite.
   - Rehydrates `ISearchIndexService` immediately so search, sidebar, and editing reflect the restored ZIP right away.

---

## 5. Web Version: Upload & Apply Changes from Offline Copy

On the live web version (`https://rserver.cloud.run/wiki`), signed-in **Admins** (`[Authorize(Policy = "WikiAdmin")]`) get a **"Sync Offline Copy"** page at **`/wiki/admin/sync`** (linked in the top navigation bar and homepage Owner toolbar).

### 5.1 Step 1 — Upload & Dry-Run Preview (`POST /wiki/admin/sync/preview`)
Admin uploads either:
- A compact **Offline Changes ZIP** (`rserver-wiki-sync-*.zip` containing `sync-bundle.json` + new/changed `files/*`), **or**
- A full **Offline Website ZIP** (`rserver-wiki-export-*.zip` exported from the Windows SQLite app).

The server performs a **non-destructive 3-way comparison** against live Cloud Firestore (`rserver-wiki-db`) and classifies every item:

| Classification | Condition | Default Action |
| :--- | :--- | :--- |
| **New Page** | Slug does not exist (or was deleted) in Cloud Firestore | Checked (`Create as v1`) |
| **Clean Update (Fast-Forward)** | Cloud `contentHash == incoming.baseContentHash` and `incoming.contentHash != cloud.contentHash` | Checked (`Update as vN+1`) |
| **Unchanged** | Cloud `contentHash == incoming.contentHash` | Skipped automatically (0 Firestore writes) |
| **Conflict** | Cloud was modified since export (`cloud.contentHash != incoming.baseContentHash` AND `cloud.contentHash != incoming.contentHash`) | **Unchecked by default (`Keep Cloud`)**; shows expandable **`DiffPlex`** split/unified diff (`Live Cloud vN` vs `Incoming Offline`) with option to choose **`Apply Offline as vN+1`** |
| **Deleted Page** | Page was deleted offline and still exists in Cloud | **Unchecked by default** (explicit opt-in before soft-deleting in Cloud) |
| **New Attachment** | Attachment ID/SHA-256 not yet in Cloud | Checked (`Upload to My Drive/bin + chunk cache`) |
| **Deleted Attachment** | Attachment deleted offline | **Unchecked by default** (explicit opt-in) |

> **Zero Data Loss Guarantee:** Even when an admin explicitly resolves a conflict by choosing **"Apply Offline"**, Cloud Firestore **never overwrites history** — it saves the incoming offline content as a **brand-new sequential revision (`vN+1`)** with change summary `"Synced from offline copy (conflict resolved)"`, so the previous cloud revision `vN` remains intact in `/history` and can always be diffed or restored!

### 5.2 Step 2 — Apply Approved Changes (`POST /wiki/admin/sync/apply`)
- CSRF-protected `POST` submitting the staged `syncPreviewId` (stored briefly in server memory with a 30-minute sliding TTL, keyed to the admin's UID — zero extra Firestore storage used for abandoned previews!) plus the admin's selected checkboxes (`applySlugs[]`, `deleteSlugs[]`, `applyAttachmentIds[]`, `deleteAttachmentIds[]`).
- For each approved page:
  - Runs `IWikiRepository.SavePageAsync` atomically in Firestore (`expectedVersion = -1` for admin-approved apply, recording change summary `"Synced from offline copy"`).
  - Updates `ISearchIndexService` immediately.
- For each approved new attachment:
  - Uploads to personal Google Drive **`My Drive/bin`** if `X-Drive-Access-Token` is active in the browser session AND caches bytes (`<= 8 MiB`) in Firestore chunks, preserving the exact `attachmentId` so every `![img](/wiki/files/{id})` link written offline renders immediately on `https://rserver.cloud.run/wiki`!
- Renders a clear **Sync Summary Report** showing counts of created, updated, conflict-resolved, deleted, and skipped pages/attachments, with direct links to each updated page and its new diff.

---

## 6. Security & Guardrails

- **Admin-Only Sync Endpoints:** `/wiki/admin/sync`, `POST /wiki/admin/sync/preview`, and `POST /wiki/admin/sync/apply` require `[Authorize(Policy = "WikiAdmin")]` + ASP.NET Core Antiforgery CSRF tokens on the live cloud site.
- **ZIP Hardening:** Strict zip-slip path rejection (`..`, rooted paths), max archive size check (default 100 MiB), max uncompressed entry size / zip-bomb ratio cap, and Markdown sanitization on render.
- **No Cloud Credentials in Offline Mode:** `Wiki:StorageMode = "Sqlite"` never loads Firebase Admin SDK or GCP ADC credentials, making it completely safe and instant to run on any Windows PC with `.NET 10 SDK`.
- **No Unintended Private Exposure:** Every synced page preserves its exact `isPublic` checkbox state (`true`/`false`) from the offline SQLite copy; private pages remain private on upload.

---

## 7. Review Decisions to Confirm Before Implementation

1. **Windows Launch Experience:** Confirm you'd like both a one-command PowerShell script (`.\scripts\run-offline.ps1`) and direct `dotnet run --project src\RServer.Web -- --offline` support, running on `http://localhost:5080/wiki` with local SQLite at `.\data\rserver-wiki.db`.
2. **Offline Revisions in ZIP:** Include historical revisions (`revisions/{slug}.json`) inside the downloaded ZIP by default so you can inspect cloud version history offline in Windows SQLite (adds minimal text size)? *(Recommended: **Yes**.)*
3. **Sync Conflict Default:** Keep conflicts **unchecked by default (`Keep Cloud`)** with inline `DiffPlex` preview so you must explicitly choose **"Apply Offline (as vN+1)"** for any page edited in both places? *(Recommended: **Yes**.)*
4. **Offline Attachment Storage:** Store attachment bytes inside SQLite `content_blob` (single self-contained `.db` file easy to back up/move) rather than separate loose files on disk? *(Recommended: **Yes**, simple single-file SQLite DB.)*
