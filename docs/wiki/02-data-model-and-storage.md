# rserver Wiki — Data Model & File Storage Design

This document specifies the **Cloud Firestore** schema, revision transaction semantics, and the **file/image storage architecture** (defaulting to personal **Google Drive `My Drive/bin`**, with an optional **Google Cloud Storage** provider).

---

## 1. Cloud Firestore Data Model (Native Mode, Free Tier)

Firestore's free tier provides **1 GiB stored data**, **50K reads/day**, **20K writes/day**, **20K deletes/day**, and **10 GiB/mo egress** on the `(default)` database. Each document has a hard **1 MiB** limit.

### 1.1 Collections Overview

```text
(rserver-wiki-db Firestore database)
├── wiki_pages/{slug}                         # Current live state of each wiki page
│   └── revisions/{versionPadded}             # Immutable revision snapshots ("000001", "000002", ...)
├── wiki_attachments/{attachmentId}           # Metadata for uploaded images & binary files
│   └── chunks/{chunkIndex}                   # Optional cached binary chunks (<= 650 KiB each)
└── wiki_users/{uid}                          # Non-secret user profiles & roles (admin | editor | viewer; passwords live only in Firebase Auth)
```

### 1.2 Collection: `wiki_pages/{slug}`

Document ID is the normalized URL slug (lowercase alphanumeric + hyphens, e.g., `home`, `linux-networking`, `docker-cheatsheet`; regex `^[a-z0-9]+(?:-[a-z0-9]+)*$`, max 120 chars).

| Field | Firestore Type | Description |
| :--- | :--- | :--- |
| `slug` | `string` | Normalized slug (matches document ID) |
| `title` | `string` | Display title (1–200 chars) |
| `content` | `string` | Raw Markdown body (validated ≤ 512 KiB so doc stays safely under 1 MiB) |
| `excerpt` | `string` | Plain-text snippet (first ~240 chars) for search & page list previews |
| `isPublic` | `boolean` | **Default `true`**. When `false`, page is owner-only |
| `tags` | `array<string>` | Normalized lowercase tags (e.g., `["dotnet", "cloud-run"]`, max 20) |
| `currentVersion` | `integer` | Monotonically increasing revision counter starting at `1` |
| `contentHash` | `string` | SHA-256 hex digest of `title + "\n" + content + "\n" + isPublic` |
| `createdAt` | `timestamp` | UTC creation timestamp |
| `createdBy` | `string` | Owner email / display identifier |
| `updatedAt` | `timestamp` | UTC timestamp of latest revision |
| `updatedBy` | `string` | Editor email / display identifier |
| `isDeleted` | `boolean` | Soft-delete flag (default `false`; allows recovery or explicit purge) |

### 1.3 Subcollection: `wiki_pages/{slug}/revisions/{versionPadded}`

Document ID is zero-padded 6-digit integer (`000001`, `000002`, ...) so Firestore's default document-ID ordering matches chronological version order without requiring extra composite indexes.

| Field | Firestore Type | Description |
| :--- | :--- | :--- |
| `version` | `integer` | Revision number (`1`, `2`, `3`, ...) |
| `title` | `string` | Page title at this revision |
| `content` | `string` | Full immutable Markdown snapshot at this revision |
| `isPublic` | `boolean` | Visibility state of the page at this revision |
| `tags` | `array<string>` | Tags snapshot at this revision |
| `changeSummary` | `string` | Optional editor note (e.g., `"Added GCS notes"`, `"Restored from v2"`) |
| `restoredFromVersion` | `integer \| null` | Non-null when created via Restore action |
| `contentHash` | `string` | SHA-256 digest for no-op edit detection |
| `sizeBytes` | `integer` | UTF-8 byte length of `content` |
| `createdAt` | `timestamp` | UTC timestamp when this revision was saved |
| `createdBy` | `string` | Editor email |

> **Why Full Snapshots Instead of Stored Deltas?**  
> Markdown pages average 5–30 KB. Storing full immutable snapshots makes loading any version or diffing `v2` vs `v19` an **O(2) Firestore read** (just 2 document fetches) instead of replaying 19 delta documents, saving both latency and Firestore read quota. At 15 KB/revision, 1 GiB of free Firestore storage holds **~65,000 revisions**.

### 1.4 Collection: `wiki_attachments/{attachmentId}`

Document ID is a URL-safe ULID or short UUID (e.g., `01JGX9K2P4M7V8N1Q2R3S4T5U6`).

| Field | Firestore Type | Description |
| :--- | :--- | :--- |
| `id` | `string` | Attachment ID (matches document ID) |
| `pageSlug` | `string` | Owning wiki page slug (determines visibility inheritance) |
| `fileName` | `string` | Original sanitized filename (e.g., `architecture.png`, `firmware.bin`) |
| `storedName` | `string` | Collision-safe name in Drive/GCS (e.g., `20261223-home-01JGX9-architecture.png`) |
| `contentType` | `string` | Validated MIME type (e.g., `image/png`, `application/pdf`, `application/octet-stream`) |
| `sizeBytes` | `integer` | Exact file size in bytes |
| `isImage` | `boolean` | `true` for safe web images (`png`, `jpg`, `jpeg`, `webp`, `gif`) |
| `storageProvider` | `string` | `"GoogleDrive"` (default) or `"Gcs"` |
| `externalId` | `string` | Google Drive `fileId` (when `GoogleDrive`) or GCS `objectName` (when `Gcs`) |
| `storageFolder` | `string` | Logical folder path, e.g., `"My Drive/bin"` (or GCS prefix `"bin/"`) |
| `sha256` | `string` | Content checksum (used for HTTP `ETag` and integrity) |
| `uploadedAt` | `timestamp` | UTC upload timestamp |
| `uploadedBy` | `string` | Owner email |

### 1.5 Composite Indexes & Security Rules

Required Firestore composite indexes (`firestore.indexes.json`):
1. `wiki_pages`: `(isDeleted ASC, isPublic ASC, updatedAt DESC)` — fast listing of public pages.
2. `wiki_pages`: `(isDeleted ASC, updatedAt DESC)` — fast listing of all pages for owner.
3. `wiki_attachments`: `(pageSlug ASC, uploadedAt DESC)` — list attachments on a wiki page.

**Firestore Security Rules (`firestore.rules`):**
Because all Firestore reads/writes happen server-side via the ASP.NET Core backend (using Application Default Credentials on Cloud Run), client-side SDK access to Firestore is **locked down completely**:

```javascript
rules_version = '2';
service cloud.firestore {
  match /databases/{database}/documents {
    match /{document=**} {
      allow read, write: if false; // Server-side ASP.NET Core backend only
    }
  }
}
```

---

## 2. Transactions, Concurrency & Privacy Guarantees

### 2.1 Optimistic Concurrency on Save

When the editor opens `/wiki/p/{slug}/edit`, the form includes a hidden `ExpectedVersion` field matching `page.currentVersion` (`0` for new pages).

`SavePageAsync` executes inside a single **Firestore Transaction**:
1. Read `wiki_pages/{slug}`.
2. Verify `currentVersion == expectedVersion` (if mismatched, abort with a friendly `409 Conflict` banner showing the latest version so two open browser tabs never silently clobber each other).
3. Compute `newVersion = currentVersion + 1` and `contentHash`. If nothing changed (`contentHash` matches and `tags` match), skip creating a redundant revision.
4. Write updated `wiki_pages/{slug}` **and** create `wiki_pages/{slug}/revisions/{newVersion:D6}` atomically.
5. After transaction commit, synchronously update the in-memory `ISearchIndexService` and sidebar cache.

### 2.2 Atomic Restore Semantics

`RestoreRevisionAsync(slug, targetVersion, actorEmail)` runs in a **Firestore Transaction**:
1. Read `wiki_pages/{slug}` and `wiki_pages/{slug}/revisions/{targetVersion:D6}`.
2. Increment `newVersion = currentVersion + 1`.
3. Update `wiki_pages/{slug}` with the target revision's `title`, `content`, `tags`, and `isPublic`.
4. Create `wiki_pages/{slug}/revisions/{newVersion:D6}` with `restoredFromVersion = targetVersion` and `changeSummary = $"Restored from v{targetVersion}"`.
5. Update the in-memory search & sidebar caches.

### 2.3 Private-Era Revision Leak Prevention

Consider this edge case:
- `v1`–`v3` of page `server-notes` had `isPublic = false` (contained private notes).
- On `v4`, you remove the private notes and check **`Public`** (`isPublic = true`).

**Rule:** When an unauthenticated visitor opens `/wiki/p/server-notes/history` or `/wiki/p/server-notes/diff?from=2&to=4`, the backend filters revisions to `rev.isPublic == true`. Any attempt by an unauthenticated visitor to view or diff a revision where `rev.isPublic == false` returns **`404 Not Found`**. The signed-in owner can always view and diff every revision.

---

## 3. File & Image Storage Design (`IFileStorageService`)

All file uploads and downloads are abstracted behind:

```csharp
public interface IFileStorageService
{
    string ProviderName { get; }
    Task<StoredFileResult> UploadAsync(
        Stream content,
        string storedFileName,
        string contentType,
        string? subFolder,
        CancellationToken ct = default);

    Task<Stream> OpenReadAsync(string externalId, CancellationToken ct = default);
    Task DeleteAsync(string externalId, CancellationToken ct = default);
    Task<StorageHealthStatus> CheckHealthAsync(CancellationToken ct = default);
}
```

### 3.1 Default Provider: Personal Google Drive (`My Drive/bin`)

Files default to the **`bin`** subfolder directly under the owner's personal Google Drive (`https://drive.google.com/drive/my-drive` → `My Drive/bin`).

#### Critical Constraint: Why OAuth 2.0 User Credentials Are Required
Standalone GCP Service Accounts have **0 GB Drive storage quota** on personal `@gmail.com` Google Drive accounts and fail uploads with `HTTP 403: Service Accounts do not have storage quota`. Therefore, `GoogleDriveFileStorageService` authenticates using the owner's **OAuth 2.0 User Refresh Token** via `Google.Apis.Auth.OAuth2.UserCredential` and `Google.Apis.Drive.v3`.

#### OAuth Scope & Refresh Token Longevity
- **Scope Choice:**
  - **Recommended (`https://www.googleapis.com/auth/drive.file`):** Non-sensitive OAuth scope. Allows publishing the GCP OAuth Consent Screen to **Production** without a restricted-scope security audit, so the refresh token **does not expire after 7 days** (unlike apps left in "Testing" mode).
  - **Pre-existing `My Drive/bin` folder nuance:** With `drive.file`, the app can create `My Drive/bin` itself if it doesn't exist, OR the owner selects their existing `My Drive/bin` folder once via the built-in Google Picker button on `/wiki/admin/storage` so the app gains scoped access to that exact folder ID (and nothing else in personal Drive!).
  - **Alternative (`https://www.googleapis.com/auth/drive`):** If you want automatic discovery of a pre-existing `My Drive/bin` without clicking Picker, `drive` scope works in "Testing" mode (with your email as a Test User), **but Google expires Testing-mode refresh tokens every 7 days**, requiring weekly re-consent. Therefore, **`drive.file` + one-time folder selection/auto-creation of `My Drive/bin` in Production OAuth mode** is strongly recommended and is our default design.

#### One-Time Owner Setup Flow (`/wiki/admin/storage`)
1. Owner signs into `/wiki` with Firebase Auth (verified against `AllowedEditorEmails`).
2. Visits `/wiki/admin/storage` and clicks **"Connect Personal Google Drive"**.
3. Completes Google OAuth 2.0 consent (`access_type=offline&prompt=consent`, scope `drive.file`).
4. Callback (`/wiki/admin/storage/drive/callback`) receives the refresh token and encrypts it using ASP.NET Core Data Protection (or stores it in Google Secret Manager) + resolves or creates the `My Drive/bin` folder ID (`DriveOptions:DefaultFolderName = "bin"`).
5. Saves `{ provider: "GoogleDrive", driveBinFolderId: "<folderId>", driveFolderPath: "My Drive/bin" }` in `wiki_system/storage_config`.

#### Upload Flow (Images & Binary Files)
1. Editor drags/drops or pastes an image, or chooses any binary file in the Attachments panel.
2. Browser sends `POST /wiki/api/files/upload` (`multipart/form-data`, `pageSlug`, `file`, CSRF header).
3. ASP.NET Core validates:
   - Authenticated owner session
   - File size ≤ configured limit (default **30 MiB** over HTTP/1.1; configurable higher with HTTP/2 enabled on Cloud Run)
   - Sanitized filename + detected content type + SHA-256 hash
4. `GoogleDriveFileStorageService.UploadAsync(...)` uploads to `Parents = [driveBinFolderId]` using **`ResumableUpload`** (`FilesResource.CreateMediaUpload`) so both small images and larger binaries upload reliably without loading entire files into RAM.
5. Metadata is saved to `wiki_attachments/{attachmentId}` in Firestore.
6. Endpoint returns JSON:
   ```json
   {
     "id": "01JGX9K2P4M7V8N1Q2R3S4T5U6",
     "url": "/wiki/files/01JGX9K2P4M7V8N1Q2R3S4T5U6",
     "markdown": "![diagram.png](/wiki/files/01JGX9K2P4M7V8N1Q2R3S4T5U6)",
     "fileName": "diagram.png",
     "sizeBytes": 184320,
     "isImage": true,
     "storageLocation": "My Drive/bin"
   }
   ```

#### Download & Inline Image Serving Flow (`GET /wiki/files/{attachmentId}`)
1. Look up `wiki_attachments/{attachmentId}` (cached in memory for 5 minutes).
2. Look up owning `wiki_pages/{attachment.pageSlug}` (from in-memory page metadata cache).
3. **Authorization Check:** If `!page.isPublic` and request is not authenticated as owner → return **`404 Not Found`**.
4. Check `If-None-Match` header against `attachment.sha256`: if matched, return **`304 Not Modified`** (zero Drive API calls!).
5. Stream file bytes directly from Google Drive (`files.get?alt=media`) to the HTTP response:
   - Always send `X-Content-Type-Options: nosniff` and `Content-Security-Policy: default-src 'none'; sandbox`.
   - For safe raster images (`png`, `jpeg`, `webp`, `gif`): `Content-Disposition: inline; filename="..."`.
   - For **SVG** and all other binaries (`.pdf`, `.zip`, `.bin`, `.exe`, `.html`, etc.): `Content-Disposition: attachment; filename="..."` (prevents script execution under `rserver.cloud.run`).
   - Caching headers:
     - Public page attachment: `Cache-Control: public, max-age=3600` + `ETag: "<sha256>"`
     - Private page attachment: `Cache-Control: private, no-store`

### 3.2 Optional Secondary Provider: Google Cloud Storage (`GcsFileStorageService`)

If you ever want to switch from personal Google Drive to a **Google Cloud Storage** bucket (or route specific uploads to GCS):

- **Configuration switch:** Set `Storage:Provider = "Gcs"` and `Storage:GcsBucketName = "<bucket>"`.
- **Free-Tier Region Requirement:** Bucket must be created as **Standard class** in **`us-central1`, `us-east1`, or `us-west1`** (5 GB-months, 5K Class A / 50K Class B ops, 100 GB North America egress free/month). Multi-region buckets are billed.
- **No OAuth Needed:** Uses Cloud Run's default service account (Application Default Credentials) with `roles/storage.objectAdmin` scoped strictly to that single bucket.
- **Large Files (> 32 MiB):** `GcsFileStorageService` can additionally issue short-lived V4 Signed Upload URLs so browsers upload large binaries straight to GCS, bypassing Cloud Run's 32 MiB HTTP/1.1 request limit.
- **Mixed-Provider Compatibility:** Because every `wiki_attachments` document stores its own `storageProvider` field (`"GoogleDrive"` or `"Gcs"`), switching the default provider in the future will **never break existing links** — old files continue serving from their original provider while new uploads use the newly selected provider.

---

## 4. Local SQLite Backend (Windows Offline Mode)

When running locally on Windows with `.NET 10 SDK` (`Wiki:StorageMode = "Sqlite"`), `SqliteWikiRepository` implements the exact same `IWikiRepository` contract against a single-file SQLite database (`./data/rserver-wiki.db`, WAL mode):

- **`wiki_pages`:** Mirrors Firestore `wiki_pages` plus three sync-tracking columns (`base_cloud_version`, `base_content_hash`, `is_dirty`) populated when importing a cloud ZIP snapshot so 3-way conflict detection works accurately when uploading offline edits back to the live web version.
- **`wiki_revisions`:** Stores imported cloud revisions (`revisions/{slug}.json`) and all new local offline revisions (`(slug, version)` composite PK).
- **`wiki_attachments`:** Stores attachment metadata plus `content_blob` (`BLOB`) and `is_dirty` / `is_deleted` flags so embedded images and binary attachments work 100% offline inside a single portable `.db` file.
- **`sync_metadata`:** Stores last imported snapshot ID, source URL, and UTC timestamp.

See **[05-offline-windows-sqlite-and-sync.md](./05-offline-windows-sqlite-and-sync.md)** for the full SQLite DDL, ZIP v2 `manifest.json` / `sync-bundle.json` schemas, and 3-way merge semantics.
