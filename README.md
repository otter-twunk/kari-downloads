# Kari Downloads — Cove Extensions, Downloaders & Scrapers

Custom extensions repository for Kari's [Cove](https://github.com/yourcove/cove) desktop server, targeting `.NET 10` and `Cove.Sdk` / `Cove.Core` `v1.9.0`. The catalog ([`extensions/catalog.json`](./extensions/catalog.json)) currently registers **38 extensions**: **4** specialist tools (`BatchDownloader`, `BatchScraper`, `ExtensionUpdater`, `PlaybackStatsMaintainer`), **16** site downloaders (`IDownloaderProvider`), **15** metadata scrapers (`IScraperProvider`), and **3** reference examples (`ExampleUi`, `ExampleDownloader`, `ExampleScraper`).

---

## Documentation Map

| Audience | Document | Scope |
| :--- | :--- | :--- |
| **End-User** | [`USER-GUIDE.md`](./USER-GUIDE.md) | Day-to-day usage, initial setup, maintenance, and per-site configuration |
| **Developer / Extension** | [`DOWNLOAD-SCRAPE-WORKFLOW.md`](./DOWNLOAD-SCRAPE-WORKFLOW.md) | End-to-end download, import, metadata blending, and session architecture |
| **Developer / Extension** | [`MEDIA-OUTPUT-SPEC.md`](./MEDIA-OUTPUT-SPEC.md) | Faststart MP4 / H.264-HEVC / AAC-LC output contract (v1.1) |
| **Developer / Extension** | [`extensions/BatchDownloader/docs/API.md`](./extensions/BatchDownloader/docs/API.md) | HTTP API surface (`/api/ext/batch-downloader`) for native/mobile clients and helpers |
| **Developer / Extension** | [`extensions/XcomDownloader/docs/README.md`](./extensions/XcomDownloader/docs/README.md) | `yt-dlp` host setup and multi-media extraction behavior for X/Twitter |
| **AI Agent** | [`AGENTS.md`](./AGENTS.md) / [`CLAUDE.md`](./CLAUDE.md) | Autonomous authoring contract, hardening rules, and skill routing |

---

## Extension Lifecycle

```mermaid
flowchart LR
  S["scripts/new-extension.mjs"] --> I["extensions/* and Shared/"]
  I --> V["npm run verify"]
  V --> CI[".gitea/workflows/build.yml"]
  CI --> D["latest-manifest.json and Sync-ExtensionPackages.ps1"]
  D --> U["Cove ExtensionUpdater"]
```

1. **Scaffold**: `node scripts/new-extension.mjs` creates the extension project, `extension.json`, `extensions/catalog.json` entry, `MultiExtensionTemplate.slnx` registration, and xUnit test file in [`tests/KariDownloads.Tests/`](./tests/KariDownloads.Tests/).
2. **Implement**: Build against [`Directory.Build.props`](./Directory.Build.props) (`Cove.Sdk` / `Cove.Core` `v1.9.0`) and shared utilities in [`extensions/Shared/`](./extensions/Shared/), plus offline fixture tests via [`FakeDownloaderHost`](./tests/KariDownloads.Tests/Infrastructure/FakeDownloaderHost.cs).
3. **Verify**: `npm run verify` runs catalog/manifest validation, esbuild UI bundling, Release `dotnet test`, and `.zip` packaging (`artifacts/packages/<id>-<version>.zip`).
4. **Release & Sync**: Pushing a `<tagPrefix>v<version>` tag triggers [`.gitea/workflows/build.yml`](./.gitea/workflows/build.yml) to publish the versioned archive plus rolling `latest` assets (`<extensionId>-latest.zip` and `latest-manifest.json`). Sync the local package cache (`C:\Users\harls\Server\cove-stack\scripts\Sync-ExtensionPackages.ps1 -SourceId 'kari-downloads-gitea'`) so `ExtensionUpdater` sees updates immediately.

---

## Specialist Tools & Shared Infrastructure

| Component | Kind / Location | Responsibility |
| :--- | :--- | :--- |
| **`BatchDownloader`** | Tool ([`extensions/BatchDownloader/`](./extensions/BatchDownloader/)) | Persistent URL download queue, pre-tagging, Site Sessions vault, and `/api/ext/batch-downloader` |
| **`BatchScraper`** | Tool ([`extensions/BatchScraper/`](./extensions/BatchScraper/)) | Bulk library video scraping queue with auto-match and field-level metadata blending |
| **`ExtensionUpdater`** | Tool ([`extensions/ExtensionUpdater/`](./extensions/ExtensionUpdater/)) | Checks and installs extension updates from local `.zip` cache, manifest feeds, and static URLs |
| **`PlaybackStatsMaintainer`** | Tool ([`extensions/PlaybackStatsMaintainer/`](./extensions/PlaybackStatsMaintainer/)) | Finalizes idle playback sessions and maintains `ViewCount` and `CompleteCount` |
| **`KariDownloadsBridge.cs`** | Shared ([`extensions/Shared/KariDownloadsBridge.cs`](./extensions/Shared/KariDownloadsBridge.cs)) | Cross-`AssemblyLoadContext` BCL delegate bridge for HTML cache, inline metadata, sessions, and barriers |
| **`SiteRequestGate.cs`** | Shared ([`extensions/Shared/SiteRequestGate.cs`](./extensions/Shared/SiteRequestGate.cs)) | Per-host request pacing, firewall cooldowns, and 2-minute GET HTML cache |
| **`DownloaderUtilities.cs`** | Shared ([`extensions/Shared/DownloaderUtilities.cs`](./extensions/Shared/DownloaderUtilities.cs)) | Streaming and parallel HTTP Range downloads, progress reporting, gallery ZIPs, and HTML helpers |
| **`ScraperUtilities.cs`** | Shared ([`extensions/Shared/ScraperUtilities.cs`](./extensions/Shared/ScraperUtilities.cs)) | JSON-LD, OpenGraph, ISO `yyyy-MM-dd` date normalization, scene code, and DOM helpers |
| **`HlsDownloadHelper.cs`** | Shared ([`extensions/Shared/HlsDownloadHelper.cs`](./extensions/Shared/HlsDownloadHelper.cs)) | Concurrent `.m3u8` HLS segment downloader with variant selection and FFmpeg fallback |
| **`FfmpegLocator.cs`** | Shared ([`extensions/Shared/FfmpegLocator.cs`](./extensions/Shared/FfmpegLocator.cs)) | Locates Cove's bundled `ffmpeg` and `ffprobe` binaries on the host |
| **`MediaOutputSpec.cs`** | Shared ([`extensions/Shared/MediaOutputSpec.cs`](./extensions/Shared/MediaOutputSpec.cs)) | Pure v1.1 playback profile rules (`+faststart` MP4, H.264/HEVC `hvc1`, AAC-LC, stream hygiene) |
| **`MediaFinalizer.cs`** | Shared ([`extensions/Shared/MediaFinalizer.cs`](./extensions/Shared/MediaFinalizer.cs)) | Probes, losslessly remuxes/retags, verifies, swaps outputs, and indexes inline metadata |
| **`Access/`** | Shared ([`extensions/Shared/Access/`](./extensions/Shared/Access/)) | `RequestExecutor` (bounded fetches/retries), `UrlPolicy` (SSRF guards), `AccessClassifier` (challenge/WAF detection), and `SitePolicyRegistry` (per-site host/cookie/rate policies) |

---

## Developer CLI & Build Wiring

```bash
# Scaffold a compiled plugin, downloader, scraper, or native YAML scraper-pack
node scripts/new-extension.mjs --kind plugin --name MyPlugin --title "My Plugin" --categories "ui,tools"
node scripts/new-extension.mjs --kind downloader --name MySiteDownloader --domain mysite.com --entity Video --title "MySite Downloader"
node scripts/new-extension.mjs --kind scraper --name MySiteScraper --domain mysite.com --entity Video --title "MySite Scraper"
node scripts/new-extension.mjs --kind scraper-pack --name MySiteScraperPack --domain mysite.com --title "MySite Scraper Pack"

# Validate, build, test, and package
npm run validate   # Check extensions/catalog.json, extension.json manifests, and YAML packs
npm run build:ui   # Bundle React/Tailwind extension UIs via esbuild (dist/bundle.js + bundle.css)
npm run test       # Run xUnit offline fixture tests (dotnet test MultiExtensionTemplate.slnx -c Release)
npm run verify     # Full gate: validate + build:ui + test + package artifacts/packages/<id>-<version>.zip
```

- **Single Source of Truth (`extension.json`)**: Compiled extensions extend `CoveExtensionBase` and never redeclare manifest properties in C#; Cove injects metadata from `extension.json` at load time.
- **Compile-Only Host Contracts**: [`Directory.Build.props`](./Directory.Build.props) and [`Directory.Build.targets`](./Directory.Build.targets) reference `Cove.Sdk` and `Cove.Core` (`v1.9.0`) compile-only (`ProjectReference` when sibling `../cove` exists, NuGet `PackageReference` in CI) and strip host-provided assemblies (`Cove.*`, `Microsoft.EntityFrameworkCore*`, `Npgsql*`, `Pgvector*`, `MediatR.Contracts`) from publish output.
- **Agent Authoring**: In Antigravity or Claude Code, [`AGENTS.md`](./AGENTS.md) and the bundled skills in [`.agents/plugins/cove-extension-builder/`](./.agents/plugins/cove-extension-builder/) (`cove-plugin-authoring`, `cove-downloader-authoring`, `cove-scraper-authoring`) drive site inspection, scaffolding, testing, and verification.
