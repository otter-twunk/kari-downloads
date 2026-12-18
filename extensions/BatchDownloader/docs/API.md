# Cove Batch URL Downloader API Surface Specification

> **Audience**: Native clients (e.g. iOS / Swift), Share Extensions, Shortcuts, CLI tools, browser helpers, and autonomous coding agents.  
> **Extension ID**: `karinauts.tools.batch-downloader`  
> **Extension Version**: `0.1.20`  
> **Base Path**: `/api/ext/batch-downloader`

---

## 1. Authentication, Permissions & CSRF

All routes require an authenticated Cove principal (Session Cookie or `Authorization: Bearer <cove_api_token>`). Cookie-authenticated mutations also enforce same-origin CSRF checks (`Origin` must match host or `chrome-extension://`; Bearer-authenticated clients bypass browser CSRF).

| Route Category | Required Cove Permission |
| :--- | :--- |
| Read & Inspect (`GET /info`, `POST /match`, `GET /queue`, `GET /queue/changes`, `GET /queue/{itemId}/thumbnail`, `GET /staging`, `GET /saved`, `GET /saved/{id}/thumbnail`, `GET /saved/export`, `GET /sessions`, `GET /sessions/v2`, `GET /access/capabilities`, `GET /metadata-repairs`) | `system.read` |
| Queue, Staging & Save-for-Later Mutations (`POST/PATCH/DELETE /queue*`, `PUT/DELETE /staging`, `POST /staging/items`, `POST/PATCH/DELETE /saved*`) | `jobs.run` |
| Session Vault Mutations (`POST/DELETE /sessions`, `POST/DELETE /sessions/v2*`) | `system.settings.write` |

Unauthorized calls return `401` (`{ "code": "AUTHENTICATION_REQUIRED" }`). Authenticated principals lacking the required permission return `403` (`{ "code": "PERMISSION_DENIED", "requiredPermission": "..." }`).

---

## 2. Route Summary (40 Routes)

| Method & Path | Permission | Notes |
| :--- | :--- | :--- |
| `GET /info` | `system.read` | Extension version, advertised `features`, `enums`, `capabilities`, and caller `permissions` booleans. |
| `POST /match` | `system.read` | Extracts & matches URLs against installed downloaders; canonicalizes X wrapper links (`vxtwitter`/`fxtwitter`/`fixupx` → `x.com`), sets `companionTarget: "x-archive"`, and runs Cove library preflight (`isDuplicate`, `duplicateReason`) per URL. |
| `GET /queue` | `system.read` | Queue state (including `generateOptions`). Optional `?status=`, `?since=<iso>`, `?mine=true`, `?page=`, `?pageSize=`. Sends weak `ETag` and returns `304 Not Modified` on matching `If-None-Match`. |
| `GET /queue/changes` | `system.read` | Incremental polling: `?since=<iso>&mine=true` returning counters, `retentionDays`, `oldestAvailableSince`, `resync`, and `changed[]` items updated after `since`, with `ETag` / `304`. Returns **`410 Gone`** with `{ "code": "CHANGES_WINDOW_EXPIRED", "resync": true, ... }` when `since` predates the retention floor. |
| `POST /queue` | `jobs.run` | Enqueue `rawText`, `urls`, or structured `items[]` with optional metadata/generation options. Supports **`dryRun: true`** (returns `200 OK` without mutating queue), **`Idempotency-Key`** header (24 h window), and typed `skipped[].code`. Records `addedBy`. |
| `PATCH /queue/{itemId}` | `jobs.run` | Edit a `Pending` queue item's `label`, `entity`, `qualityId` (or `clearQualityId`), `studioId` (`clearStudioId`), `groupId` (`clearGroupId`), `tagIds`, `performerIds`, `autoApplyMetadata`, or `allowDuplicates`. Returns `404` (`QUEUE_ITEM_NOT_FOUND`), `409` (`QUEUE_ITEM_NOT_PENDING`), or `400` (`INVALID_ENTITY`). |
| `GET /queue/{itemId}/thumbnail` | `system.read` | SSRF-safe server-proxied & cached thumbnail image for a queue item (`Cache-Control: private, max-age=3600`). Returns `404` (`QUEUE_ITEM_NOT_FOUND` or `THUMBNAIL_NOT_AVAILABLE`). |
| `POST /queue/reorder` | `jobs.run` | Reorder one or more queue items (`move-top`, `move-bottom`, `move-up`, `move-down`, `move-before`, `move-after`). Returns `400` (`INVALID_REORDER_ACTION`, `EMPTY_ITEM_IDS`, `MISSING_TARGET_ITEM_ID`) or `404` (`QUEUE_ITEM_NOT_FOUND` + `missingIds[]`) on bad input. |
| `POST /queue/generate-options` | `jobs.run` | Body = `BatchGenerateOptionsDto` (`{ thumbnails, previews, sprites, phashes, md5 }`). Persists post-download generation options immediately for the current and remaining downloads in the queue. |
| `POST /queue/pause` | `jobs.run` | Pauses queue; returns active item to `Pending`. |
| `POST /queue/resume` | `jobs.run` | Starts or resumes queue processing. |
| `POST /queue/finish-after-current` | `jobs.run` | Body `{ "enabled": true\|false }` (or omit to toggle). |
| `POST /queue/skip-current` | `jobs.run` | Skips currently running (or first pending) item. |
| `POST /queue/skip/{itemId}` | `jobs.run` | Skips specific item; returns `404` (`QUEUE_ITEM_NOT_FOUND`) for unknown ID. |
| `POST /queue/retry/{itemId}` | `jobs.run` | Retries specific `Failed`/`Skipped` item; returns `404` (`QUEUE_ITEM_NOT_FOUND`) for unknown ID. |
| `POST /queue/retry-failed` | `jobs.run` | Retries all `Failed`/`Skipped` items. |
| `DELETE /queue/{itemId}` | `jobs.run` | Removes item; returns `404` (`QUEUE_ITEM_NOT_FOUND`) for unknown ID. |
| `POST /queue/clear` | `jobs.run` | `?onlyFinished=true` (default) clears finished items; `false` clears all. Advances the `/queue/changes` retention floor. |
| `GET /staging` | `system.read` | Returns persistent Paste & Stage state including monotonic `revision` and `ETag` (`"staging-<revision>"`). Supports `If-None-Match` → `304`. |
| `PUT /staging` | `jobs.run` | Replaces persistent Paste & Stage state. Accepts `If-Match` (`"staging-<revision>"` or numeric revision) and returns **`412 Precondition Failed`** (`{ "code": "STAGING_REVISION_CONFLICT", "currentRevision": ..., "state": ... }`) on mismatch. |
| `POST /staging/items` | `jobs.run` | Server-side atomic append: `{ "urls"?: string[], "rawText"?: string, "sourceOrigin"?: string }`. Matches downloaders, checks Cove library duplicates, deduplicates against already staged items, increments `revision`, and returns `{ addedCount, alreadyStagedCount, invalidCount, added[], alreadyStaged[], invalid[], revision }`. Supports **`Idempotency-Key`**. |
| `DELETE /staging` | `jobs.run` | Clears persistent Paste & Stage state. Accepts optional `If-Match` (`412` on mismatch). |
| `GET /saved` | `system.read` | Filterable, sortable, paginated Save for Later list (`?q`, `?status`, `?support`, `?domain`, `?entityType`, `?tag`, `?priority`, **`?mine=true`**, `?sort`, `?dir`, `?page`, `?pageSize`) + domain/tag/status facets. |
| `POST /saved` | `jobs.run` | Save single or bulk links (supported, X companion, or unsupported). Optional `fetchMetadata` (default `true`, SSRF-safe). Maps free-text `tags` onto Cove `tagIds` automatically. Supports **`Idempotency-Key`**. Records `addedBy`. |
| `GET /saved/{id}/thumbnail` | `system.read` | SSRF-safe server-proxied & cached thumbnail image for a saved link (`Cache-Control: private, max-age=3600`). Returns `404` (`SAVED_LINK_NOT_FOUND` or `THUMBNAIL_NOT_AVAILABLE`). |
| `PATCH /saved/{id}` | `jobs.run` | Edit title, description, notes, `tags` (auto-mapped onto Cove `tagIds`), `entityType`, `priority`, `status`, or Cove pre-tags (`studioId`, `groupId`, `tagIds`, `performerIds`, `qualityId`). `404` if missing. |
| `DELETE /saved/{id}` | `jobs.run` | Permanently delete saved link (`404` if missing). |
| `POST /saved/bulk` | `jobs.run` | `{ "ids": [...], "action": "archive\|unarchive\|delete\|addTag\|removeTag\|setPriority", "value"?: "..." }`. `addTag` also resolves and merges the Cove tag ID into `tagIds`. |
| `POST /saved/enqueue` | `jobs.run` | Re-add saved items to queue (marks items `Queued`, increments `downloadCount`, skips unsupported/duplicate items with typed `skipped[].code`). |
| `POST /saved/recheck` | `jobs.run` | Re-check downloader, scraper, and companion support for `ids[]` or all non-archived unsupported items. |
| `GET /saved/export` | `system.read` | `?format=json` (default) or `?format=txt`. |
| `GET /access/capabilities` | `system.read` | Session/access v2 protocol capabilities and supported site keys. |
| `GET /sessions/v2` | `system.read` | Redacted v2 site session statuses (never raw cookies). |
| `POST /sessions/v2` | `system.settings.write` | Push encrypted v2 session (64 KiB cap → `413`). |
| `POST /sessions/v2/import-netscape` | `system.settings.write` | Import Netscape `cookies.txt` or Cookie-Editor JSON (80 KiB cap → `413`). |
| `POST /sessions/v2/{siteKey}/test` | `system.settings.write` | Controlled single-request probe to validate a stored session. |
| `DELETE /sessions/v2/{siteKey}` | `system.settings.write` | Delete v2 session (`204 No Content`, `404` `SESSION_NOT_FOUND` if missing). |
| `GET /sessions` | `system.read` | Legacy v1 redacted session list. |
| `POST /sessions` | `system.settings.write` | Legacy v1 session push (CSRF + permission protected). |
| `DELETE /sessions/{siteKey}` | `system.settings.write` | Legacy v1 session delete (`404` if missing). |
| `GET /metadata-repairs` | `system.read` | Lists pending/completed post-import metadata repair jobs. |

---

## 3. Advertised `GET /info` Features

`GET /info` advertises the following feature flags in `features[]`:
- `queue`, `queue-polling-etag`, `queue-changes`, `queue-changes-retention`, `queue-filtering`, `queue-retention`, `queue-reorder`, `queue-item-patch`
- `match-preflight`, `idempotency-keys`
- `staging-persistence`, `staging-revisions`, `staging-append`
- `saved-links`, `saved-mine-filter`, `unified-saved-tags`
- `thumbnail-proxy`, `typed-error-codes`
- `x-archive-companion`, `sessions-v2`, `metadata-repairs`

---

## 4. Key Contract Semantics

### 4.1 Progress, Bytes & ETA
- `BatchDownloadQueueItemDto.progress` is strictly **`0.0` to `100.0`** (rounded to 1 decimal place, clamped). Clients rendering `0..1` progress bars should divide by `100.0`.
- While an item is `Running`, the server also populates best-effort `bytesDownloaded` (`long?`), `bytesTotal` (`long?`), and `etaSeconds` (`double?`) parsed from downloader progress reports and transfer velocity. These fields are `null` when unavailable or once the item leaves `Running`.

### 4.2 Machine Codes on `skipped[]` (`POST /queue`, `POST /saved/enqueue`)
Every entry in `skipped[]` has the shape `{ "url": string, "reason": string, "code": string, "id"?: string }`, where `code` is one of:
- `INVALID_URL` — URL failed HTTP/HTTPS validation.
- `UNSUPPORTED` — No compatible downloader or companion matched the URL.
- `ALREADY_QUEUED` — Already `Pending` or `Running` in the download queue (when `allowDuplicates` is `false`).
- `DUPLICATE_IN_LIBRARY` — Already exists in Cove's media library according to preflight (when `allowDuplicates` is `false`).
- `MATCH_FAILED` — Downloader matching threw an error.

### 4.3 Typed `errorCode` on Queue Items
In addition to legacy `accessCode`, queue items in `Failed` or `WaitingForAccess` expose a normalized `errorCode`:
- `UNSUPPORTED` | `DUPLICATE` | `HTTP_4XX` | `HTTP_5XX` | `GEO_BLOCKED` | `REMOVED` | `ACCESS_REQUIRED` | `RATE_LIMITED` | `IMPORT_FAILED`

### 4.4 Idempotency Keys (`Idempotency-Key` Header)
- Supported on `POST /queue` (when `dryRun` is not `true`), `POST /saved`, and `POST /staging/items`.
- Window: **24 hours** (persisted across restarts, scoped per endpoint + authenticated actor).
- Concurrent duplicate requests with the same key are serialized; replays return the original `2xx` status code and JSON body with response header `Idempotency-Replayed: true`.
- `4xx`/`5xx` error responses are not cached so transient failures can be retried with the same key.

### 4.5 Staging Revisions & Optimistic Concurrency (`/staging` & `/staging/items`)
- `GET /staging` returns `revision` (monotonic integer) and sets `ETag: "staging-<revision>"`.
- `PUT /staging` and `DELETE /staging` accept `If-Match` (`"staging-<revision>"`, `W/"staging-<revision>"`, bare `"<revision>"`, or `*`). On mismatch, the server returns **`412 Precondition Failed`** with `{ "code": "STAGING_REVISION_CONFLICT", "currentRevision": <long>, "state": <BatchStagingStateDto> }` and the current `ETag` header.
- Quick-add clients (Share Sheet, Shortcuts) should use **`POST /staging/items`** rather than read-modify-writing `PUT /staging`.

### 4.6 `POST /queue` Request Fields & `POST /queue/generate-options`
`POST /queue` accepts `rawText`, `urls`, `items[]`, `entity`, `qualityId`, `studioId`, `groupId`, `tagIds`, `performerIds`, `autoApplyMetadata`, `allowDuplicates`, `autoStart`, **`dryRun`**, plus:
- `createMissingTags` (bool, default `true`)
- `createMissingPerformers` (bool, default `true`)
- `createMissingStudio` (bool, default `true`)
- `markOrganized` (bool, default `false`)
- `hydratePerformers` (bool, default `false`)
- `generate`: `BatchGenerateOptionsDto` (`{ thumbnails, previews, sprites, phashes, md5 }`)

`BatchDownloadQueueStateDto.generateOptions` reflects the currently active post-download generation options. Calling `POST /queue/generate-options` with a `BatchGenerateOptionsDto` body updates those options immediately for all remaining items in the live queue (and clears them if all flags are `false`).

> **Video-Only Post-Import Scraping**: `autoApplyMetadata` (Cove `/api/scrape-attempts` + `/apply`) currently runs for **`Video`** entities only. This is also advertised in `GET /info` under `capabilities.autoApplyMetadataEntities: ["Video"]`.

### 4.7 Queue Enums & X Companion (`x-archive`)
- `runnerStatus`: `"Idle"` | `"Running"` | `"Paused"` | `"WaitingForAccess"`
- `item.status`: `"Pending"` | `"Running"` | `"Completed"` | `"Skipped"` | `"Failed"`
- `item.stage`: `"Pending"` | `"WaitingForAccess"` | `"Downloading"` | `"Completed"` | `"ForwardedToCompanion"` | `"Failed"` | `"Skipped"`
- X / Twitter status URLs route to `x-archive` without creating placeholder Cove entities; successful handoffs transition the queue item to `status: "Completed"`, `stage: "ForwardedToCompanion"`, and any linked Save for Later item to `status: "Forwarded"` (with `companionBatchId`).

### 4.8 Queue Retention & `/queue/changes` Expiration
- Finished queue items (`Completed`, `Skipped`, `Failed`) are automatically pruned by age (`finishedQueueRetentionDays`, default `30`) and count cap (`maxFinishedQueueItems`, default `500`). `Pending` and `Running` items are never pruned.
- `GET /queue/changes?since=<iso>` compares `since` against `oldestAvailableSince = max(now - retentionDays, lastPruneOrClearFloor)`:
  - When `since` is within the window, returns `200 OK` with `resync: false`, `retentionDays`, `oldestAvailableSince`, and `changed[]`.
  - When `since` predates `oldestAvailableSince`, returns **`410 Gone`** with `{ "code": "CHANGES_WINDOW_EXPIRED", "resync": true, "oldestAvailableSince": "<iso>", "retentionDays": 30 }`. Background refresh tasks should fall back to a full `GET /queue` fetch on `410`.

### 4.9 Unified Tag Model on Saved Links
- When `tags` (free-text tag names) are supplied on `POST /saved`, `PATCH /saved/{id}`, or `POST /saved/bulk` (`addTag`), the server resolves or creates matching Cove library tags via `ITagRepository.FindOrCreateByNamesAsync` and merges their IDs into `tagIds`.
- `tagIds` (`int[]`) are carried directly into `POST /queue` when saved links are enqueued.
