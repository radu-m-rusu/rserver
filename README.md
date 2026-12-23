# rserver

Personal server and web apps hosted on Google Cloud Run (`https://rserver.cloud.run`).

## Modules

### `/wiki` — Personal ASP.NET Core Wiki
- **Target URL:** `https://rserver.cloud.run/wiki` (and local Windows offline mode at `http://localhost:5080/wiki`)
- **Stack:** ASP.NET Core (.NET 10 LTS), Cloud Firestore (`rserver-wiki-db`) in cloud / **SQLite (`Microsoft.Data.Sqlite`)** for Windows offline mode, Personal Google Drive (`My Drive/bin`) for file/image uploads, Firebase Auth (Username/Password + Google Sign-In)
- **Key Features:** Public-read by default with per-page `Public` checkbox (checked by default), simple username/password & Google sign-in with auto-renewing persistent login cookies, admin user management (`/wiki/admin/users`, roles: `admin`/`editor`/`viewer`), full-text search box, append-only version history with side-by-side/unified diffs and restore, embedded images & binary file attachments, owner-only **Download Website as ZIP** offline export, **Windows `.NET 10` + SQLite offline copy** (import & edit restored ZIP contents locally), and **Web Sync (`/wiki/admin/sync`)** to upload and apply offline changes back to the live site with conflict diffing

## Planning & Implementation Docs

1. [Product & Architecture Plan](docs/wiki/01-product-and-architecture-plan.md)
2. [Data Model & Storage Design](docs/wiki/02-data-model-and-storage.md)
3. [ASP.NET Core Implementation Spec](docs/wiki/03-implementation-spec.md)
4. [Deployment Guide & Phased Roadmap](docs/wiki/04-deployment-and-roadmap.md)
5. [Windows Offline SQLite Edition & Bidirectional ZIP Sync](docs/wiki/05-offline-windows-sqlite-and-sync.md)
