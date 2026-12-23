# rserver Wiki — Deployment Guide & Phased Implementation Roadmap

This document covers the **Google Cloud Run** container build, GCP service setup, **`rserver.cloud.run`** custom URL mapping, personal Google Drive OAuth configuration, and the **PR-by-PR implementation roadmap**.

---

## 1. Container Build (`Dockerfile`)

Multi-stage `.NET 10 LTS` build targeting Linux containers for Cloud Run (non-root user, respects `$PORT`):

```dockerfile
# Stage 1: Build & Publish
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY RServer.sln ./
COPY src/RServer.Wiki/RServer.Wiki.csproj src/RServer.Wiki/
COPY src/RServer.Web/RServer.Web.csproj src/RServer.Web/
RUN dotnet restore src/RServer.Web/RServer.Web.csproj

COPY src/ src/
RUN dotnet publish src/RServer.Web/RServer.Web.csproj \
    -c Release \
    -o /app/publish \
    --no-restore

# Stage 2: Runtime
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

# Cloud Run injects PORT (default 8080)
ENV ASPNETCORE_HTTP_PORTS=8080
ENV ASPNETCORE_ENVIRONMENT=Production

COPY --from=build /app/publish ./
USER app
EXPOSE 8080

ENTRYPOINT ["dotnet", "RServer.Web.dll"]
```

---

## 2. Google Cloud Setup & Deployment Steps

> **Prerequisite:** Because `rserver.cloud.run` custom URL mapping (and optional GCS bucket) require a user-managed GCP project with billing linked, we will deploy to your billing-linked GCP project while configuring every service to stay within **$0/month Always Free** quotas.

### 2.1 Enable Required GCP APIs

```bash
gcloud services enable \
  run.googleapis.com \
  cloudbuild.googleapis.com \
  artifactregistry.googleapis.com \
  firestore.googleapis.com \
  drive.googleapis.com \
  secretmanager.googleapis.com \
  firebase.googleapis.com
# Optional (only if enabling GCS fallback bucket):
# gcloud services enable storage.googleapis.com
```

### 2.2 Provision Cloud Firestore (Free Tier)

```bash
gcloud firestore databases create \
  --database="(default)" \
  --location=us-central1 \
  --type=firestore-native
```

Deploy `firestore.rules` (server-side only) and `firestore.indexes.json` via Firebase CLI or `gcloud firestore indexes composite create`.

### 2.3 Configure Firebase Authentication (Username/Password + Google Sign-In)

1. Enable **Firebase Authentication** in the GCP/Firebase project (`arctic-depth-13zd3`).
2. Enable **Google** sign-in (configured automatically via `gcloud alpha firebase auth providers enable`) and authorize `rserver.cloud.run`, the Cloud Run `.run.app` URLs, and `localhost`.
3. Enable **Email/Password** sign-in once in **Firebase Console → Authentication → Sign-in method → Email/Password → Enable**.
4. Create the default admin user (`radu`, mapped to `radu@rserver.wiki`, role `admin`) and any additional users (`editor` / `viewer`) via **`https://rserver.cloud.run/wiki/admin/users`** (after signing in with Google) or directly in **Firebase Console → Authentication → Users**. Never commit passwords to git or documentation.

### 2.4 Configure Personal Google Drive OAuth (`My Drive/bin`)

1. In Google Cloud Console → **Google Auth Platform (OAuth Consent Screen)**:
   - User Type: **External**
   - Scopes: `https://www.googleapis.com/auth/drive.file` (non-sensitive scope)
   - Publish the app to **Production** (prevents Google's 7-day Testing-mode refresh token expiration).
2. Create an **OAuth 2.0 Client ID** (Web application):
   - Authorized redirect URI: `https://rserver.cloud.run/wiki/admin/storage/drive/callback` (plus `https://localhost:5001/wiki/admin/storage/drive/callback` for local dev).
3. Store `GoogleDrive:ClientId` and `GoogleDrive:ClientSecret` in **Google Secret Manager** and mount them into Cloud Run.
4. After first deployment, sign into `https://rserver.cloud.run/wiki/admin/storage`, click **Connect Personal Google Drive**, authorize access, and select/create **`My Drive/bin`**.

### 2.5 Deploy to Cloud Run & Map `rserver.cloud.run`

```bash
# 1. Build and deploy from source (scales to zero, us-central1 Always Free Tier 1 region)
gcloud run deploy rserver \
  --source . \
  --region us-central1 \
  --allow-unauthenticated \
  --min-instances 0 \
  --max-instances 2 \
  --memory 512Mi \
  --cpu 1 \
  --timeout 300 \
  --use-http2 \
  --set-env-vars "Storage__Provider=GoogleDrive,Storage__DriveDefaultFolder=bin,WikiAuth__AllowedEditorEmails=<owner-email>" \
  --set-secrets "GoogleDrive__ClientId=drive-oauth-client-id:latest,GoogleDrive__ClientSecret=drive-oauth-client-secret:latest"

# 2. Map the custom Cloud Run URL (Preview feature; globally unique subdomain)
gcloud beta run domain-mappings create \
  --service rserver \
  --region us-central1 \
  --domain rserver.cloud.run
```

> **Note on `--use-http2` and `--timeout 300`:** Enabling HTTP/2 on Cloud Run lifts the HTTP/1.1 32 MiB request body cap for larger binary uploads, and a 300-second timeout ensures streaming a full offline website ZIP with many images completes reliably.

### 2.6 Optional GCS Bucket Setup (If Enabled Later)

```bash
# Must be Standard class in us-central1 / us-east1 / us-west1 for Always Free 5 GB quota
gcloud storage buckets create gs://rserver-wiki-bin-<project-id> \
  --location=us-central1 \
  --default-storage-class=STANDARD \
  --uniform-bucket-level-access \
  --public-access-prevention
```

### 2.7 Billing Guardrails

- Configure a GCP **Billing Budget Alert** at **USD 1.00** (50% / 100%) and **USD 5.00** per month.
- Monitor Cloud Run request count, Firestore daily read/write/delete metrics, and Drive API daily calls in Cloud Monitoring.

---

## 3. Phased Implementation Roadmap (PR-by-PR)

Every implementation milestone will be opened as a focused **Pull Request on a feature branch** against `main` for review before merging:

| Phase | Branch / PR | Scope | Verification Criteria |
| :--- | :--- | :--- | :--- |
| **Phase 0 (Current)** | `docs/wiki-planning-and-implementation` (**PR #1**) | Planning, data model, implementation spec, and deployment docs | Radu reviews & approves docs |
| **Phase 1** | `feat/wiki-scaffold-and-markdown` (PR #2) | `.NET 10` solution (`RServer.Web`, `RServer.Wiki`, `RServer.Wiki.Tests`), `/wiki` PathBase routing, Razor layout, `Markdig` + `HtmlSanitizer`, `[[wikilinks]]`, `InMemoryWikiRepository` | `dotnet build` & `dotnet test` pass; XSS sanitization & Markdown tests green |
| **Phase 2** | `feat/firestore-crud-and-auth` (PR #3) | `FirestoreWikiRepository`, page CRUD, **`Public` checkbox (checked by default)**, Firebase Auth login + owner email allowlist, private-page `404` enforcement | Unit & HTTP integration tests prove private pages return `404` anonymously and `200` for owner |
| **Phase 3** | `feat/version-history-diff-restore` (PR #4) | Append-only revision subcollection, `/history` UI, `DiffPlex` split & unified `/diff` UI, atomic `/restore/{version}`, private-era revision redaction | Tests verify optimistic concurrency, diff accuracy, append-only restore, and private-revision protection |
| **Phase 4** | `feat/wiki-search-box` (PR #5) | `InMemorySearchIndexService`, top-bar search box (`/` & `Ctrl+K`), instant `/wiki/api/search` dropdown, `/wiki/search` results page with snippets | Tests prove private pages never appear in anonymous search results or snippets |
| **Phase 5** | `feat/drive-file-uploads` (PR #6) | `IFileStorageService`, `GoogleDriveFileStorageService` (`My Drive/bin`), OAuth connect UI (`/wiki/admin/storage`), drag/drop/paste image embedding, binary attachments, `/wiki/files/{id}` auth proxy, optional `GcsFileStorageService` | Upload/download/delete integration tests; `nosniff` + `Content-Disposition` security header tests; private attachment `404` tests |
| **Phase 6** | `feat/offline-static-zip-export` (PR #7) | `IStaticSiteExporter` (`StaticSiteZipExporter` + `OfflineHtmlRewriter`), owner-only **"Download Website as ZIP"** button on `/wiki`, `POST /wiki/admin/export-zip`, relative-path rewriting, embedded images & attachments, `file://` offline search, Markdown backup | Integration tests extract the generated ZIP, verify every `href`/`src` resolves to a bundled file, confirm zero `/wiki/` absolute paths remain, and confirm anonymous callers receive `401`/`302` |
| **Phase 7** | `chore/cloud-run-deployment` (PR #2 & #3 — Merged) | Cloud Run Starter Tier deployment (`rserver`, `us-west2`), `rserver.cloud.run` mapping, audited `firestore.rules`, username/password + Google Auth, `/wiki/admin/users` | Live on `https://rserver.cloud.run/wiki`; 6/6 tests pass; Firestore rules 5/5 |
| **Phase 8 (Next)** | `docs/offline-sqlite-and-sync` (**PR #4**) | Planning & implementation specs for Windows `.NET 10` + SQLite offline copy, ZIP restoration, and bidirectional Web Sync | Radu reviews & confirms docs before code |
| **Phase 9** | `feat/offline-sqlite-and-zip-import` (PR #5) | `Microsoft.Data.Sqlite` `SqliteWikiRepository`, `--offline` & `--import-zip` CLI flags, `scripts/run-offline.ps1`, `OfflineLocalAuthenticationHandler`, `manifest.json` v2 + `revisions/*.json` export, offline ZIP restore & changes export UI | xUnit SQLite CRUD, ZIP export→import round-trip, dirty tracking, and Windows local launch verified |
| **Phase 10** | `feat/web-offline-sync` (PR #6) | Web `/wiki/admin/sync` upload, 3-way dry-run preview with `DiffPlex` conflict diffs, atomic apply to Firestore + Drive/chunk attachment upload, Cloud Run redeploy | Integration tests verify New/Fast-Forward/Unchanged/Conflict/Delete handling, append-only revision safety, zip-slip defense, and admin-only auth |

---

## 4. Automated & Manual Verification Plan

### Automated Tests (`tests/RServer.Wiki.Tests`)
- **Markdown & Security:** Verify GFM tables, fenced code, `[[wikilinks]]`, and that `<script>`, `<img onerror=...>`, and `javascript:` links are stripped by `HtmlSanitizer`.
- **Visibility & Auth (`WebApplicationFactory`):**
  - New page defaults to `isPublic = true`.
  - Unchecking `Public` hides the page from anonymous `GET /wiki/p/{slug}` (`404`), sidebar, `/wiki/search`, `/wiki/api/search`, `/history`, `/diff`, and `/wiki/files/{id}`.
  - Role enforcement: `viewer` reads private pages but receives `403` on `/wiki/new` and `/wiki/admin/users`; `editor` edits pages but receives `403` on `/wiki/admin/users` and `/wiki/admin/sync`; `admin` accesses all routes.
- **Version History, Diff & Restore:**
  - Saving creates sequential revisions (`v1`, `v2`, `v3`) and rejects stale `expectedVersion` (`409`).
  - Restoring `v1` from `v3` creates `v4` with `restoredFromVersion = 1` without mutating `v1`–`v3`.
  - Anonymous user cannot diff or view a private-era revision after a page becomes public.
- **Storage Headers:** Verify raster images serve `inline`, while `.svg`, `.html`, `.zip`, `.bin` serve `attachment` with `X-Content-Type-Options: nosniff`.
- **Offline Static ZIP Export:**
  - Anonymous request to `POST /wiki/admin/export-zip` is rejected (`401`/`302`); homepage `/wiki` does not render the export button when logged out.
  - Owner export produces a valid ZIP archive containing `index.html`, `pages/*.html`, `files/*`, `assets/wiki.css`, `assets/search-index.js`, `markdown/*.md`, `revisions/*.json`, and `manifest.json` (v2).
  - Every rewritten `<img src="...">` and internal `<a href="...">` inside `index.html` and `pages/*.html` resolves to an existing entry in the ZIP (works cleanly over `file://`).
  - `includePrivate=false` excludes private pages and private-only attachments from the exported ZIP and offline search index.
- **Windows SQLite Offline & Bidirectional Web Sync:**
  - `SqliteWikiRepository` passes full CRUD, optimistic concurrency, revision/restore, attachment BLOB, and dirty-tracking tests against a real SQLite database file.
  - Export cloud ZIP → import into SQLite → edit page + create new page + add image offline → export changes ZIP → upload to web `/wiki/admin/sync/preview` → verify New / Clean Update / Unchanged / Conflict classification.
  - Applying a conflicted page creates `vN+1` without overwriting cloud `vN` in history; zip-slip entries (`../evil.txt`) are rejected with `400 Bad Request`; non-admin callers to `/wiki/admin/sync/*` receive `401`/`403`.

### Running Locally on Windows (`.NET 10 SDK` + SQLite Offline Mode)
- Prerequisites: **Windows 10/11** with **.NET 10 SDK** (`dotnet --version` → `10.0.x`).
- Launch offline wiki with SQLite:
  ```powershell
  .\scripts\run-offline.ps1
  # Or import a downloaded cloud ZIP immediately on launch:
  .\scripts\run-offline.ps1 -ImportZip "C:\Users\<you>\Downloads\rserver-wiki-export.zip"
  ```
- Opens at `http://localhost:5080/wiki` with all edits persisted to `.\data\rserver-wiki.db`. See **[05-offline-windows-sqlite-and-sync.md](./05-offline-windows-sqlite-and-sync.md)** for full details.
