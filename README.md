# rserver

Personal server and web apps hosted on Google Cloud Run (`https://rserver.cloud.run`).

## Modules

### `/wiki` — Personal ASP.NET Core Wiki
- **Target URL:** `https://rserver.cloud.run/wiki`
- **Stack:** ASP.NET Core (.NET 10 LTS), Cloud Firestore (Free Tier), Personal Google Drive (`My Drive/bin`) for file/image uploads (with optional GCS Bucket provider), Firebase Auth
- **Key Features:** Public-read by default with per-page `Public` checkbox (checked by default), full-text search box, append-only version history with side-by-side/unified diffs and restore, embedded images & binary file attachments, and owner-only **Download Website as ZIP** offline static export

## Planning & Implementation Docs

1. [Product & Architecture Plan](docs/wiki/01-product-and-architecture-plan.md)
2. [Data Model & Storage Design](docs/wiki/02-data-model-and-storage.md)
3. [ASP.NET Core Implementation Spec](docs/wiki/03-implementation-spec.md)
4. [Deployment Guide & Phased Roadmap](docs/wiki/04-deployment-and-roadmap.md)
