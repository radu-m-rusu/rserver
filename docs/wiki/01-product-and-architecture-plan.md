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
| **Offline ZIP Export** | Owner-only **"Download Website as ZIP"** button on the homepage (`/wiki`) exporting a complete, self-contained static HTML copy of the wiki (including all embedded images and attachments) viewable offline directly from an extracted local folder (`file://`) |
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

---

## 4. Free-Tier Cost Model & Guardrails

| Component | Free-Tier Allowance | Expected Personal Wiki Usage | Risk & Guardrail |
| :--- | :--- | :--- | :--- |
| **Cloud Run** (`us-central1`) | 2M requests, 180K vCPU-s, 360K GiB-s / month | < 5K requests/mo | `--min-instances=0`, `--max-instances=2`, `--memory=512Mi`, `--timeout=300` |
| **Cloud Firestore** (1 DB) | 1 GiB storage, 50K reads / 20K writes / 20K deletes per day, 10 GiB egress/mo | < 50 MB, < 500 reads/day | In-memory index cache + HTTP `Cache-Control` headers on public pages |
| **Personal Google Drive** (`My Drive/bin`) | 5–15 GB free personal storage; Drive API Standard Tier (no cost, 5,000 req/day) | Hundreds of MB – a few GB | Browser `Cache-Control` + `ETag` on `/wiki/files/{id}` avoids repeat Drive downloads |
| **Firebase Auth** | Free for Google Sign-In / Email-Password | 1 owner user | Owner email allowlist enforced server-side |
| **Optional GCS Bucket** (`us-central1` Standard) | 5 GB storage, 5K Class A / 50K Class B ops, 100 GB NA egress / month | Optional fallback | Must be regional (`us-central1`/`us-east1`/`us-west1`), never multi-region |
| **Secret Manager** | 6 active secret versions + 10K access ops/month free | 1–2 secrets (Drive OAuth + cookie signing key) | Cached in memory at startup; well within free tier |

> **Billing Safety:** Set a Google Cloud Billing Budget Alert at **USD 1.00** and **USD 5.00/month** on the GCP project before enabling custom URL mapping (`rserver.cloud.run`).

---

## 5. Review Checklist (Confirm Before Phase 1 Implementation)

Before we write application code or provision GCP resources, please review these docs and confirm:

1. **Drive Upload Scope Preference:** In `My Drive/bin`, do you want all uploaded files stored flat inside `My Drive/bin` (with unique filename prefixes like `20261223-slug-filename.png`), or organized into per-page subfolders `My Drive/bin/{slug}/`? *(Default in spec: flat inside `My Drive/bin` with clean collision-safe names so it's easy to browse.)*
2. **Private-Era Revision Protection:** If a page starts private (`v1–v3`) and is later checked `Public` (`v4`), should anonymous visitors only see `v4+` in history/diffs (default in spec), or should history always be owner-only?
3. **Upload Size Limit:** Default max single-file upload size via Cloud Run: **30 MiB** (fits within Cloud Run HTTP/1.1's 32 MiB limit; larger files can use HTTP/2 streaming or direct resumable upload). Is 30 MiB sufficient, or do you regularly need 100 MB+ binary uploads?
4. **Custom URL Availability:** Confirm we should target `https://rserver.cloud.run/wiki` (we will verify `rserver.cloud.run` availability once Google Cloud is connected in Phase 7).
5. **ZIP Export Default Scope:** By default, **"Download Website as ZIP"** includes all public + private pages, all embedded images, all linked binary attachments, and raw `.md` backups (with optional toggles for *Public only* or *Images only*). Confirm if that matches what you want.

---

## Document Index

- **[01-product-and-architecture-plan.md](./01-product-and-architecture-plan.md)** — Product requirements, architecture, free-tier budget, and review checklist *(this document)*
- **[02-data-model-and-storage.md](./02-data-model-and-storage.md)** — Cloud Firestore schema, revision transactions, Google Drive (`My Drive/bin`) OAuth & streaming design, and optional GCS provider
- **[03-implementation-spec.md](./03-implementation-spec.md)** — ASP.NET Core 10 solution layout, routes, C# interfaces, search index, `DiffPlex` diffs, Markdown/XSS handling, and UI design
- **[04-deployment-and-roadmap.md](./04-deployment-and-roadmap.md)** — Dockerfile, Cloud Run & `rserver.cloud.run` setup, OAuth/Secret Manager setup, PR-by-PR roadmap, and testing plan
