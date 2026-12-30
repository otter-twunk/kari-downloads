# Downloaders vs. Scrapers: End-to-End Workflow Map

This document maps how Cove's **downloaders** and **scrapers** differ in responsibility and interact across the two download origins (**Cove native** vs. the **BatchDownloader** extension), plus how **BatchScraper** repairs or backfills metadata afterward.

It complements [MEDIA-OUTPUT-SPEC.md](MEDIA-OUTPUT-SPEC.md) and is grounded in Cove 1.8.1's live OpenAPI spec, Cove logs, database inspection, `extensions/BatchDownloader/BatchDownloadQueueService.cs`, and `extensions/BatchScraper/ui/utils/batchScrapeRunner.ts`.

---

## 1. Roles: Downloaders vs. Scrapers

| Dimension | Downloaders (`IDownloaderProvider`) | Scrapers (`IScraperProvider` or YAML pack) |
|---|---|---|
| **Primary job** | Turn a URL into a **media file** | Turn a URL, title/filename, or fingerprint into **metadata** |
| **Input** | Page URL matched by declared URL patterns | URL, title/name, file fragment, or metadata server (e.g. StashDB) |
| **Output** | Media file in the job's temp folder + optional *inline* metadata (`InlineVideoMetadata`) | Title, studio, performers, tags, release date, details, scene code, director, cover, URLs |
| **Writes to library?** | No — Cove's `DownloaderService` imports the file | No — Cove's `ScrapeAttemptService` applies the result (automatically or after review) |
| **Examples** | `kari-downloads` site downloaders, community `yt-dlp` | `karinauts.scrapers/*` site scrapers, StashDB Identify |

---

## 2. End-to-End Workflow Map

```mermaid
flowchart TD
  subgraph A["Origin A: Cove native (single or batch)"]
    A1["Paste URL(s) in Cove UI"] --> A2["POST /api/system/downloaders/match"]
    A2 --> A3["Preflight duplicate check"]
    A3 --> A4["POST /api/system/downloaders/download or /download-batch (autoApplyMetadata, createMissing*, markOrganized, followUp: scrapeVideos, generate)"]
  end

  subgraph B["Origin B: BatchDownloader extension"]
    B1["Paste free text or URLs (BatchDownloadPage.tsx)"] --> B2["Extract and de-duplicate URLs; per-host pacing; persistent queue"]
    B2 --> B3["IDownloaderService.MatchUrlAsync select preferred match"]
    B3 --> B4["Optional pre-created placeholder entity (studio, tags, performers, group)"]
    B4 --> B5["IDownloaderService.DownloadAndImportAsync (DownloaderImportRequest - no AutoApplyMetadata)"]
  end

  A4 --> C
  B5 --> C

  C["Cove DownloaderService runs matched provider: MatchAsync to DownloadAsync into job temp folder"] --> D["MediaFinalizer (MEDIA-OUTPUT-SPEC v1): MP4 +faststart / hvc1 / AAC"]
  D --> E["DownloaderResult: LocalPath + OriginalFilename + InlineVideoMetadata"]
  E --> F["Cove Import: Move to E:/Cove/media/_downloads/videos, create Video + File, store source URL"]

  F --> G{"Download origin?"}
  G -- "Native (autoApplyMetadata)" --> H["Find matching URL scraper; if found, scraper wins over inline metadata, otherwise inline metadata is applied"]
  G -- "BatchDownloader (autoApplyMetadata)" --> H2["LoopbackCoveApiClient to /api/scrape-attempts to /apply (hits 2-min shared HTML cache); fallback to InlineVideoMetadata via KariDownloadsBridge"]

  F --> J["OnCreated video hooks (e.g. Apple Playback)"]
  F --> K["Library scan to generate previews, sprites, HLS"]
  H --> L["Optional follow-up: scrapeVideos, generate"]
  H2 --> L
  F -.-> M["Post-import fix / backfill: BatchScraper (auto-match or fallback) or Identify via StashDB"]
```

---

## 3. Comparing the Two Download Origins

| Capability | Cove Native (`/download`, `/download-batch`) | BatchDownloader Extension (`BatchDownloadQueueService`) |
|---|---|---|
| **Input** | Single URL or native batch URL list | Free text containing URLs; automatic de-duplication |
| **Provider matching** | Core `IDownloaderService.MatchUrlAsync` | Same core matcher, plus per-host pacing and tie-breaking between competing matches |
| **Duplicate handling** | Preflight endpoint before queuing | `AllowDuplicateDownload` flag on `DownloaderImportRequest` |
| **Queue & resilience** | Standard Cove `download` jobs | Persistent queue in one `download-batch` job with pause, skip, and retry |
| **User-chosen fields** | Passed in request options | Creates an optional placeholder entity with studio, tags, performers, and group before downloading |
| **Downloader inline metadata** | **Applied** (unless a matching URL scraper takes precedence) | **Applied** via `KariDownloadsBridge` + `IVideoRepository` when no URL scraper matches |
| **Post-download scrape** | **Supported** (`followUp.scrapeVideos`) | **Supported** via `LoopbackCoveApiClient` (`/api/scrape-attempts` → `/apply`, preserving pre-selected `StudioId`) |
| **Post-download generate** | Optional follow-up (`generate`) | **Supported** on queue drain via `/api/metadata/generate` (`BatchDownloadPage.tsx` checkboxes) |

### Observed Data Impact (December 2026 Audit)

- Database inspection showed metadata coverage on downloaded videos varies sharply by site (e.g., `justthegays.tv`: 65/248 videos with studio; `justthegays.com`: 30/109).
- For `justthegays.tv`, the break aligns cleanly by import week:
  - **Up to 2 Nov:** 65 videos — all have both title and studio.
  - **From 9 Nov onward:** 183 videos — blank title and no studio.

---

## 4. BatchScraper Per-Video Scrape & Apply Pipeline

BatchScraper's backend only persists the queue; scraping and applying run per video in `extensions/BatchScraper/ui/utils/batchScrapeRunner.ts`:

```mermaid
flowchart LR
  S1["GET /api/videos/{id} (fetchVideoDetails)"] --> S2["resolveScraperForVideo: explicit ID or __auto__ (longest matching URL/site pattern, else fallbackScraperId)"]
  S2 --> S3["POST /api/scrape-attempts { scraperId, entityType: 'video', entityId, inputKind: 'url' | 'name', url?, name? }"]
  S3 --> S4["Build replaceFields and collectionModes from MetadataBlendConfig"]
  S4 --> S5["POST /api/scrape-attempts/{attempt.id}/apply (ApplyVideoScrapeAttemptDto)"]
```

Key implementation details verified in `batchScrapeRunner.ts`:

1. **Input selection (`url` vs. `name`):**
   - Checks `findMatchingScraperUrl(video, scraper)` against `scraper.urls` (mirrors Cove's `ScraperService.UrlMatchesPattern`, ignoring catch-all patterns) and `scraper.preferenceSites` (normalized hostname/subdomain match).
   - Uses `inputKind: "url"` when a matching URL exists and the scraper supports URL scraping; otherwise falls back to `inputKind: "name"` using the existing title (if not blank or a raw filename) or `cleanVideoFilename(basename)`.
2. **Auto-match ranking (`__auto__`):**
   - Evaluates all URL-capable scrapers that match any URL on the video, selects the one with the longest matching pattern string (`strength`), and falls back to `config.fallbackScraperId` if none match.
3. **Field blend rules (`MetadataBlendConfig`):**
   - Scalar fields (`title`, `date`, `details`, `code`, `director`) support `"skip" | "if_empty" | "overwrite"` (`title` treats raw filenames as empty via `isTitleBlankOrRawFilename`).
   - Cover image (`image`) supports `"skip" | "if_missing" | "overwrite"`.
   - Collections (`performers`, `tags`) support `"merge" | "replace" | "skip"`; `studio` maps to `"replace" | "skip"`; `urls` supports `"merge" | "skip"`.
   - If `replaceFields` is empty, all `collectionModes` are `"skip"`, and `markOrganized` is false, the video is skipped without calling `/apply`.
4. **Apply payload (`POST /api/scrape-attempts/{attempt.id}/apply`):**
   - Sends `{ replaceFields, collectionModes, createMissingTags, createMissingPerformers, createMissingStudio, markOrganized, hydratePerformers, selectedCandidateIndex: 0 }`.
   - Intentionally omits `removedPerformerIds` and `removedTagIds` because Cove's `ScrapeAttemptService` natively clears collections when `collectionModes` is `"replace"`.

---

## 5. Implemented Remediation & Session Architecture

1. **Cross-extension `KariDownloadsBridge` (`extensions/Shared/KariDownloadsBridge.cs`):**
   - Uses BCL `Func<string, string?, CancellationToken, Task<string?>>` over `IExtensionServiceExchange` so isolated extension `AssemblyLoadContext`s share:
     - Per-host `SiteRequestGate` pacing, firewall cooldowns, and a 2-minute GET HTML cache (eliminating downloader/scraper double-fetches).
     - An ephemeral 10-minute `InlineVideoMetadata` cache populated by `MediaFinalizer.CompleteVideoAsync`.
     - Scoped site sessions (`BatchSessionVaultService`) and barrier status reporting (auto-pausing `BatchDownloadQueueService` on challenges/429s without burning retries).
2. **`BatchDownloader` metadata & generation (`extensions/BatchDownloader/BatchDownloadQueueService.cs`, `LoopbackCoveApiClient.cs`):**
   - When `autoApplyMetadata` is enabled and `DownloadAndImportAsync` returns `finalEntityId`, `BatchDownloadQueueService` runs native `/api/scrape-attempts` → `/apply` when a URL scraper matches, or falls back to cached `InlineVideoMetadata` (e.g., `XcomDownloader`) without ever failing/re-downloading an imported video on metadata errors.

| Component | File | Role |
|---|---|---|
| `KariDownloadsBridge` | `extensions/Shared/KariDownloadsBridge.cs` | Cross-`AssemblyLoadContext` BCL delegate exchange over `IExtensionServiceExchange` for HTML cache, inline metadata, sessions, and barriers |
| `BatchSessionVaultService` | `extensions/BatchDownloader/BatchSessionVaultService.cs` | Stores scoped site cookies and User-Agent per domain; exposes `/api/ext/batch-downloader/sessions` |
| `LoopbackCoveApiClient` | `extensions/BatchDownloader/LoopbackCoveApiClient.cs` | Calls local Cove `/api/scrape-attempts`, `/apply`, and `/api/metadata/generate` over loopback |
| `SiteRequestGate` | `extensions/Shared/SiteRequestGate.cs` | Per-host pacing, firewall cooldowns, and 2-minute GET HTML cache shared by downloaders and scrapers |
| Site consumers | `BoyfriendtvAuthHelper`, `Thisvid*`, `XcomDownloader`, `JustTheGays*`, `GaysBeingGay*`, `GoldGay*`, `Gay*` | Consume pushed sessions, report barriers, and populate/read `KariDownloadsBridge` caches |
   - Fires `POST /api/metadata/generate` on queue drain when generation flags are enabled in `BatchDownloadPage.tsx`.
3. **Backfill existing untitled downloads:**
   - Use `BatchScraper` in `__auto__` mode (`concurrency: 1`, `hydratePerformers: false`) or native `/api/scrape-attempts` → `/apply` to repair historical untitled `justthegays.tv` imports.
