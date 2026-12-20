<div align="center">

<img src="src/S3Pane.App/Assets/S3Pane.png" alt="S3Pane Logo" width="112" height="112" />

# S3Pane

**Cross-Platform, GPU-Native Simultaneous Multi-Account Object Storage Manager**

Built on **.NET 10 LTS** + **Avalonia 12** (Skia GPU rendering — **zero WebView / zero Electron**) + **AWS SDK for .NET v4**

[![License: GPL v3](https://img.shields.io/badge/License-GPLv3-blue.svg)](LICENSE)
[![.NET 10](https://img.shields.io/badge/.NET-10.0%20LTS-512BD4)](https://dotnet.microsoft.com/)
[![Avalonia 12](https://img.shields.io/badge/Avalonia-12.2-8B44AC)](https://avaloniaui.net/)
[![OS](https://img.shields.io/badge/Platform-Windows%20%7C%20Linux%20%7C%20macOS-lightgrey)](#building--packaging)

</div>

---

**S3Pane** delivers enterprise-grade S3 and object storage management without artificial account limits, thread caps, or paid add-ons — combining **unlimited simultaneous multi-account connections** (including built-in **This PC** local filesystem), a **Dual-Pane Split Workspace**, **Zero-Disk Cross-Account RAM Streaming**, and a **Zero-Trust 6-Gate Security Model** for thumbnails and file viewing.

Free and open-source under **GNU GPL v3.0 or later** (`GPL-3.0-or-later`), built exclusively with open-source third-party libraries (no proprietary SDKs).

---

## Key Highlights

### 1. Unlimited Simultaneous Multi-Account Pool
- Connect and browse **unlimited accounts side-by-side** across **This PC (built-in local filesystem)**, **AWS S3**, **Cloudflare R2**, **MinIO**, **Wasabi**, **Backblaze B2**, **DigitalOcean Spaces**, **Google Cloud Storage (S3 Interop)**, **Ceph RGW**, and any **Custom S3-compatible** endpoint.
- **6 Authentication Modes:** Access Key (+ optional Session Token), AWS CLI Profile (`~/.aws/credentials` & `~/.aws/config`), STS AssumeRole (with interactive **MFA OTP prompt**, External ID & Proxy support), AWS SSO guidance, EC2 IMDSv2, and Anonymous public access.
- **External Buckets & Access Points (`Ctrl+E`):** Mount shared buckets, subfolder prefixes, and full AWS S3 Access Point ARNs (`arn:aws:s3:...:accesspoint/...`) with **Requester Pays** support.
- **Hidden Buckets & Auto-Hide 403:** Hide inaccessible or noisy buckets into a collapsible section per account, or probe & auto-hide `403 AccessDenied` buckets in one click.

### 2. High-Performance Dock Workspace, Dual-Pane & 4 Virtualized View Modes
- **Dual-Pane Split View (`Left | Right`):** Open **This PC** and/or any two cloud accounts/buckets side-by-side for direct drag-and-drop or `F5` Copy / `F6` Move (with `Shift+Drag` to move) and live active-focus indicators (`L` / `R` / `L•R` badges) in the left Explorer tree.
- **4 Fully Virtualized View Modes (`Ctrl+1..4`):**
  - **Details (`TreeDataGrid`)** — handles 100,000–1,000,000+ objects smoothly with `BulkObservableCollection`, debounced filtering, `Back`/`Forward`/`Up` history cache, batch `Load All Pages` + `⏹ Stop`, and server-side S3 Prefix Search (`🔎 S3`).
  - **Medium Thumbnails Grid (`Ctrl+2`)** & **Large Thumbnails Grid (`Ctrl+3`)** — virtualized row-grouped layout (`O(visible)` containers & bitmaps) with pause toggle (`⏸ Thumbs`).
  - **Gallery / Quick-Look Split View (`Ctrl+4`)** — large RAM preview stage with virtualized bottom filmstrip.
- **6 Lazy Bottom Inspector Panels:** `Tasks (Transfer Queue)`, `Preview` (single `GET Range` slice + Hex toggle), `Headers & Properties` (inspect, copy, live edit + `Expires`/SSE preservation), `Versions` (restore historical versions & undelete active Delete Markers), `Permissions (ACL)` (live grants editor with public-exposure & owner-lockout guards), and `Event Log`.
- **Ergonomic Dual Themes (`Ctrl+Shift+T`):** Eye-friendly **Soft Slate Dark** and **Soft Paper Light** palettes.

### 3. Enterprise Resumable Transfer Engine (Up to 5 TB)
- **Resumable Multipart Upload & Range-Chunked Download:** Persists `UploadId`, completed `PartETag`s, and `SourceETag` (detects remote changes on resume) in SQLite; supports **Pause / Resume / Retry / Pause All / Resume All / Retry Failed**, live dynamic concurrency (`1–64`), and automatic exponential backoff retries (`1s → 2s → 4s` + jitter) on transient network/5xx/429 errors.
- **Zero-Disk Cross-Account RAM Streaming (`System.IO.Pipelines`):** Copy or move objects directly from Account A to Account B through a bounded in-memory ring buffer without touching local disk, with strict premature-EOF truncation guards and full HTTP header preservation (`Cache-Control`, `Content-Disposition`, `Content-Encoding`).
- **Integrity, Throttling, Proxy & Filters:** 5 checksum algorithms (`MD5`, `SHA-1`, `SHA-256`, `CRC32`, `CRC32C` + streaming 64 KB Multipart ETag verification), lock-free GCRA global & scheduled bandwidth throttling, HTTP/SOCKS5 proxy support, Glob/Regex transfer filters (fail-closed on invalid exclude rules), and an **Incomplete Multipart Uploads Manager**.
- **3-Way Folder & Cloud Sync (`Sync Tool`):** `Local ↔ S3`, `Bucket ↔ Bucket`, and `Account A ↔ Account B` cross-cloud sync (`OneWayCopy`, `OneWayMirror`, `TwoWayBidirectional`) with unified `s3://` URI inputs, built-in **S3 Folder Picker**, Dry-Run Diff preview, path-traversal protection, and case-sensitive S3-to-S3 comparison.

### 4. Zero-Trust Security, Encryption & Safe File Viewing
- **6-Gate Click-to-Open Defense:**
  - **Tier 0 (Images/Text/Code):** Opens **100% in RAM** via the built-in **In-App Quick Look Lightbox** (`Space` / Double-Click, Zoom, `←`/`→` navigation) — zero files written to disk.
  - **Tier 2 (Active Web/Macro — `.svg`, `.html`, `.docm`, `.xlsm`, `.iso`...):** Forced Read-Only Source/Hex view in RAM.
  - **Tier 3 (Executables & Scripts — `.exe`, `.ps1`, `.bat`, `.lnk`, `.msix`, `.sh`, `.js`...):** Permanently blocked from OS shell launch.
  - **Tier 1 (Allowlisted Documents/Media/Archives):** Staged in an isolated per-session directory with pre-disk 4 KB magic-byte anti-masquerading verification, **Windows NTFS Mark-of-the-Web (`:Zone.Identifier`, `ZoneId=3`)**, read-only/non-executable permissions, and multi-instance-safe automatic cleanup.
- **Zero-Trust Thumbnail Pipeline:** Pure C# header parser (`PNG`/`JPEG`/`GIF`/`WEBP`/`BMP`/`ICO`/`AVIF`) rejects decompression bombs (`> 80 MP` / extreme aspect-ratio upscale OOM) before Skia decoding; skips Glacier & optional Requester Pays; isolated multi-account L1 RAM + sanitized PNG L2 disk cache (with **RAM-only Zero-Disk** mode).
- **Encryption & Vault Hardening:**
  - Local credentials encrypted with **Windows DPAPI** (or atomic `0600` AES-256-GCM key vault on Linux/macOS) + optional **Master Password** (`PBKDF2-SHA256`, enforced in both Desktop GUI and `s3pane-cli`).
  - Encrypted account backup Export/Import (`.s3pane-accounts`, zeroized key buffers).
  - **SSE-S3**, **SSE-KMS** (+ Bucket Keys), **SSE-C** (HTTPS-enforced across single, multipart & downloads), transparent streaming **Client-Side Encryption (AES-256-GCM)** + **GZip / Brotli** compression, and **S3 Object Lock (WORM `GOVERNANCE` / `COMPLIANCE`, Legal Hold & Auto-Retention Rules)**.

### 5. Full S3 Administration, CloudFront, IAM & Automation CLI
- **8-Tab Bucket Properties & Cross-Account Config Clone:** Bucket Policy (`AvaloniaEdit` + templates), Block Public Access (with load-failure overwrite guards), CORS, Lifecycle Rules (preserving advanced Tag/And/Multi-Transition rules verbatim), Static Website Hosting, Server Access Logging (`Ctrl+G`), Transfer Acceleration, Versioning, Cost Tags, and streaming zero-RAM Storage Class Metrics.
- **Batch Web / Presigned URLs Generator:** `PresignedGet`, `PresignedPut`, and `PublicOrCustomDomain` (with `Inline` / `Default` / RFC 5987 `Attachment` disposition, 5 output formats — Plain, HTML, Markdown, BBCode, shell-safe `curl` — and per-bucket custom domains).
- **Default HTTP Headers & Custom MIME Mapper:** Automatically apply custom `Content-Type`, `Cache-Control`, `Content-Disposition`, and `Content-Encoding` rules during upload.
- **Amazon CloudFront Manager:** List, create (with OAC & ACM `us-east-1` CNAME certificates), enable/disable, delete distributions, and run unlimited auto-batched idempotent cache invalidations.
- **AWS IAM Manager & 2-Click Bucket Sharing Wizard:** Manage IAM Users, Access Keys, Groups, Inline Policies, and generate least-privilege multi-tenant scoped sub-users restricted to a single bucket or subfolder.

---

## Keyboard Shortcuts

| Shortcut | Action |
| :--- | :--- |
| `Ctrl+N` | Add Storage Account |
| `Ctrl+E` | Mount External Bucket / Access Point ARN |
| `Ctrl+G` | Open Bucket Logging, Acceleration & Versioning |
| `Ctrl+R` | Refresh Active Bucket Tab |
| `Ctrl+Shift+T` | Switch Theme (Soft Slate Dark / Soft Paper Light) |
| `Ctrl+Alt+T` | Open Ready-to-Use CLI Terminal (`s3pane-cli` on session PATH) |
| `Ctrl+1` / `2` / `3` / `4` | Switch View Mode (Details / Medium Grid / Large Grid / Gallery) |
| `Space` | Open Zero-Disk In-App Quick Look Lightbox |
| `Enter` | Open Folder or File (via 6-Gate Security Opener) |
| `Backspace` | Navigate Up to Parent Folder |
| `F2` | Rename Selected Object or Folder |
| `F5` / `F6` | Copy / Move Selected Objects & Folders to Opposite Split Pane |
| `F7` | Create New Folder |
| `Delete` | Delete Selected Objects or Folders (scoped to active object list) |

---

## Automation CLI (`s3pane-cli`)

`s3pane-cli` shares S3Pane's encrypted account vault, transfer settings, and concurrency limits. When Master Password vault lock is enabled, supply the password interactively on TTY or via `S3PANE_MASTER_PASSWORD`.

> **Portable Mode Tip:** Click **`>_ CLI Terminal`** in the top toolbar (or press **`Ctrl+Alt+T`**) to open a ready-to-use terminal window on Windows, macOS, or Linux with `s3pane-cli` automatically added to that session's `PATH` — no global PATH edit or `.\s3pane-cli.exe` prefix needed.

```powershell
s3pane-cli accounts list
s3pane-cli ls      s3://<alias>[/<bucket>[/<prefix>]]
s3pane-cli mb      s3://<alias>/<bucket> [--region <region>]
s3pane-cli rb      s3://<alias>/<bucket>
s3pane-cli cp      <source> <dest>                 # Local <-> S3 or S3(Acc A) -> S3(Acc B) via RAM
s3pane-cli mv      <source> <dest>                 # Verified move (deletes source only on verified success)
s3pane-cli rm      s3://<alias>/<bucket>/<key> [--recursive]
s3pane-cli presign s3://<alias>/<bucket>/<key> [--expires 60] [--put] [--domain https://cdn.example.com]
s3pane-cli sync    <source> <dest> [--mirror] [--two-way] [--checksum] [--dry-run]
s3pane-cli cf invalidate <alias> <distribution-id> /* /index.html
```

---

## Building & Packaging

### Prerequisites
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (`10.0.x`)

### Build, Test & Run
```bash
# Restore and build Release (zero warnings)
dotnet restore S3Pane.sln
dotnet build S3Pane.sln -c Release --no-restore

# Run the full automated xUnit suite (182 tests)
dotnet test S3Pane.sln -c Release --no-build

# Launch the S3Pane Desktop app
dotnet run --project src/S3Pane.App
```

### Publish Installers & Portable Builds (Standalone & Lite)
Two editions are produced for every release:
- **Standalone (Self-Contained, Partial IL-Trimmed, ~55–68 MB installed):** Bundles .NET 10 runtime in compressed single-file executables (`S3Pane` + `s3pane-cli`) with loose native libraries — zero prerequisites required and zero `%TEMP%` extraction.
- **Lite (Framework-Dependent, ~28 MB installed):** Requires [.NET 10 Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) on the machine — ultra-compact footprint.

```powershell
# Windows Standalone (Trimmed, win-x64 portable .zip + S3Pane-Setup-win-x64.exe)
.\scripts\publish-windows.ps1 -Trimmed -Installer

# Windows Lite (requires .NET 10 — portable .zip + S3Pane-Setup-win-x64-lite.exe)
.\scripts\publish-windows.ps1 -FrameworkDependent -Installer

# Windows portable .zip only (no Inno Setup required)
.\scripts\publish-windows.ps1 -Trimmed
```

```bash
# Linux & macOS Standalone (linux-x64, osx-arm64, osx-x64 tar.gz)
./scripts/publish-crossplatform.sh Release standalone

# Linux & macOS Lite (requires .NET 10)
./scripts/publish-crossplatform.sh Release lite
```

---

## Solution Architecture

```text
S3Pane/
├── src/
│   ├── S3Pane.Core/             # Pure domain models, abstractions, security guards, header/IAM/cache utilities
│   ├── S3Pane.Infrastructure/   # AWS SDK v4 S3/CloudFront/IAM clients, DPAPI/AES vault, SQLite repos, temp/thumb stores
│   ├── S3Pane.TransferEngine/   # Resumable 5 TB queue, Pipelines RAM copier, GCRA throttler, AES-GCM CSE, 3-way sync
│   ├── S3Pane.App/              # Avalonia 12 GPU-native Desktop UI (Dock, TreeDataGrid, AvaloniaEdit, Lightbox)
│   └── S3Pane.Cli/              # Full automation CLI (s3pane-cli)
├── tests/
│   └── S3Pane.Tests/            # 182 xUnit unit & integration tests (security, transfer, sync, local PC, AWS rules, UI invariants)
├── installer/windows/           # Inno Setup 6 Windows Installer script (S3Pane-Setup-win-x64.exe)
├── scripts/                     # Installer & portable self-contained publish scripts (Windows, Linux, macOS)
└── docs/                        # Feature parity roadmap
```

---

## License

Copyright (c) 2026 S3Pane Contributors.

S3Pane is free software: you can redistribute it and/or modify it under the terms of the [GNU General Public License](LICENSE) as published by the Free Software Foundation, either version 3 of the License, or (at your option) any later version (`GPL-3.0-or-later`).

All bundled third-party dependencies are MIT or Apache-2.0 licensed (fully compatible with GPLv3).
