# rserver — Personal Wiki Product & Architecture Plan

> **Target URL:** `https://rserver.cloud.run/wiki`  
> **Stack:** ASP.NET Core (.NET 10 LTS) · Google Cloud Run · Cloud Firestore (Free Tier) · Personal Google Drive (`My Drive/bin`) with optional Google Cloud Storage (GCS) fallback · Firebase Authentication  
> **Status:** Draft for review — no application code or cloud resources will be created until approved.

---

## 1. Goals & Scope

Build a fast, low-maintenance personal wiki hosted at `https://rserver.cloud.run/wiki` that stays within **$0/month free-tier quotas** for personal usage while providing full Markdown editing, per-page public/private visibility, version history with diffs and restore, full-text search, embedded image / binary file uploads, and one-click offline static site export as a ZIP archive.

### Confirmed Requirements

| Area | Requirement |
| :--- | :--- |
| **Platform & Runtime** | ASP.NET Core (**.NET 10 LTS**, supported through Nov 2028), containerized on Google Cloud Run |
| **URL & Mount Path** | Served at `https://rserver.cloud.run/wiki` (`UsePathBase("/wiki")`), leaving `/` clean to redirect to `/wiki` or host future `rserver` apps |
| **Database** | **Cloud Firestore (NoSQL) Free Tier** (1 GiB storage, 50K reads / 20K writes / 20K deletes per day, 10 GiB/mo egress) |
| **Access Model** | **Public-read by default**; each page has a **`Public` checkbox (checked by default)**. Unchecking makes the page private (visible only to signed-in authorized users) |
| **Authentication & Users** | **Simple username/password sign-in** (backed by Firebase Auth Email/Password with no username/password complexity rules; short usernames map to `<username>@rserver.wiki`, default admin username `radu`) **plus Google Sign-In**, persistent auto-renewing `HttpOnly` session cookies so users don't have to re-enter passwords, and an admin **Users & Access** UI (`/wiki/admin/users`) to add/manage `admin`, `editor`, and `viewer` accounts *(passwords are managed in Firebase Auth and never committed to git)* |
| **Search** | Built-in **search box** in the wiki navigation header + full search results page, searching titles, tags, and content while strictly respecting per-page `Public` visibility |
| **Version History** | Full append-only revision history per page, **diff view** (side-by-side & unified) between any two versions, and **one-click restore** to any earlier version |
| **File & Image Uploads** | Support embedded images and arbitrary binary file uploads. **Default storage target:** the **`bin`** subfolder of personal Google Drive (`https://drive.google.com/drive/my-drive` → `My Drive/bin`), behind a pluggable `IFileStorageService` that also supports an optional **GCS Bucket** backend |
| **Offline ZIP Export** | Owner-only **"Download Website as ZIP"** button on the homepage (`/wiki`) exporting a complete, self-contained static HTML copy of the wiki (including all embedded images and attachments) viewable offline directly from an extracted local folder (`file://`), plus `manifest.json` v2 metadata for SQLite restore |
| **Windows Offline Edition & Web Sync** | Run the same ASP.NET Core 10 app locally on Windows (`.NET 10 SDK`) backed by **SQLite**, restore & edit downloaded ZIP contents offline (pages, images, binary files, search, diffs), export offline changes as a ZIP, and upload/preview/apply changes back to `https://rserver.cloud.run/wiki` via `/wiki/admin/sync` with 3-way conflict diffing |
| **Workflow** | All changes delivered via **Pull Requests on feature branches** in `radu-m-rusu/rserver` |

### Non-Goals (Out of Scope for v1)

- Multi-tenant / multi-user collaborative real-time editing (CRDT/WebSockets)
- Public anonymous editing or public comment threads
- WYSIWYG rich-text block editor (Markdown with live preview is the primary editing experience)
- Automated video transcoding or multi-GB media streaming

---

## 2. High-Level System Architecture

```mermaid
flowchart TB
    subgraph Client["Browser (Public Reader or Owner)"]
        UI["Razor Pages UI<br/>(Markdown View / Editor / Search / Diff)"]
        FB["Firebase Auth JS SDK<br/>(Google Sign-In)"]
    end

    subgraph CloudRun["Google Cloud Run (us-central1, scale-to-zero)"]
        App["ASP.NET Core 10 App<br/>https://rserver.cloud.run/wiki"]
        Cache["In-Memory Cache<br/>(Page Index + Search Index)"]
        MD["Markdig + HtmlSanitizer"]
        Diff["DiffPlex Diff Engine"]
        ZipExp["IStaticSiteExporter<br/>(Offline ZIP Builder)"]
        StorageIface["IFileStorageService"]
    end

    subgraph Data["Persistence & Storage"]
        FS[("Cloud Firestore<br/>(Free Tier: pages, revisions, attachment metadata)")]
        Drive[("Personal Google Drive<br/>My Drive/bin (Default)")]
        GCS[("Google Cloud Storage<br/>(Optional Fallback Bucket)")]
        SM["Google Secret Manager<br/>(Drive OAuth Refresh Token)"]
    end

    UI -->|"HTTPS /wiki/*"| App
    FB -->|"Firebase ID Token → HttpOnly Session Cookie"| App
    App --> Cache
    App --> MD
    App --> Diff
    App --> ZipExp
    ZipExp --> MD
    ZipExp --> StorageIface
    App -->|"Google.Cloud.Firestore"| FS
    App --> StorageIface
    StorageIface -->|"Default: OAuth2 + Drive API v3"| Drive
    StorageIface -.->|"Optional: GCS SDK"| GCS
    App -->|"Load OAuth credentials"| SM
```

### Architectural Principles

1. **Modular `rserver` Layout:** Because the domain is `rserver.cloud.run` and the wiki lives at `/wiki`, the ASP.NET Core host mounts the wiki cleanly via `UsePathBase("/wiki")` (or area/route prefix) and isolates wiki business logic inside `src/RServer.Wiki/`. Additional personal tools can be mounted under other paths (e.g., `/tools`, `/notes`) later without re-architecting.
2. **Server-Side Authorization Enforcement:** Neither Firestore nor Google Drive is accessed directly from anonymous browsers. Every page read, search query, revision diff, and file download passes through ASP.NET Core, which enforces `isPublic` and owner authentication in one place.
3. **Read-Optimized for Free Tier:** Cloud Run containers hold a lightweight in-memory cache of page metadata and search tokens (refreshed on cold start and mutated synchronously on writes). Sidebar navigation and search queries cost **zero** extra Firestore reads on warm instances.
4. **Storage Abstraction:** All file operations go through `IFileStorageService`, defaulting to **Personal Google Drive (`My Drive/bin`)** while keeping **Google Cloud Storage (GCS)** as a clean drop-in configuration option (`Storage:Provider = "GoogleDrive" | "Gcs"`).

---

## 3. Core Feature Specifications

### 3.1 Per-Page Visibility (`Public` Checkbox)

- **Default State:** When creating a new wiki page, the **`Public` checkbox is checked by default** (`isPublic = true`).
- **Making a Page Private:** Unchecking **`Public`** sets `isPublic = false` on the page document and records the visibility state on that revision.
- **Enforcement Rules for Private Pages (`isPublic == false`):**
  - **Direct URL (`GET /wiki/p/{slug}`):** Returns **`404 Not Found`** to unauthenticated users (preventing slug enumeration; optionally shows a discreet "Sign in" link on the 404 page).
  - **Sidebar & Page Index:** Excluded completely for unauthenticated users; shown with a lock icon (`Private`) for the signed-in owner.
  - **Search Box & Autocomplete:** Strictly filtered out for unauthenticated users (index is partitioned or filtered before scoring).
  - **Version History & Diffs:** Unauthenticated users cannot view history or diffs for private pages (returns `404`). Furthermore, if a page was *previously* private on revisions `v1–v3` and toggled public on `v4`, unauthenticated users can only see revisions where `isPublic == true` (preventing accidental leaks of private draft history!).
  - **Attachments:** Any image or binary file linked exclusively to a private page returns `404` when requested anonymously via `/wiki/files/{id}`.

### 3.2 Version History, Diffs, and Restore

- **Append-Only Revisions:** Every save increments `currentVersion` and writes an immutable snapshot document under `wiki_pages/{slug}/revisions/{version:D6}`.
- **History Page (`/wiki/p/{slug}/history`):**
  - Lists all revisions newest-first with version number (`v1`, `v2`, ...), timestamp, author, optional change summary, visibility badge (`Public` / `Private`), and size delta.
  - Includes radio selectors (`From` / `To`) to compare **any two arbitrary revisions**, plus quick "Diff with previous" and "Restore" actions.
- **Diff Viewer (`/wiki/p/{slug}/diff?from=2&to=5&mode=split`):**
  - Computed server-side via **`DiffPlex`** (zero heavy client JS dependencies).
  - Supports toggling between **Side-by-Side** and **Unified** diff views, highlighting added/removed lines and inline word-level changes, plus metadata changes (title, tags, `Public` flag).
- **Restore (`/wiki/p/{slug}/restore/{version}`):**
  - Owner-only `POST` with CSRF antiforgery token.
  - Atomically copies the target revision's `title`, `content`, `tags`, and `isPublic` into the current page document **and appends a brand-new revision** (e.g., `v6` with `restoredFromVersion = 2` and summary `"Restored from v2"`).
  - Because restore is append-only, you can always diff or undo a restore itself.

### 3.3 Search Box

- **Placement:** Persistent search input in the wiki top navigation bar (keyboard shortcut `/` or `Ctrl+K` / `Cmd+K`), with live dropdown suggestions (`GET /wiki/api/search?q=...`) and a full results page (`GET /wiki/search?q=...`).
- **What It Searches:** Page titles (highest weight), tags, Markdown headings, and full Markdown body text — returning highlighted context snippets.
- **Privacy Guarantee:** Anonymous search queries ONLY evaluate documents with `isPublic == true`. Authenticated owner queries search all pages (tagging private hits with a lock badge).
- **Zero-Cost Scaling:** Powered by an in-memory inverted/tokenized search index maintained in ASP.NET Core, hydrated from Firestore on cold start and updated immediately on every create/edit/restore/delete.

### 3.4 File & Image Uploads (`My Drive/bin` Default + Optional GCS)

- **Embedded Images:** Drag-and-drop, paste from clipboard (`Ctrl+V`), or click "Insert Image" in the Markdown editor. Uploads to **`My Drive/bin`** via `POST /wiki/api/files/upload` and inserts `![filename](/wiki/files/{attachmentId})` at the cursor.
- **Binary File Attachments:** Upload any binary file (PDFs, ZIPs, installers, Office documents, `.bin`, etc.) via the page's Attachments panel. Inserts `[filename (size)](/wiki/files/{attachmentId})` and lists all attachments at the bottom of the page.
- **Serving & Security:** Files are streamed through ASP.NET Core at `GET /wiki/files/{attachmentId}` so:
  - Per-page `isPublic` authorization is strictly enforced before touching Drive/GCS.
  - Safe images (`image/png`, `image/jpeg`, `image/webp`, `image/gif`) render inline (`Content-Disposition: inline`).
  - SVG and arbitrary binaries are served with `Content-Disposition: attachment` and `X-Content-Type-Options: nosniff` (preventing stored XSS on `rserver.cloud.run`).
  - Public immutable attachments include `ETag` and `Cache-Control` headers so browsers cache them and minimize Drive API calls.
- **Why Personal Google Drive Uses OAuth 2.0 (Not a Service Account):** Google Drive API service accounts have **0 GB storage quota** on personal `@gmail.com` My Drive accounts and fail with `403 storageQuotaExceeded`. Therefore, the app authenticates Drive writes using the owner's **OAuth 2.0 refresh token** (stored encrypted in Secret Manager / protected config) scoped to `My Drive/bin`. See [02-data-model-and-storage.md](./02-data-model-and-storage.md) for the exact OAuth flow.

### 3.5 Offline Static Site Export ("Download Website as ZIP")

- **Homepage Button (Owner-Only):** When signed in as the wiki owner, the wiki homepage (`/wiki`) displays a **"Download Website as ZIP"** button (never rendered to unauthenticated visitors; backend enforces `[Authorize(Policy = "WikiEditor")]` + CSRF antiforgery token on `POST /wiki/admin/export-zip`).
- **True `file://` Offline Viewing:** Extracting the downloaded ZIP (`rserver-wiki-export-YYYYMMDD-HHmmssZ.zip`) into any local folder and double-clicking `index.html` opens a fully functional static copy of the wiki directly in any browser — **no local web server or internet connection required**:
  - All internal wiki links (`/wiki/p/{slug}`, `[[wikilinks]]`) are rewritten to relative `.html` file paths (`pages/{slug}.html` / `{slug}.html`).
  - All embedded images and attachments (`/wiki/files/{attachmentId}`) are fetched once from Google Drive (`My Drive/bin`) / GCS, bundled into `files/`, and rewritten to relative paths (`files/...` or `../files/...`) so every picture renders offline.
  - All CSS and offline search scripts are bundled locally under `assets/` with zero external CDN dependencies; offline search reads a static JS payload (`assets/search-index.js`) so search works under `file://` without browser CORS errors.
  - Raw Markdown sources (`markdown/{slug}.md` with YAML frontmatter) and `manifest.json` are included alongside the static HTML so the ZIP also doubles as a complete portable backup.
- **Default Export Scope:** Includes **all active pages (public + private)**, **all embedded images**, and **all linked binary attachments** by default, with optional compact toggles next to the button (e.g., *Public pages only* and *Images only / skip non-image binaries* for lighter archives).

### 3.6 Windows Offline Copy (`.NET 10` + SQLite) & Web Sync

- **Local Offline Copy on Windows:** The exact same ASP.NET Core 10 app runs locally on Windows (`dotnet run --project src\RServer.Web -- --offline` or `.\scripts\run-offline.ps1`) backed by **SQLite** (`./data/rserver-wiki.db`) at `http://localhost:5080/wiki` — requiring zero cloud credentials or internet connectivity.
- **Restoring & Editing Downloaded ZIP Contents:** Import any cloud-exported `rserver-wiki-export-*.zip` via the `/wiki/admin/sync` UI or `--import-zip <path>` CLI flag to load all pages, revision history, and embedded images/binary attachments into SQLite, then view, search, edit, diff, and attach new files locally.
- **Uploading & Applying Offline Changes on the Web Version:** Export an offline changes ZIP (`sync-bundle.json` + changed files) from the Windows offline app, upload it on **`https://rserver.cloud.run/wiki/admin/sync`**, review the **3-way dry-run diff preview** (New / Clean Update / Conflict with inline `DiffPlex` diff / Delete), and click **Apply Selected Changes** to commit approved edits as new append-only Firestore revisions and upload new attachments. See **[05-offline-windows-sqlite-and-sync.md](./05-offline-windows-sqlite-and-sync.md)** for full details.

---

## 4. Free-Tier Cost Model & Guardrails

| Component | Free-Tier Allowance | Expected Personal Wiki Usage | Risk & Guardrail |
| :--- | :--- | :--- | :--- |
| **Cloud Run** (`us-west2`) | 2M requests, 180K vCPU-s, 360K GiB-s / month | < 5K requests/mo | `--min-instances=0`, `--max=1` (Starter Tier), `--timeout=300` |
| **Cloud Firestore** (`rserver-wiki-db`) | 1 GiB storage, 50K reads / 20K writes / 20K deletes per day, 10 GiB egress/mo | < 50 MB, < 500 reads/day | In-memory index cache + HTTP `Cache-Control` headers on public pages |
| **Personal Google Drive** (`My Drive/bin`) | 5–15 GB free personal storage; Drive API Standard Tier (no cost, 5,000 req/day) | Hundreds of MB – a few GB | Browser `Cache-Control` + `ETag` on `/wiki/files/{id}` avoids repeat Drive downloads |
| **Firebase Auth** | Free for Google Sign-In / Email-Password | Owner + invited users | Role allowlist (`admin`/`editor`/`viewer`) enforced server-side |
| **Windows Local SQLite** (`./data/rserver-wiki.db`) | $0 (local disk on Windows PC) | Full offline copy + local revisions | Zero cloud usage while working offline; sync writes only changed pages |

---

## 5. Review Checklist (Windows Offline SQLite & Web Sync)

Please confirm these design defaults before we implement the Windows SQLite offline edition and Web Sync:

1. **Windows Launch Experience:** Both `.\scripts\run-offline.ps1` (auto-opens browser) and `dotnet run --project src\RServer.Web -- --offline` on `http://localhost:5080/wiki` with SQLite at `.\data\rserver-wiki.db`.
2. **Revisions in ZIP (`manifest.json` v2):** Include `revisions/{slug}.json` inside exported ZIPs by default so cloud revision history is inspectable offline in Windows SQLite.
3. **3-Way Sync Conflict Default:** Keep conflicts **unchecked by default (`Keep Cloud`)** with inline `DiffPlex` diffs; selecting **"Apply Offline"** appends a new revision `vN+1` so cloud history is never lost.
4. **Single-File SQLite Attachment Blobs:** Store offline attachment bytes inside SQLite `content_blob` so the entire offline wiki lives in one portable `.db` file.

---

## Document Index

- **[01-product-and-architecture-plan.md](./01-product-and-architecture-plan.md)** — Product requirements, architecture, free-tier budget, and review checklist *(this document)*
- **[02-data-model-and-storage.md](./02-data-model-and-storage.md)** — Cloud Firestore schema, revision transactions, Google Drive (`My Drive/bin`) design, and local SQLite schema
- **[03-implementation-spec.md](./03-implementation-spec.md)** — ASP.NET Core 10 solution layout, routes, C# interfaces, search index, `DiffPlex` diffs, ZIP export/import, and Web Sync
- **[04-deployment-and-roadmap.md](./04-deployment-and-roadmap.md)** — Cloud Run & `rserver.cloud.run` deployment, Windows offline run guide, PR roadmap, and testing plan
- **[05-offline-windows-sqlite-and-sync.md](./05-offline-windows-sqlite-and-sync.md)** — Detailed specification for Windows `.NET 10` + SQLite offline copy, ZIP restoration, and bidirectional Web Sync
