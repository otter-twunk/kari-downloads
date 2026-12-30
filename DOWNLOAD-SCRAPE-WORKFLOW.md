# Downloaders vs. Scrapers: End-to-End Workflow Map

This document maps how Cove's **downloaders** and **scrapers** differ in responsibility and interact across the two download origins (**Cove native** vs. the **BatchDownloader** extension), how **BatchDownloader** manages staging, Save for Later, Protocol v2 site sessions, and post-import metadata/repair, and how **BatchScraper** backfills metadata afterward.

It complements [MEDIA-OUTPUT-SPEC.md](MEDIA-OUTPUT-SPEC.md) and is grounded in the **Cove SDK/Core 1.9.0** baseline (`Directory.Build.props`: `CoveSdkVersion = 1.9.0`, `CoveCoreVersion = 1.9.0`, `CoveMinVersion = 0.7.1`) and the live extension sources in `extensions/BatchDownloader/`, `extensions/BatchScraper/`, and `extensions/Shared/`.

---

## 1. Roles: Downloaders vs. Scrapers

| Dimension | Downloaders (`IDownloaderProvider`) | Scrapers (`IScraperProvider` or YAML pack) |
|---|---|---|
| **Primary job** | Turn a URL into a **media file** | Turn a URL, title/filename, or fingerprint into **metadata** |
| **Input** | Page URL matched by declared URL patterns | URL, title/name, file fragment, or metadata server (e.g., StashDB) |
| **Output** | Media file in the job's temp folder + optional *inline* metadata (`InlineVideoMetadata`) | Title, studio, performers, tags, release date, details, scene code, director, cover, URLs |
| **Writes to library?** | No — Cove's `IDownloaderService` imports the file | No — Cove's `ScrapeAttemptService` applies the result (automatically or after review) |
| **Examples** | `kari-downloads` site downloaders, community `yt-dlp` | `karinauts.scrapers/*` site scrapers, StashDB Identify |

---

## 2. End-to-End Workflow Map

Origin B (**BatchDownloader**) wraps Cove's downloader pipeline with persistent staging (`BatchStagingService`), Save for Later (`SavedLinksService`), host-specific match short-circuiting (`DedicatedDownloaderMatcher`), X/Twitter companion handoff (`x-archive`), Protocol v2 session/barrier handling, post-import metadata enrichment (`ApplyPostImportMetadataAsync`), and deferred repair (`MetadataRepairQueue`).

```mermaid
flowchart TD
  subgraph A["Origin A: Cove native (single or batch)"]
    A1["Paste URL(s) in Cove UI"] --> A2["POST /api/system/downloaders/match"]
    A2 --> A3["POST /api/system/downloaders/preflight"]
    A3 --> A4["POST /api/system/downloaders/download or /download-batch"]
  end

  subgraph B["Origin B: BatchDownloader extension"]
    B0["SavedLinksService (/api/ext/batch-downloader/saved)"] -->|"POST /saved/enqueue"| B2
    B1["BatchDownloadPage.tsx -> BatchStagingService (/staging, /staging/items)"] -->|"POST /queue"| B2
    B2["BatchDownloadQueueService.EnqueueAsync: ExtractUrls, preflight, queue.v1"] --> B3["DedicatedDownloaderMatcher.MatchUrlAsync (host-specific IDownloaderProvider before IDownloaderService)"]
    B3 --> B4["BatchDownloaderExtension.SelectPreferredMatch (prefer non-Text entity)"]
    B4 -->|"X status / xcom.video"| X1["Tag companionTarget = x-archive (skip preflight and placeholder)"]
    B4 -->|"Standard media"| B5["Optional placeholder entity via CreateEntityWithMetadataAsync (studio, tags, performers, group)"]
    X1 --> B6["IDownloaderService.DownloadAndImportAsync (DownloaderImportRequest)"]
    B5 --> B6
  end

  A4 --> C
  B6 -->|"ForwardedToCompanion message"| X2["Mark Completed / ForwardedToCompanion; SavedLinksService.OnQueueItemForwardedAsync"]
  B6 -->|"Barrier exception (429 / challenge / auth)"| W1["Stage = WaitingForAccess; retry on RetryAt or WakeWaitingSiteAsync"]
  B6 -->|"Media downloaded"| C

  C["Matched IDownloaderProvider: MatchAsync to DownloadAsync into job temp folder"] --> D["MediaFinalizer.CompleteVideoAsync (MEDIA-OUTPUT-SPEC v1): MP4 +faststart / hvc1 / AAC + InlineVideoMetadata cache"]
  D --> E["Cove Import: Move to media library, create Video + File, store source URL"]

  E --> G{"Download origin?"}
  G -- "Native (autoApplyMetadata)" --> H["Matching URL scraper wins over inline metadata; otherwise inline metadata applies"]
  G -- "BatchDownloader (AutoApplyMetadata on Video)" --> H2["ApplyPostImportMetadataAsync: InlineVideoMetadata first, then LoopbackCoveApiClient scraper, else MetadataRepairQueue"]

  E --> J["OnCreated video hooks (e.g., Apple Playback)"]
  E --> K["Library scan to generate previews, sprites, HLS"]
  H --> L["Optional follow-up: scrapeVideos, POST /api/metadata/generate on queue drain"]
  H2 --> L
  H2 -->|"Completion sync"| SL["SavedLinksService.OnQueueItemCompletedAsync (Status = Downloaded)"]
  E -.-> M["Post-import fix / backfill: BatchScraper (__auto__ or fallback) or MetadataRepairQueue"]
```

---

## 3. Comparing the Two Download Origins & Origin B Services

| Capability | Cove Native (`/download`, `/download-batch`) | BatchDownloader Extension (`BatchDownloadQueueService`) |
|---|---|---|
| **Input & workspace** | Single URL or native batch URL list | Free text or URL list via `BatchStagingService` (`/staging`, `/staging/items`) and `SavedLinksService` (`/saved`) |
| **Provider matching** | Core `IDownloaderService.MatchUrlAsync` | `DedicatedDownloaderMatcher.MatchUrlAsync` short-circuits host-specific providers before `IDownloaderService.MatchUrlAsync`, paced by `HostPacer` (`2.5s` same-host interval when network-bound) |
| **Duplicate handling** | Preflight endpoint before queuing | `LoopbackCoveApiClient.TryPreflightAsync` on enqueue/staging (skipped for `AllowDuplicates` and `x-archive` items) + `AllowDuplicateDownload` on `DownloaderImportRequest` |
| **Queue & resilience** | Standard Cove `download` jobs | Persistent `queue.v1` in one `download-batch` job with pause, skip, retry, reorder, `finish-after-current`, `ETag` polling, `/queue/changes`, and `WaitingForAccess` barrier suspension |
| **User-chosen fields** | Passed in request options | Optional placeholder entity via `CreateEntityWithMetadataAsync` (studio, tags, performers, group) before downloading |
| **Downloader inline metadata** | **Applied** (unless a matching URL scraper takes precedence) | **Applied first** to empty fields via `ApplyInlineVideoMetadataAsync` from `KariDownloadsBridge` |
| **Post-download scrape** | **Supported** (`followUp.scrapeVideos`) | **Supported** via `LoopbackCoveApiClient.TryApplyScraperMetadataAsync` (`/api/scrape-attempts` -> `/apply`), with failures/deferrals queued to `MetadataRepairQueue` |
| **Post-download generate** | Optional follow-up (`generate`) | **Supported** on queue drain via `LoopbackCoveApiClient.TriggerGenerateAsync` -> `POST /api/metadata/generate` |

### Origin B Supporting Components

1. **`DedicatedDownloaderMatcher` (`extensions/BatchDownloader/DedicatedDownloaderMatcher.cs`):**
   - `BatchDownloaderExtension.InitializeAsync` attaches `ExtensionManager` via `DedicatedDownloaderMatcher.AttachExtensionManager`.
   - `DedicatedDownloaderMatcher.MatchUrlAsync` calls `FindDedicatedProvidersForUrl`, which filters `IDownloaderProvider` descriptors using `IsDedicatedPatternMatch` (concrete host-specific or `*.domain.tld` patterns; excludes catch-all wildcards such as `*`, `https://*`, or `http*://*/*`).
   - Runs matching inside `HostPacer.RunConditionalAsync`, advancing the `2.5s` per-host cooldown only when elapsed time reaches `NetworkPaceThreshold` (`25 ms`), so zero-HTTP pattern matches incur no artificial delay.
   - If any dedicated provider returns a non-null match with `Divert == false`, returns immediately without invoking wildcard providers like `yt-dlp`. Otherwise falls back to `HostPacer.RunAsync(url, () => fallbackService.MatchUrlAsync(url, ct), ct)`.
   - `BatchDownloaderExtension.SelectPreferredMatch` then picks the first match whose `SupportedEntity` is not `"Text"` (falling back to the first match).
   - Used consistently across `POST /match`, `BatchDownloadQueueService.EnqueueAsync`, `BatchStagingService.AppendItemsAsync`, `SavedLinksService.BuildItemAsync`, and `SavedLinksService.RecheckOneAsync`.

2. **`BatchStagingService` (`extensions/BatchDownloader/BatchStagingService.cs`):**
   - Persists the Paste & Stage URL workspace under store key `"staging.v1"` (`BatchStagingStateDto`, capped at 2,000 items/dismissed URLs).
   - Exposed at `GET /api/ext/batch-downloader/staging`, `PUT /api/ext/batch-downloader/staging`, `POST /api/ext/batch-downloader/staging/items` (`AppendItemsAsync`), and `DELETE /api/ext/batch-downloader/staging`.
   - Uses `Revision` and weak/strong `ETag` (`"staging-{revision}"`) with `If-Match` optimistic concurrency (`412 Precondition Failed` with `STAGING_REVISION_CONFLICT`), plus `Idempotency-Key` support via `IdempotencyCacheService` on `POST /staging/items`.
   - `AppendItemsAsync` extracts/deduplicates URLs, canonicalizes X status links via `LinkMetadataFetcher.ParseXStatusUrl`, matches concurrently (`SemaphoreSlim(4, 4)`) via `DedicatedDownloaderMatcher.MatchUrlAsync`, tags X companion items (`companionTarget: "x-archive"`), and runs `LoopbackCoveApiClient.TryPreflightAsync` on non-companion matches.

3. **`SavedLinksService` (`extensions/BatchDownloader/SavedLinksService.cs`):**
   - Persists Save for Later links under `"saved-links.v1"` (`SavedLinkItemDto` statuses: `Saved`, `Queued`, `Forwarded`, `Downloaded`, `Archived`).
   - Supports both supported and unsupported HTTP/HTTPS links, storing downloader support (`DedicatedDownloaderMatcher.MatchUrlAsync`), scraper support (`LoopbackCoveApiClient.ListScrapersAsync` + `ResolveBestUrlScraper`), Cove tag IDs (`ITagRepository.FindOrCreateByNamesAsync`), and best-effort page metadata (`LinkMetadataFetcher.FetchAsync` backed by `UrlPolicy.CreateSafeHttpClientCore`).
   - Exposed under `/api/ext/batch-downloader/saved` (`GET /saved` with `q`, `status`, `support`, `domain`, `entityType`, `tag`, `priority`, `mine`, `sort`, `dir`, `page`, `pageSize`; `POST /saved`; `GET /saved/{id}/thumbnail` via `ThumbnailProxyService`; `PATCH /saved/{id}`; `DELETE /saved/{id}`; `POST /saved/bulk`; `POST /saved/enqueue`; `POST /saved/recheck`; `GET /saved/export`).
   - `BatchDownloadQueueService.RunQueueProcessorLoopAsync` updates linked saved items via `OnQueueItemCompletedAsync` (`Status = "Downloaded"`, `ImportedEntityId`) and `OnQueueItemForwardedAsync` (`Status = "Forwarded"`, `CompanionTarget = "x-archive"`, `CompanionBatchId`).

4. **`x-archive` Companion Forwarding:**
   - X/Twitter status URLs (`LinkMetadataFetcher.ParseXStatusUrl`), matches from `karinauts.downloaders.xcom.video`, or synthetic companion labels (`LinkMetadataFetcher.IsSyntheticCompanionLabel`) are marked `companionTarget = "x-archive"`.
   - Companion items bypass Cove duplicate preflight and pre-download placeholder creation (`IsCompanionForwardItem`).
   - When `DownloadAndImportAsync` hands off to `x-archive` and raises a message matching `Forwarded to x-archive (batch <id>)` (`TryParseCompanionForwardMessage`), `BatchDownloadQueueService` marks the queue item `Status = "Completed"`, `Stage = "ForwardedToCompanion"`, `Progress = 100`, and notifies `SavedLinksService.OnQueueItemForwardedAsync`.

### Post-Import Metadata & Deferred Repair (`ApplyPostImportMetadataAsync`)

In `BatchDownloadQueueService.RunQueueProcessorLoopAsync`, after `DownloadAndImportAsync` returns a non-null result for an unskipped `DownloaderEntity.Video` with `AutoApplyMetadata == true` and a resolved `videoId` (`result.EntityId ?? entityId`), `ApplyPostImportMetadataAsync` executes the following sequence without ever failing or rolling back the imported media:

```mermaid
sequenceDiagram
  autonumber
  participant Q as "BatchDownloadQueueService"
  participant B as "KariDownloadsBridge"
  participant R as "Cove Repositories (IVideo/IStudio/ITag/IPerformer/IBlobService)"
  participant L as "LoopbackCoveApiClient"
  participant C as "Cove Loopback HTTP API"
  participant M as "MetadataRepairQueue"

  Q->>B: "TryGetInlineVideoMetadataAsync([item.Url, metaUrl, item.RawUrl])"
  alt "InlineVideoMetadata cached"
    B-->>Q: "ScrapedVideoDto"
    Q->>R: "ApplyInlineVideoMetadataAsync (fill empty scalar fields, URLs, studio if not preselected, tags, performers, cover <= 10 MB)"
  else "No inline metadata"
    B-->>Q: "null"
  end

  Q->>L: "TryApplyScraperMetadataAsync(videoId, metaUrl, studio/create/organize flags)"
  L->>L: "GetOrMintTokenAsync (ephemeral Admin/Owner token with HasPassword)"
  L->>C: "GET /api/system/scrapers"
  C-->>L: "List<ScraperSummaryDto>"
  L->>L: "ResolveBestUrlScraper(metaUrl, scrapers)"

  alt "URL scraper matched"
    L->>C: "GET /api/videos/{videoId}"
    C-->>L: "VideoSnapshotDto (preserves non-empty & inline-filled fields)"
    L->>C: "POST /api/scrape-attempts (inputKind: url, url: metaUrl)"
    C-->>L: "ScrapeAttemptDto"
    alt "Attempt succeeded"
      L->>C: "POST /api/scrape-attempts/{attempt.Id}/apply (replaceFields, collectionModes, flags)"
      C-->>L: "200 OK"
      L-->>Q: "(MatchedScraper: true, Applied: true, Detail: scraper.Name)"
    else "Attempt failed / returned null"
      L-->>Q: "(MatchedScraper: true, Applied: false, Detail: reason)"
      Q->>M: "EnqueueOnceAsync (MetadataRepairJobDto, State: WaitingForAccess, LastErrorCode: SCRAPE_APPLY_DEFERRED)"
    end
  else "No URL scraper matched (or no token)"
    L-->>Q: "(MatchedScraper: false, Applied: false, Detail)"
  end

  Note over Q,M: "If TryApplyScraperMetadataAsync throws, AccessWire.TryRead classifies failure and enqueues MetadataRepairJobDto (State: WaitingForAccess or Pending, NotBefore: failure.RetryAt)"
```

Key implementation details verified in `BatchDownloadQueueService.cs`, `LoopbackCoveApiClient.cs`, and `MetadataRepairQueue.cs`:
- **Inline metadata runs first (`ApplyInlineVideoMetadataAsync`):** Populates `Title` (only when blank or matching the primary file's basename/stem), `Details`, `Code`, `Director`, `Date` (`yyyy-MM-dd`), missing `Urls`, `StudioId` (only when `!hasPreselectedStudio && !video.StudioId.HasValue`), `TagNames`, `PerformerNames`, and `ImageBlobId` (downloading `image/*` up to `10 * 1024 * 1024` bytes via `IBlobService`).
- **Loopback token minting (`LoopbackCoveApiClient.GetOrMintTokenAsync`):** Cove 1.9.0+ creates a passwordless Owner account at first start that cannot authenticate tokens until a password is set; `LoopbackCoveApiClient` selects an active, unlocked Admin/Owner with `HasPassword == true` and mints a 6-hour `batch-downloader-ephemeral` token scoped to `ScopedLoopbackPermissions` (`system.read`, `videos.read`, `videos.write`, `videos.scrape`, `tags.write`, `performers.write`, `studios.write`, `jobs.run`), revoking it on queue drain or shutdown (`RevokeActiveTokenAsync`).
- **Scraper field preservation:** `TryApplyScraperMetadataAsync` fetches `GET /api/videos/{videoId}` *after* inline metadata is applied, so `replaceFields` only targets fields that remain empty/raw-filename, `collectionModes` merges `performers`, `tags`, and `urls`, and `studio` uses `"skip"` if `hasPreselectedStudio || hasExistingStudio` (else `"replace"`).
- **Idempotent repair deferral (`MetadataRepairQueue`):** Stores up to 200 `MetadataRepairJobDto` records in `"metadata-repairs.v2"` keyed by `IdempotencyKey = $"video:{videoId}:metadata-v2"`, preserving `PreserveStudio`, `BlendProfile = "safe-backfill-v1"`, `SourceUrl`, and `MediaId` (`#cove-media=...`). Exposed via `GET /api/ext/batch-downloader/metadata-repairs` and woken by `MetadataRepairQueue.WakeSiteAsync` when sessions are pushed/imported/tested.
- **Post-download generation on queue drain:** While items complete, `RunQueueProcessorLoopAsync` appends `Video` IDs to `_pendingGenerateVideoIds` whenever `_pendingGenerateOptions is { HasAnyEnabled: true }` (configurable at enqueue time or live via `POST /api/ext/batch-downloader/queue/generate-options`). When the queue drains to `Idle`, it calls `LoopbackCoveApiClient.TriggerGenerateAsync` -> `POST /api/metadata/generate` (`thumbnails`, `previews`, `sprites`, `phashes`, `md5`, `videoIds`) as best-effort without failing completed downloads.

### Historical Baseline Audit (December 2026 — Historical Context)

> [!NOTE]
> The metrics below document the pre-remediation Cove 1.8.1 database audit from December 2026 that motivated `KariDownloadsBridge`, `ApplyPostImportMetadataAsync`, and `BatchScraper`.

- Historical database inspection showed metadata coverage on downloaded videos varied sharply by site (e.g., `justthegays.tv`: 65/248 videos with studio; `justthegays.com`: 30/109).
- For `justthegays.tv`, the break aligned cleanly by import week:
  - **Up to 2 Nov:** 65 videos — all had both title and studio.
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

## 5. Protocol v2 Session Vault, Transport & Barrier Architecture

Downloaders and scrapers run in isolated `AssemblyLoadContext` instances and coordinate site access, encrypted cookies, request pacing, and firewall barriers through `KariDownloadsBridge`, `RequestExecutor`, `SitePolicyRegistry`, and `BatchSessionVaultService`:

```mermaid
flowchart LR
  subgraph Consumers["Isolated Downloader / Scraper ALCs"]
    DL["Site Downloaders & Scrapers"] --> RE["RequestExecutor.FetchDocumentAsync (or SiteRequestGate)"]
  end

  subgraph Policy["Shared Access Policy & Transport"]
    SPR["SitePolicyRegistry (15 registered sites, CookieSelector, PolicyMatch)"]
    UP["UrlPolicy (SSRF IP/host filter, max 5 redirects, 25s timeout, 2M char cap)"]
    AC["AccessClassifier (429, Cloudflare, Sucuri, login/age/consent walls)"]
    RE --> SPR
    RE --> UP
    RE --> AC
  end

  subgraph Bridge["KariDownloadsBridge / KariDownloadsBridgeHub (IExtensionServiceExchange)"]
    HUB["KariDownloadsBridgeHub"]
    CACHE["2-min HTML cache (CacheIdentity.DocumentKey) + 10-min InlineVideoMetadata cache"]
    GATES["Per-host HostGateState leases & cooldowns (IsRateLimit flag)"]
    HUB --- CACHE
    HUB --- GATES
  end

  subgraph Vault["BatchDownloader Session Vault & Queue Wakeup"]
    API["/api/ext/batch-downloader/sessions/v2, /import-netscape, /{siteKey}/test"]
    BSV["BatchSessionVaultService (exact-URI CookieSelector, Netscape export)"]
    PSS["ProtectedSessionStore (DPAPI-encrypted sessions.v2 + barriers.v2)"]
    WAKE["Queue WakeWaitingSiteAsync & RepairQueue.WakeSiteAsync"]
    API --> BSV
    BSV --> PSS
    API -->|"On fresh push / import / valid probe"| WAKE
  end

  RE -->|"session.headers.v2, html.get/put, gate.acquire/release"| HUB
  AC -->|"session.barrier"| HUB
  HUB -->|"sessionLookup / sessionHeadersLookup / barrierReporter"| BSV
  BSV -->|"session.invalidate.v2 (clear non-rate-limit gate blocks & HTML cache)"| HUB
```

### 5.1 Protocol v2 Session Vault & Encrypted Storage (`BatchSessionVaultService`, `ProtectedSessionStore`)

- **Protocol v2 API endpoints (`extensions/BatchDownloader/BatchDownloaderExtension.cs`):**
  - `GET /api/ext/batch-downloader/access/capabilities`: Advertises `protocolVersion: 2`, `sessionPush`, `netscapeImport`, `encryptedPersistence`, `structuredCookies`, `partitionedCookies: "browser-only"`, `sessionHeadersByExactUri`, `supportedSiteKeys`, `resolverBackends`, and `storeState`.
  - `GET /api/ext/batch-downloader/sessions/v2`: Returns `storeState` and redacted `SiteSessionStatusV2Dto` entries (cookie names/domains, counts, `VerificationState`, `BarrierState`, `CanProbe`, `RequiresUserAction` — never raw cookie values).
  - `POST /api/ext/batch-downloader/sessions/v2`: Accepts `PushSiteSessionV2Request` (`ProtocolVersion == 2`, 64 KiB body cap, max 25 cookies / 16 KiB serialized cookies), validates domain/path/expiry/atoms, rejects tracker cookies, filters to `PolicyMatch.Wanted`, and defaults retention to 24 hours (`retainHours` configurable between 1 and 720).
  - `POST /api/ext/batch-downloader/sessions/v2/import-netscape`: Accepts `ImportNetscapeCookiesRequest` (80 KiB body cap; 64 KiB `cookiesText` cap) supporting both 7-column Netscape `cookies.txt` exports and Cookie-Editor JSON arrays, defaulting to `DefaultNetscapeRetainHours = 168` (7 days) and `acceptAllNonTrackerCookies: true`.
  - `POST /api/ext/batch-downloader/sessions/v2/{siteKey}/test`: Runs one controlled probe via `RequestExecutor.FetchDocumentAsync(..., AccessOperation.SessionProbe, hasRealContent: body => AccessClassifier.HasSessionProbeContent(policy.SiteKey, body))` and updates `VerificationState` (`VALIDATED` vs. `REQUIRES_USER`).
  - `DELETE /api/ext/batch-downloader/sessions/v2/{siteKey}`: Removes the stored session and invalidates site caches.
  - Legacy `/api/ext/batch-downloader/sessions` endpoints remain for compatibility and delegate into the v2 store, with idempotent `sessions.v1` -> `sessions.v2` migration on hydration.
- **Encrypted persistence (`extensions/BatchDownloader/ProtectedSessionStore.cs`):**
  - Encrypts `sessions.v2` (`ProtectedEnvelope` with `SchemaVersion = 2`) using ASP.NET Core `IDataProtectionProvider` (`DataProtectionSessionProtector`, purpose `"KariDownloads" / "SiteSessions" / "v2"`, falling back to `%LocalApplicationData%\KariDownloads\dpapi-keys` protected with Windows DPAPI).
  - Reads back and verifies decryption after every write (`SESSION_STORE_VERIFY_FAILED`) and fails closed (`StoreState = "SESSION_STORE_UNREADABLE"`) on decryption errors without silently overwriting existing secrets.
  - Persists non-secret host barrier deadlines separately in `barriers.v2` (`PersistedBarrierRecord`).

### 5.2 Hardened Document Transport (`RequestExecutor.FetchDocumentAsync`)

Implemented in `extensions/Shared/Access/EffectiveHeadersAndTransport.cs`, `RequestExecutor.FetchDocumentAsync` supersedes direct `HttpClient` / bare `SiteRequestGate.FetchHtmlAsync` usage for page and API fetches:

- **Policy & SSRF enforcement (`UrlPolicy`):** Resolves `SitePolicyRegistry.TryForUri(target)`. When a `SitePolicy` matches, `UrlPolicy.ValidateUri` enforces `requireHttps: true` and restricts destinations to `policy.PageHosts`. `UrlPolicy.CreateSafeHttpClientCore` disables auto-redirects/cookies/proxies and validates every DNS-resolved IP at connect time against private, loopback, link-local, CGNAT, and reserved ranges (`IsPrivateOrReservedIp`), while rejecting `localhost`, `.local`, `.internal`, `.ts.net`, and IP literals. Follows up to `MaxRedirects = 5` with loop and HTTPS-downgrade protection.
- **Session-bound headers & exact-URI cookies (`EffectiveHeaders.Apply` & `CookieSelector`):** Queries `KariDownloadsBridge.GetSessionHeadersForUriAsync(currentUri, operation, ct)` (`"session.headers.v2"`), which uses `CookieSelector.BuildHeader` to select only unpartitioned, unexpired, path- and domain-matching cookies for that exact HTTPS URI. Binds the session's `User-Agent` to its cookies (with `ThisvidClientUserAgent = "KariDownloads/1.0"` enforcement on `thisvid.com` when a desktop Chrome UA would be blocked).
- **Scoped HTML cache (`CacheIdentity.DocumentKey`):** Keys the 2-minute shared HTML cache in `KariDownloadsBridgeHub` by SHA-256 of URI, `ownerScope`, `sessionId`, `revision`, effective `User-Agent`, `Accept-Language`, and `parserVersion`, preventing cross-session cache bleed.
- **Bounded reads, timeouts & 1x transient retry:** Enforces a `25s` per-attempt header/body timeout (`DocumentRequestTimeout`), `2,000,000` char cap (`MaxDocumentChars`), binary `video/*`/`image/*`/`audio/*` rejection, and one automatic `400 ms` retry on timeouts or HTTP `5xx` (`AccessKind.TransientNetworkFailure`).
- **Barrier classification (`AccessClassifier.Classify`):** Detects `429` rate limits (`Retry-After` or 20-minute `DefaultRateLimitWindow`), Cloudflare (`cf-mitigated`, `cf_chl_opt`, challenge HTML), Sucuri (`IsSucuriChallengeRedirect` exempts legitimate `301`/`302`/`308` origin redirects carrying `X-Redirect-By` while blocking challenge redirects/interstitials), `401`/login walls, age-confirmation/consent overlays, identity age-verification walls, `thisvid.com` private video walls, and `justthegays.tv` playback lockdowns. Reports barriers via `KariDownloadsBridge.ReportBarrierAsync` and throws `AccessWire.ToCompatibleException(failure)`.

### 5.3 Registered Sites (`SitePolicyRegistry`)

`SitePolicyRegistry` (`extensions/Shared/Access/SitePolicyRegistry.cs`, paired with `KariDownloadsBridge.NormalizeSiteKey`) defines cookie allowlists, tracker denylists (`_ga*`, `_gid`, `_fbp`, etc.), Cloudflare clearance cookies (`cf_clearance`, `__cf_bm`, `_cfuvid`), `PageInterval`, and `MediaConcurrency` for all **15** active site keys:

| `SiteKey` | Page / Cookie Domains | Permitted Media Hosts | `PageInterval` | `MediaConcurrency` |
|---|---|---|---|---|
| `boyfriend.tv` | `boyfriend.tv`, `boyfriendtv.com` | `boyfriend.tv`, `boyfriendtv.com` | `2.5s` | `2` |
| `thisvid.com` | `thisvid.com` | `thisvid.com` | `350ms` | `4` |
| `x.com` | `x.com`, `twitter.com` | `video.twimg.com`, `pbs.twimg.com` | `350ms` | `2` |
| `justthegays.tv` | `justthegays.tv` | `justthegays.tv`, `gff.network`, `jtg.network` | `2.5s` | `2` |
| `justthegays.com` | `justthegays.com` | `justthegays.com` | `2.5s` | `2` |
| `gaysbeinggay.com` | `gaysbeinggay.com` | `gaysbeinggay.com`, `justthegays.plus`, `justthegays.live`, `justthegays.us`, `hr1alfri.xyz` | `2.5s` | `2` |
| `gay0day.com` | `gay0day.com` | `gay0day.com` | `350ms` | `2` |
| `gayfappy.com` | `gayfappy.com` | `gayfappy.com` | `350ms` | `2` |
| `gayporntube.com` | `gayporntube.com` | `gayporntube.com` | `350ms` | `6` |
| `xvideos.com` | `xvideos.com`, `xvideos2..5.com`, `xvideos.es`, `xvideos.red` | `xvideos.com`, `xvideos-cdn.com`, `cdn77.org`, `xnxx-cdn.com`, `red-cdn.com`, `gold-cdn.com`, `others-cdn.com` | `350ms` | `12` |
| `xhamster.com` | `xhamster.com`, `xhamster2..4.com`, `xhamster18..19.com`, `xhamster.desi`, `xh.video` | `xhamster.com`, `xhcdn.com` | `500ms` | `3` |
| `gayforfans.com` | `gayforfans.com` | `gayforfans.com`, `gff.network` | `400ms` | `3` |
| `icegaytube.tv` | `icegaytube.tv` | `icegaytube.tv` | `400ms` | `3` |
| `allboner.com` | `allboner.com` | `allboner.com`, `mjedge.net` | `500ms` | `2` |
| `tnaflix.com` | `tnaflix.com` (`player.tnaflix.com`) | `tnaflix.com` | `500ms` | `2` |

### 5.4 Non-Rate-Limit Barrier Clearing & `WakeWaitingSiteAsync`

When a fresh session is pushed (`/sessions`, `/sessions/v2`), imported (`/sessions/v2/import-netscape`), or validated (`/sessions/v2/{siteKey}/test`), `BatchSessionVaultService` and `BatchDownloaderExtension` coordinate immediate recovery without dropping real server cooldowns:

1. **Preserve active `RATE_LIMITED` deadlines:** In `BatchSessionVaultService.PushV2CoreAsync`, if the existing vault entry has an active `RATE_LIMITED` barrier (`BarrierRetryAt > now`), that deadline is preserved; otherwise `BarrierState` resets to `"READY"`.
2. **Invalidate caches & clear non-rate-limit gate blocks:** `PushV2CoreAsync` calls `KariDownloadsBridge.InvalidateSiteCachesAsync(policy.SiteKey)` (`"session.invalidate.v2"` in `KariDownloadsBridgeHub`), which increments `_siteRevisions`, clears `_htmlCache`, and clears `BlockedUntil` / `BlockReason` on matching host gates where `!kv.Value.IsRateLimit` (stale challenge, login, or age-gate blocks) while keeping `IsRateLimit` deadlines intact.
3. **Wake queued downloads & deferred repairs:** Endpoint handlers immediately invoke:
   - `BatchDownloadQueueService.WakeWaitingSiteAsync(siteKey, ct)`: Checks `_sessionVault.TryGetActiveBarrierAsync` and, provided the active barrier is not `RATE_LIMITED`, resets matching `Pending` + `WaitingForAccess` items back to `Stage = "Pending"` (`"Session updated — ready to retry"`).
   - `MetadataRepairQueue.WakeSiteAsync(siteKey, DateTimeOffset.UtcNow, ct)`: Transitions `WaitingForAccess` repair jobs whose `NotBefore` has elapsed back to `"Pending"`.
4. **Automatic cooldown clearing & timer wakeup:** Successful item completion in `RunQueueProcessorLoopAsync` calls `_sessionVault.ClearRateLimitBarrierAsync`, and `_wakeupTimer` (`WakeWaitingItemsAsync`) automatically restarts `WaitingForAccess` items once their `RetryAt` timestamp expires.

### 5.5 Core Component Summary

| Component | File | Role |
|---|---|---|
| `KariDownloadsBridge` / `KariDownloadsBridgeHub` | `extensions/Shared/KariDownloadsBridge.cs` | Cross-`AssemblyLoadContext` BCL delegate exchange over `IExtensionServiceExchange` for HTML cache (`2 min`), inline metadata (`10 min`), host gate leases, Protocol v2 sessions, and barrier reports |
| `RequestExecutor` / `UrlPolicy` / `AccessClassifier` | `extensions/Shared/Access/EffectiveHeadersAndTransport.cs` | Hardened HTTP transport with SSRF checks, exact-URI session injection, 25s timeouts, 1x transient retry, and barrier classification |
| `SitePolicyRegistry` / `CookieSelector` | `extensions/Shared/Access/SitePolicyRegistry.cs` | 15 site policies, tracker/clearance cookie rules, and exact-URI `Cookie` / Netscape export formatting |
| `SiteRequestGate` | `extensions/Shared/SiteRequestGate.cs` | Legacy/helper host-gate pacing wrapper (prefers `RequestExecutor.FetchDocumentAsync` for new code) |
| `BatchSessionVaultService` | `extensions/BatchDownloader/BatchSessionVaultService.cs` | Protocol v2 session vault (`/sessions/v2`, `/import-netscape`, `/{siteKey}/test`), barrier state, and bridge lookups |
| `ProtectedSessionStore` | `extensions/BatchDownloader/ProtectedSessionStore.cs` | DataProtection/DPAPI-encrypted `sessions.v2` persistence (`SESSION_STORE_UNREADABLE` fail-closed) and `barriers.v2` storage |
| `DedicatedDownloaderMatcher` / `HostPacer` | `extensions/BatchDownloader/DedicatedDownloaderMatcher.cs`, `HostPacer.cs` | Host-specific `IDownloaderProvider` short-circuiting and conditional `2.5s` match pacing |
| `BatchStagingService` / `SavedLinksService` | `extensions/BatchDownloader/BatchStagingService.cs`, `SavedLinksService.cs` | Persistent Paste & Stage workspace (`staging.v1`) and Save for Later manager (`saved-links.v1`) |
| `LoopbackCoveApiClient` / `MetadataRepairQueue` | `extensions/BatchDownloader/LoopbackCoveApiClient.cs`, `MetadataRepairQueue.cs` | Ephemeral loopback API calls (`/api/scrape-attempts`, `/apply`, `/api/metadata/generate`, `/preflight`) and `metadata-repairs.v2` deferral |
| Site consumers | `Allboner*`, `Boyfriendtv*`, `BoyfriendtvAuthHelper`, `Gay0day*`, `GayFappy*`, `Gayforfans*`, `Gayporntube*`, `GaysBeingGay*`, `GoldGay*`, `Icegaytube*`, `JustTheGays*`, `Thisvid*`, `Tnaflix*`, `XcomDownloader`, `Xhamster*`, `Xvideos*` | Consume `RequestExecutor` / `SiteRequestGate` / `KariDownloadsBridge`, populate inline metadata, and propagate barriers |

### 5.6 Backfill Existing Untitled Downloads

- Use `BatchScraper` in `__auto__` mode (`concurrency: 1`, `hydratePerformers: false`) or native `POST /api/scrape-attempts` -> `/apply` to repair historical untitled imports (such as pre-remediation `justthegays.tv` videos).
