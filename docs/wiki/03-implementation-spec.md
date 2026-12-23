# rserver Wiki — ASP.NET Core Implementation Specification

This document details the **.NET 10 LTS** solution structure, packages, routes, services, search index, diff engine, UI components, and security controls.

---

## 1. Repository & Solution Layout

Structured so `/wiki` is cleanly modularized and `rserver` can host additional services under other paths later:

```text
rserver/
├── README.md
├── .gitignore
├── Dockerfile                          # Multi-stage .NET 10 build → slim runtime image
├── RServer.sln
├── docs/
│   └── wiki/
│       ├── 01-product-and-architecture-plan.md
│       ├── 02-data-model-and-storage.md
│       ├── 03-implementation-spec.md
│       └── 04-deployment-and-roadmap.md
├── src/
│   ├── RServer.Web/                    # ASP.NET Core 10 host (Program.cs, Razor Pages, wwwroot)
│   │   ├── Program.cs                  # UsePathBase("/wiki"), DI registration, auth, middleware
│   │   ├── appsettings.json
│   │   ├── Pages/
│   │   │   ├── Shared/
│   │   │   │   ├── _Layout.cshtml      # Top bar (Search Box + Auth), Sidebar tree, Theme toggle
│   │   │   │   └── _PageSidebar.cshtml
│   │   │   ├── Index.cshtml            # /wiki (loads "home" page + owner "Download Website as ZIP" button)
│   │   │   ├── ViewPage.cshtml         # /wiki/p/{slug} (rendered Markdown + attachments)
│   │   │   ├── EditPage.cshtml         # /wiki/p/{slug}/edit (editor + Public checkbox + uploader)
│   │   │   ├── History.cshtml          # /wiki/p/{slug}/history (version list + compare + restore)
│   │   │   ├── Diff.cshtml             # /wiki/p/{slug}/diff (side-by-side / unified diff view)
│   │   │   ├── Search.cshtml           # /wiki/search?q=... (full-text search results)
│   │   │   ├── Login.cshtml            # /wiki/login (Firebase Google Sign-In)
│   │   │   └── Admin/
│   │   │       └── Storage.cshtml      # /wiki/admin/storage (Drive My Drive/bin OAuth & status)
│   │   ├── Endpoints/
│   │   │   ├── AuthEndpoints.cs        # POST /wiki/auth/session, POST /wiki/auth/logout
│   │   │   ├── SearchEndpoints.cs      # GET /wiki/api/search?q=...
│   │   │   ├── FileEndpoints.cs        # POST /wiki/api/files/upload, GET/DELETE /wiki/files/{id}
│   │   │   ├── ExportEndpoints.cs      # POST /wiki/admin/export-zip (streaming static offline ZIP)
│   │   │   └── DriveOAuthEndpoints.cs  # GET /wiki/admin/storage/drive/connect & callback
│   │   └── wwwroot/
│   │       ├── css/wiki.css            # Clean responsive light/dark styles + diff colors
│   │       └── js/
│   │           ├── editor.js           # Live preview debounce, drag/drop/paste upload, Ctrl+S
│   │           ├── search.js           # "/" & Ctrl+K shortcut, instant search dropdown
│   │           └── auth.js             # Firebase client sign-in → session cookie exchange
│   └── RServer.Wiki/                   # Class library (domain models, services, repositories)
│       ├── Models/
│       │   ├── WikiPage.cs
│       │   ├── WikiRevision.cs
│       │   ├── WikiAttachment.cs
│       │   ├── DiffResult.cs
│       │   ├── SearchHit.cs
│       │   └── StaticExportOptions.cs
│       ├── Abstractions/
│       │   ├── IWikiRepository.cs
│       │   ├── IFileStorageService.cs
│       │   ├── ISearchIndexService.cs
│       │   ├── IMarkdownService.cs
│       │   ├── IDiffService.cs
│       │   └── IStaticSiteExporter.cs
│       ├── Repositories/
│       │   ├── FirestoreWikiRepository.cs
│       │   └── InMemoryWikiRepository.cs   # Local dev & fast unit/integration tests
│       ├── Storage/
│       │   ├── GoogleDriveFileStorageService.cs
│       │   ├── GcsFileStorageService.cs
│       │   └── LocalDiskFileStorageService.cs  # Local dev without Drive OAuth
│       └── Services/
│           ├── MarkdigMarkdownService.cs
│           ├── DiffPlexDiffService.cs
│           ├── InMemorySearchIndexService.cs
│           ├── StaticSiteZipExporter.cs
│           ├── OfflineHtmlRewriter.cs
│           └── SlugNormalizer.cs
└── tests/
    └── RServer.Wiki.Tests/             # xUnit unit & WebApplicationFactory integration tests
        ├── MarkdownServiceTests.cs
        ├── DiffServiceTests.cs
        ├── SearchIndexVisibilityTests.cs
        ├── RevisionAndRestoreTests.cs
        ├── StaticSiteExportTests.cs
        └── AccessControlIntegrationTests.cs
```

---

## 2. Technology Stack & NuGet Dependencies

| Package | Purpose |
| :--- | :--- |
| **Target Framework:** `net10.0` | .NET 10 LTS (supported through Nov 14, 2028) |
| `Google.Cloud.Firestore` | Native Cloud Firestore SDK (transactions, subcollections, queries) for Cloud Run mode |
| `Microsoft.Data.Sqlite` | Lightweight single-file SQLite backend (`SqliteWikiRepository`) for Windows `.NET 10` offline mode |
| `Google.Apis.Drive.v3` | Google Drive v3 API for uploading/streaming files in `My Drive/bin` |
| `Google.Apis.Auth` | OAuth 2.0 refresh token management for personal Google Drive |
| `Google.Cloud.Storage.V1` | Optional GCS Bucket storage provider |
| `Google.Cloud.SecretManager.V1` | Optional runtime loading of Drive OAuth secrets on Cloud Run |
| `FirebaseAdmin` | Server-side verification of Firebase ID tokens during login |
| `Markdig` | Fast CommonMark + GitHub Flavored Markdown (tables, task lists, fenced code, autolinks) |
| `HtmlSanitizer` (Ganss.Xss) | Strict HTML allowlist sanitization after Markdown rendering (XSS defense) |
| `DiffPlex` | Server-side side-by-side and inline/unified diff generation |
| `xunit` + `Microsoft.AspNetCore.Mvc.Testing` | Automated unit and HTTP integration testing |

---

## 3. Routing & URL Map (`/wiki` Path Base)

In `Program.cs`, the app listens on `PORT` (default `8080` on Cloud Run), configures `ForwardedHeaders` (for Cloud Run TLS proxy), redirects exact `/` to `/wiki`, and mounts all wiki routes under `/wiki`:

| Method | Path | Auth | Behavior |
| :--- | :--- | :--- | :--- |
| `GET` | `/` | Public | `302 Redirect` → `/wiki` |
| `GET` | `/wiki` | Public | Renders the `home` wiki page (or onboarding prompt if `home` doesn't exist yet) |
| `GET` | `/wiki/p/{slug}` | Public if `isPublic`, else Owner | Renders Markdown page, tags, TOC, metadata, and page attachments |
| `GET` | `/wiki/new` | Owner | Opens editor prefilled for a new page (**`Public` checkbox checked by default**) |
| `GET` | `/wiki/p/{slug}/edit` | Owner | Opens Markdown editor with current content, `Public` checkbox, tags, change summary |
| `POST` | `/wiki/p/{slug}/edit` | Owner + CSRF | Saves page & appends immutable revision atomically in Firestore |
| `POST` | `/wiki/p/{slug}/delete` | Owner + CSRF | Soft-deletes page and removes it from search/sidebar index |
| `GET` | `/wiki/p/{slug}/history` | Public (public revisions only) / Owner (all) | Lists revisions with compare selectors and restore actions |
| `GET` | `/wiki/p/{slug}/diff` | Public (if both revisions public) / Owner | Query params: `?from={v1}&to={v2}&mode=split\|unified`. Shows diff |
| `POST` | `/wiki/p/{slug}/restore/{version}` | Owner + CSRF | Atomically restores target revision as a brand-new revision |
| `GET` | `/wiki/search?q={query}` | Public (public pages) / Owner (all) | Full-page search results with highlighted snippets and visibility filter |
| `GET` | `/wiki/api/search?q={query}` | Public (public pages) / Owner (all) | Fast JSON autocomplete hits (top 10) for top-bar search box |
| `POST` | `/wiki/api/preview` | Owner + CSRF | Renders Markdown to sanitized HTML for live editor preview |
| `POST` | `/wiki/api/files/upload` | Owner + CSRF | Uploads image or binary file to `My Drive/bin` (default) or GCS |
| `GET` | `/wiki/files/{id}` | Public if owning page `isPublic`, else Owner | Streams image inline or binary as attachment with `ETag` + `nosniff` |
| `DELETE` | `/wiki/files/{id}` | Owner + CSRF | Deletes attachment from Drive/GCS and removes Firestore metadata doc |
| `GET` | `/wiki/login` | Public | Renders simple Username/Password sign-in form (no complexity rules) + Google Sign-In via Firebase Auth |
| `POST` | `/wiki/auth/session` | Firebase ID Token | Verifies ID token + role (`admin`/`editor`/`viewer`) → issues 14-day `HttpOnly` Firebase Session Cookie (silently auto-renewed) |
| `GET` | `/wiki/auth/status` | Public | Returns current session authentication & role status for silent cookie keepalive |
| `POST` | `/wiki/auth/logout` | Signed-in | Clears auth cookie and signs out Firebase client persistence |
| `GET/POST` | `/wiki/admin/users` | Admin + CSRF | Add simple username/password accounts, assign roles (`admin`/`editor`/`viewer`), reset passwords, or delete users via Firebase Admin SDK |
| `GET` | `/wiki/admin/sync` | Admin (Cloud) / Local Admin (Offline) | In **Offline SQLite mode**: import cloud ZIP snapshot & export offline changes ZIP. In **Cloud mode**: upload offline ZIP, inspect 3-way diffs, and apply changes |
| `POST` | `/wiki/admin/sync/import-zip` | Local Admin + CSRF (Offline) | Restores a downloaded `rserver-wiki-export-*.zip` (pages, revisions, images/binaries) into local SQLite |
| `POST` | `/wiki/admin/sync/export-changes` | Local Admin + CSRF (Offline) | Streams a compact `rserver-wiki-sync-*.zip` (`sync-bundle.json` + changed files) ready to upload to the live web wiki |
| `POST` | `/wiki/admin/sync/preview` | Admin + CSRF (Cloud) | Parses uploaded offline ZIP and runs a non-destructive 3-way comparison vs Firestore with inline `DiffPlex` conflict diffs |
| `POST` | `/wiki/admin/sync/apply` | Admin + CSRF (Cloud) | Applies approved page creations, updates, conflict resolutions (as new revisions), deletions, and attachment uploads atomically |
| `POST` | `/wiki/admin/export-zip` | Editor/Admin + CSRF | Streams a self-contained offline static copy of the wiki (HTML, CSS, offline search, images, attachments, raw Markdown, `manifest.json` v2, and `revisions/*.json`) as a `.zip` download |
| `GET` | `/wiki/healthz` | Public | Lightweight `200 OK` liveness check for Cloud Run |

---

## 4. Core Service Specifications

### 4.1 Authentication, Persistent Cookies & Multi-User Management

- **Two Sign-In Methods (Backed by Firebase Authentication — Zero Passwords in Git or Firestore):**
  1. **Simple Username & Password (`/wiki/login`):** Accepts simple usernames with **no complexity requirements** (short usernames like `radu` or `alice` automatically map to `<username>@rserver.wiki`; full emails are used as-is). Passwords have **no uppercase/symbol complexity requirements** (only Firebase Authentication's 6-character minimum). Authenticates via Firebase Auth `signInWithEmailAndPassword` with `browserLocalPersistence`.
  2. **Google Sign-In (`/wiki/login`):** Uses Firebase Auth `signInWithPopup(auth, new GoogleAuthProvider())` (also requests `drive.file` scope for personal `My Drive/bin` uploads).
- **Effectively Non-Expiring Cookie Caching (Sliding Renewal):**
  - `POST /wiki/auth/session` verifies the Firebase ID token via `FirebaseAdmin` SDK and issues an official **`HttpOnly; Secure; SameSite=Lax` Firebase Session Cookie** set to Firebase's maximum **14-day** lifetime (`__rserver_fb_session`).
  - `wwwroot/js/auth-keepalive.js` runs silently on every page load using Firebase's persistent `browserLocalPersistence` refresh token and automatically renews the 14-day server cookie every 24 hours (or restores it immediately if expired) — so users **never have to re-enter their password** until they explicitly click **Sign out**.
- **Roles & Multi-User Management (`/wiki/admin/users`):**
  - Roles stored in `wiki_users/{uid}`: **`admin`** (full wiki edit + manage users + ZIP export), **`editor`** (create/edit/delete pages + view private pages + upload files), **`viewer`** (sign in to view private pages & private search results).
  - Default bootstrap admin accounts: the owner's Google email (`radumrusu@gmail.com`) and the default admin username alias `radu` (`radu@rserver.wiki`). Passwords are set securely in **Firebase Authentication** (via `/wiki/admin/users` or Firebase Console) and are never stored in source control or docs.
- **Authorization Policies:** `[Authorize(Policy = "WikiAdmin")]` protects `/wiki/admin/users`; `[Authorize(Policy = "WikiEditor")]` protects page editing, revision restores, file uploads, and ZIP exports; `CanViewPrivatePages()` grants private page/search/attachment read access to `admin`, `editor`, and `viewer` accounts.

### 4.2 Markdown Rendering & `[[WikiLinks]]` (`MarkdigMarkdownService`)

- **Pipeline:** `Markdig` configured with:
  - `UseAdvancedExtensions()` (tables, task lists, footnotes, auto-identifiers for heading anchors, fenced code blocks)
  - Custom lightweight inline extension converting `[[Page Title]]` or `[[slug|Label]]` into `<a href="/wiki/p/{normalized-slug}">Label</a>` (styling missing target slugs with a subtle dashed underline so broken/to-be-created links are immediately visible).
- **Sanitization:** Raw HTML output is passed through **`HtmlSanitizer`** with a strict allowlist of tags (`h1`–`h6`, `p`, `a`, `img`, `pre`, `code`, `table`, `thead`, `tbody`, `tr`, `th`, `td`, `ul`, `ol`, `li`, `blockquote`, `hr`, `input[type=checkbox,disabled]`, `details`, `summary`, `span`, `div`) and URL schemes (`https`, `http`, `mailto`, relative `/wiki/`). Disallows `<script>`, `<iframe>`, `javascript:` URLs, and inline `on*` event handlers.

### 4.3 Search Box & Cached Full-Text Index (`InMemorySearchIndexService`)

To deliver instant search **without paying Firestore reads per search** or adding external search infrastructure:

1. **Lazy Hydration:** On first request after a Cloud Run cold start, `InMemorySearchIndexService` loads active `wiki_pages` once into an in-memory thread-safe dictionary (`ConcurrentDictionary<string, IndexedPage>`), storing normalized title tokens, tag tokens, heading tokens, plain-text body, `isPublic`, and `updatedAt`.
2. **Synchronous Write-Through Updates:** Every `SavePageAsync`, `RestoreRevisionAsync`, and `DeletePageAsync` immediately updates/removes that page in the in-memory index. A background TTL refresh (e.g., every 10 minutes if multiple Cloud Run instances ever spin up) keeps replicas consistent.
3. **Scoring & Filtering:**
   - **Visibility gate first:** If `!isAuthenticatedEditor`, immediately filter to `p.IsPublic == true` before any scoring or snippet extraction.
   - **Weighted relevance score:** Exact title match (`+100`) > title token match (`+40`) > tag match (`+30`) > heading match (`+20`) > body token match (`+5` per term, capped), with phrase bonus and recency tiebreaker.
   - **Snippet Generation:** Extracts a ~160-character window around the first matched term in plain text, HTML-encodes it safely, and wraps matching substrings in `<mark>`.
4. **UI Experience:**
   - Search box in top nav bar supports `/` and `Ctrl+K` / `Cmd+K` focus shortcuts.
   - Typing debounces 150ms to `GET /wiki/api/search?q=...` and renders a keyboard-navigable dropdown (`↑`/`↓`/`Enter`).
   - Pressing `Enter` opens `/wiki/search?q=...` with full snippets and tag badges.

### 4.4 Version Diff Engine (`DiffPlexDiffService`)

- Uses **`DiffPlex.DiffBuilder.SideBySideDiffBuilder`** (for split view) and **`InlineDiffBuilder`** (for unified view).
- Compares two `WikiRevision` snapshots (`from` and `to`), returning:
  - Metadata diff header: Title changed (`Old → New`), Visibility changed (`Public → Private` or vice versa), Tags added/removed.
  - Line-numbered diff hunks with collapse option for long unchanged blocks (context radius: 3 lines by default, with "Show full file" toggle).
  - Character/word-level inline highlight spans for modified lines.
- All diff text is HTML-encoded via Razor (`@piece.Text`) — raw Markdown source is diffed safely with zero XSS risk.

### 4.5 Offline Static Site ZIP Export (`StaticSiteZipExporter`)

Allows the signed-in owner to click **"Download Website as ZIP"** on the homepage (`/wiki`) and extract a completely self-contained static website that opens directly from disk via `file://` in any browser (including all embedded images, attachments, CSS, and client-side search, with no local server needed).

#### Generated ZIP Directory Structure

```text
rserver-wiki-export-YYYYMMDD-HHmmssZ/
├── index.html                           # Offline homepage (renders "home" page + full page index + search box)
├── assets/
│   ├── wiki.css                         # Self-contained stylesheet (light/dark theme, typography, code styling)
│   ├── offline-search.js                # Pure vanilla JS search over window.WIKI_SEARCH_INDEX (zero fetch() calls)
│   └── search-index.js                  # Embedded JS payload: window.WIKI_SEARCH_INDEX = [...]
├── pages/
│   ├── home.html                        # Static rendered HTML for each wiki page
│   ├── linux-networking.html
│   └── ...
├── files/
│   ├── {attachmentId}-{safeFileName}    # All embedded images and attached binary files (deduplicated)
│   └── ...
├── markdown/
│   ├── home.md                          # Raw Markdown source with YAML frontmatter (portable backup)
│   └── ...
└── manifest.json                        # Export metadata (UTC timestamp, page/file counts, SHA-256 checksums, warnings)
```

#### Relative-Path Rewriting (`OfflineHtmlRewriter`)

Standard root-relative URLs (`/wiki/p/slug`, `/wiki/files/{id}`, `/wiki/css/wiki.css`) break when opened directly via `file://`. Before writing each HTML page to the ZIP, `OfflineHtmlRewriter` rewrites internal paths relative to the file's depth:

| Original URL in Rendered HTML | Rewritten in `index.html` | Rewritten in `pages/{slug}.html` |
| :--- | :--- | :--- |
| `/wiki` or `/wiki/` | `index.html` | `../index.html` |
| `/wiki/p/{targetSlug}` (with optional `#anchor`) | `pages/{targetSlug}.html#anchor` | `{targetSlug}.html#anchor` |
| `/wiki/files/{attachmentId}` (both `<img src>` and `<a href>`) | `files/{attachmentId}-{safeFileName}` | `../files/{attachmentId}-{safeFileName}` |
| `/wiki/css/wiki.css` | `assets/wiki.css` | `../assets/wiki.css` |

#### `file://`-Safe Offline Search
Browsers block `fetch('./search-index.json')` on `file://` origins due to CORS. Instead, `StaticSiteZipExporter` writes `assets/search-index.js` defining `window.WIKI_SEARCH_INDEX = [...]` (containing titles, tags, relative page paths, and plain-text excerpts) and loads it via a normal `<script>` tag so the offline search box works reliably on Windows, macOS, and Linux directly from an extracted folder.

#### Streaming, Performance & Guardrails
- **Direct Streaming:** Uses `.NET`'s `System.IO.Compression.ZipArchive` (`ZipArchiveMode.Create`, `leaveOpen: true`) writing directly to `HttpResponse.Body` — never buffers the full ZIP archive in RAM.
- **Smart Compression:** Uses `CompressionLevel.NoCompression` (`Store`) for already-compressed formats (`.png`, `.jpg`, `.jpeg`, `.webp`, `.gif`, `.pdf`, `.zip`, `.gz`, `.mp4`) and `CompressionLevel.Optimal` for text assets (`.html`, `.css`, `.js`, `.md`, `.json`).
- **Deduplication & Concurrency Lock:** Each unique `attachmentId` referenced across pages (or attached to included pages) is streamed from `IFileStorageService` (`My Drive/bin` or GCS) **at most once**. A `SemaphoreSlim(1, 1)` serializes exports so accidental double-clicks cannot spawn parallel Drive downloads.
- **Export Options (`StaticExportOptions`):**
  - `IncludePrivatePages` (default: `true` for owner) — when `false`, strips private pages, their attachments, and their search index entries to produce a clean shareable public bundle.
  - `IncludeBinaryAttachments` (default: `true`) — always includes embedded images; unchecking skips non-image binary attachments for a smaller archive.

---

## 5. UI / UX Design Summary

- **No Heavy SPA Build Chain:** Clean server-rendered Razor Pages + small vanilla ES modules (`editor.js`, `search.js`, `auth.js`) and modern CSS variables (automatic light/dark mode with manual toggle). Fast cold starts and minimal bundle weight.
- **Layout:**
  - **Top Bar:** Brand (`rserver / wiki`), **Search Box** (`Ctrl+K`), `+ New Page` button (when signed in), Theme toggle, Sign In / Owner badge, and the auto-incrementing **version pill** (`<VersionPrefix>.<PrNumber>`, e.g., `1.0.8` for PR #8, read from `src/RServer.Web/RServer.Web.csproj`) in the top-right corner.
  - **Homepage (`/wiki`) Owner Actions:** Displays a **"Download Website as ZIP"** button (with compact optional checkboxes for *Include private pages* and *Include binary attachments*, both checked by default) visible **only when signed in as the owner**. Clicking submits a CSRF-protected `POST /wiki/admin/export-zip` and streams the downloadable `.zip` archive with a loading state indicator.
  - **Left Sidebar (collapsible on mobile):** Page list grouped by tags or alphabetical, lock icon next to private pages (owner-only), recent edits.
  - **Main Reading Pane:** Clean typography (`max-width: 78ch`), breadcrumb + `Public`/`Private` badge, `Edit` & `History (vN)` buttons, Table of Contents, rendered Markdown, and collapsible **Attachments** list at the bottom.
- **Editor View (`/wiki/p/{slug}/edit`):**
  - Title & Slug inputs
  - **`[x] Public` checkbox** (checked by default for new pages; clear helper text: *"Uncheck to make this page private — visible only when signed in"*)
  - Tags input + optional Change Summary field (e.g., *"Updated deployment steps"*)
  - Split Markdown editor & live sanitized preview pane
  - Drag-and-drop / clipboard paste upload zone (uploading to `My Drive/bin`) + explicit **"Upload File / Image"** button with progress indicator

---

## 6. Security & Hardening Checklist

- [ ] **XSS Prevention:** All rendered Markdown passes through `HtmlSanitizer`; all search snippets and diff lines are HTML-encoded.
- [ ] **Binary Upload Safety:** `X-Content-Type-Options: nosniff`, `Content-Security-Policy: default-src 'none'; sandbox`, and `Content-Disposition: attachment` for non-raster/SVG/binary files.
- [ ] **CSRF Protection:** ASP.NET Core Antiforgery tokens enforced on every `POST` / `DELETE` endpoint and form (including `POST /wiki/admin/export-zip`).
- [ ] **Owner-Only ZIP Export:** `POST /wiki/admin/export-zip` requires `[Authorize(Policy = "WikiEditor")]`, serializes concurrent requests, sanitizes ZIP entry paths against zip-slip (`..`), and omits private pages/attachments when `IncludePrivatePages = false`.
- [ ] **Anti-Enumeration for Private Pages & Attachments:** Return `404 Not Found` (not `403 Forbidden`) to anonymous users requesting private slugs, private revisions, or private attachments.
- [ ] **Private-Era Revision Protection:** Anonymous users cannot inspect historical revisions whose `isPublic` was `false`.
- [ ] **Secrets Hygiene:** Drive OAuth Client Secret, Refresh Token, and Data Protection keys live in Google Secret Manager (never committed to git; blocked by `.gitignore`).
- [x] **Admin Allowlist & Password Reset:** Bootstrap admin accounts (`radumrusu@gmail.com`, `radurusu@yahoo.com`, `radurusu@hotmail.com`, and `radu@rserver.wiki`) plus admin-provisioned users in `wiki_users` are authorized; Google Sign-In requires verified emails while Email/Password accounts work immediately and support self-service password reset links via the **Forgot password?** button on `/wiki/login`.
