# S3Desk — S3 Browser Feature Parity & Simultaneous Multi-Account Roadmap

Comprehensive feature parity checklist covering all 12 feature domains of **S3 Browser Pro** plus **S3Desk**-exclusive capabilities, delivered across 6 engineering phases and two post-release security/performance hardening audits on **.NET 10 LTS + Avalonia 12 (Skia GPU, zero WebView) + AWS SDK for .NET v4**.

## Simultaneous Multi-Account Architecture

Unlike single-account S3 desktop clients that activate only one account at a time, **S3Desk** runs a `MultiAccountConnectionPool` enabling:
- **Unlimited simultaneous connections** across AWS S3, Cloudflare R2, MinIO, Wasabi, Backblaze B2, DigitalOcean Spaces, Google Cloud Storage (S3 Interop), Ceph RGW, and custom S3-compatible providers.
- A unified left Explorer tree with active pane focus badges (`L` / `R`), External Buckets / Access Points (`Ctrl+E`), Hidden Buckets, and Dual-Pane Split View (`Left | Right`) across any two clouds.
- **Zero-Disk Cross-Account RAM Streaming** via bounded `System.IO.Pipelines` buffers — copying or syncing objects directly between accounts without creating temporary files on disk.

## Implementation Phases

| Phase | Scope | Status |
| :--- | :--- | :---: |
| **Phase 0 + 1** | Clean Architecture 6-project solution, SQLite + DPAPI/AES-256-GCM Credential Vault, `MultiAccountConnectionPool` + External Buckets, Avalonia 12 + `Dock.Avalonia` Multi-Account Split-Pane Shell, Bucket/Folder/Object CRUD, Upload/Download + Zero-Disk Cross-Account Stream Copy, `Tasks` / `Preview` / `Headers` / `Event Log` Dock Inspectors, `s3desk-cli` foundation | Completed |
| **Phase 2** | Resumable Multipart Upload/Download up to 5 TB (SQLite checkpointing), Checksums (`MD5`/`CRC32`/`CRC32C`/`SHA-1`/`SHA-256`), Lock-Free GCRA Bandwidth Throttling (+Schedules), HTTP/SOCKS5 Proxy, Incomplete Multipart Uploads Manager, 3-Way Folder & Cross-Account Sync Engine (Dry-Run Diff + CLI `sync`) | Completed |
| **Phase 3** | Bucket Policy Editor (`AvaloniaEdit` + Templates), Block Public Access, CORS, Lifecycle Rules GUI, Static Website Hosting, Server Access Logging (`Ctrl+G`), Cost Tags, Transfer Acceleration, Bucket Metrics + Cross-Account Config Clone, Live Versioning Manager (`Versions` tab + Delete Marker undelete), Storage Classes & Glacier Restore Wizard, Presigned & Web URLs Batch Generator, Default HTTP Headers & MIME Rules | Completed |
| **Phase 4** | S3 Object Lock (WORM Governance/Compliance, Legal Hold, Auto-Retention Upload Rules), `SSE-S3`/`SSE-KMS`/`SSE-C`, Streaming Client-Side Encryption (`AES-256-GCM`) & Compression (`GZip`/`Brotli`), Master Password App Lock (`PBKDF2-SHA256`), Encrypted Account Import/Export, AWS STS `AssumeRole` (+Interactive MFA OTP), AWS SSO Guidance, EC2 IMDSv2, Live `Permissions (ACL)` Dock Inspector | Completed |
| **Phase 5** | Amazon CloudFront Distributions Manager (Create / Enable / Disable / Delete) & Unlimited Batch Cache Invalidation (GUI + `s3desk-cli cf invalidate`); AWS IAM Users / Access Keys / Groups / Inline Policies (`AvaloniaEdit`) & 2-Click Bucket Sharing Wizard | Completed |
| **Phase 6** | Full `s3desk-cli` Automation (`accounts`, `ls`, `mb`, `rb`, `cp`, `mv`, `rm`, `presign`, `sync`, `cf invalidate`), 250k+ Object `BulkObservableCollection` + Debounced Filtering Benchmark, Self-Contained Cross-Platform Publish Scripts (Windows / macOS / Linux) | Completed |
| **Post-Release Hardening** | 4 Virtualized View Modes (`Details`, `Medium/Large Thumbnails`, `Gallery`), In-App Quick Look Lightbox, Zero-Trust 6-Gate Click-to-Open (NTFS MotW, Magic-Byte Anti-Masquerade, Decompression Bomb Guard), Hidden Buckets + Auto-Hide 403, Ergonomic Soft Dark/Light Themes, and Deep Security/Performance Audits (Rounds 1 & 2, 168 xUnit tests, 0 warnings) | Completed |
