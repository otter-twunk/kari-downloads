# Cove Batch URL Downloader API Surface Specification

> **Audience**: Native clients (e.g. iOS / Swift), Shortcuts, CLI tools, browser helpers, and autonomous coding agents.  
> **Extension ID**: `karinauts.tools.batch-downloader`  
> **Extension Version**: `0.1.15`  
> **Base Path**: `/api/ext/batch-downloader`

---

## 1. Authentication, Permissions & CSRF

All routes require an authenticated Cove principal (Session Cookie or `Authorization: Bearer <cove_api_token>`). Cookie-authenticated mutations also enforce same-origin CSRF checks (`Origin` must match host or `chrome-extension://`; Bearer-authenticated clients bypass browser CSRF).

| Route Category | Required Cove Permission |
| :--- | :--- |
| Read & Inspect (`GET /info`, `POST /match`, `GET /queue`, `GET /queue/changes`, `GET /saved`, `GET /saved/export`, `GET /sessions`, `GET /sessions/v2`, `GET /access/capabilities`, `GET /metadata-repairs`) | `system.read` |
| Queue & Save-for-Later Mutations (`POST /queue*`, `DELETE /queue/{itemId}`, `POST/PATCH/DELETE /saved*`) | `jobs.run` |
| Session Vault Mutations (`POST/DELETE /sessions`, `POST/DELETE /sessions/v2*`) | `system.settings.write` |

Unauthorized calls return `401` (`{ "code": "AUTHENTICATION_REQUIRED" }`). Authenticated principals lacking the required permission return `403` (`{ "code": "PERMISSION_DENIED", "requiredPermission": "..." }`).

---

## 2. Route Summary (32 Routes)

| Method & Path | Permission | Notes |
| :--- | :--- | :--- |
| `GET /info` | `system.read` | Extension version, advertised `features`, `enums` (incl. `WaitingForAccess`, `ForwardedToCompanion`), `capabilities`, and caller `permissions` booleans. |
| `POST /match` | `system.read` | Extracts & matches URLs against installed downloaders; canonicalizes X wrapper links (`vxtwitter`/`fxtwitter`/`fixupx` → `x.com`) and sets `companionTarget: "x-archive"`. |
| `GET /queue` | `system.read` | Queue state. Optional `?status=`, `?since=<iso>`, `?mine=true`, `?page=`, `?pageSize=`. Sends weak `ETag` and returns `304 Not Modified` on matching `If-None-Match`. |
| `GET /queue/changes` | `system.read` | Incremental polling: `?since=<iso>&mine=true` returning counters + `changed[]` items updated after `since`, with `ETag` / `304`. |
| `POST /queue` | `jobs.run` | Enqueue `rawText`, `urls`, or structured `items[]` with optional metadata/generation options. Records `addedBy`. |
| `POST /queue/pause` | `jobs.run` | Pauses queue; returns active item to `Pending`. |
| `POST /queue/resume` | `jobs.run` | Starts or resumes queue processing. |
| `POST /queue/finish-after-current` | `jobs.run` | Body `{ "enabled": true\|false }` (or omit to toggle). |
| `POST /queue/skip-current` | `jobs.run` | Skips currently running (or first pending) item. |
| `POST /queue/skip/{itemId}` | `jobs.run` | Skips specific item; returns `404` (`QUEUE_ITEM_NOT_FOUND`) for unknown ID. |
| `POST /queue/retry/{itemId}` | `jobs.run` | Retries specific `Failed`/`Skipped` item; returns `404` (`QUEUE_ITEM_NOT_FOUND`) for unknown ID. |
| `POST /queue/retry-failed` | `jobs.run` | Retries all `Failed`/`Skipped` items. |
| `DELETE /queue/{itemId}` | `jobs.run` | Removes item; returns `404` (`QUEUE_ITEM_NOT_FOUND`) for unknown ID. |
| `POST /queue/clear` | `jobs.run` | `?onlyFinished=true` (default) clears finished items; `false` clears all. |
| `GET /saved` | `system.read` | Filterable, sortable, paginated Save for Later list (`?q`, `?status`, `?support`, `?domain`, `?entityType`, `?tag`, `?priority`, `?sort`, `?dir`, `?page`, `?pageSize`) + domain/tag/status facets. |
| `POST /saved` | `jobs.run` | Save single or bulk links (supported, X companion, or unsupported). Optional `fetchMetadata` (default `true`, SSRF-safe with redirect/connect IP validation). Records `addedBy`. |
| `PATCH /saved/{id}` | `jobs.run` | Edit title, description, notes, custom `tags`, `entityType`, `priority`, `status`, or Cove pre-tags (`studioId`, `groupId`, `tagIds`, `performerIds`, `qualityId`). `404` if missing. |
| `DELETE /saved/{id}` | `jobs.run` | Permanently delete saved link (`404` if missing). |
| `POST /saved/bulk` | `jobs.run` | `{ "ids": [...], "action": "archive\|unarchive\|delete\|addTag\|removeTag\|setPriority", "value"?: "..." }`. |
| `POST /saved/enqueue` | `jobs.run` | Re-add saved items to queue (marks items `Queued`, increments `downloadCount`, skips unsupported items cleanly). |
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

## 3. Key Contract Semantics

### 3.1 Progress Scale
- `BatchDownloadQueueItemDto.progress` is strictly **`0.0` to `100.0`** (rounded to 1 decimal place, clamped). Clients rendering `0..1` progress bars should divide by `100.0`.

### 3.2 `POST /queue` Request Fields
In addition to `rawText`, `urls`, `items[]`, `entity`, `qualityId`, `studioId`, `groupId`, `tagIds`, `performerIds`, `autoApplyMetadata`, `allowDuplicates`, `autoStart`:
- `createMissingTags` (bool, default `true`)
- `createMissingPerformers` (bool, default `true`)
- `createMissingStudio` (bool, default `true`)
- `markOrganized` (bool, default `false`)
- `hydratePerformers` (bool, default `false`)
- `generate`: `{ thumbnails, previews, sprites, phashes, md5 }` (triggers Cove `/api/metadata/generate` after queue completion)

> **Video-Only Post-Import Scraping**: `autoApplyMetadata` (Cove `/api/scrape-attempts` + `/apply`) currently runs for **`Video`** entities only. This is also advertised in `GET /info` under `capabilities.autoApplyMetadataEntities: ["Video"]`.

### 3.3 Queue Enums & X Companion (`x-archive`)
- `runnerStatus`: `"Idle"` | `"Running"` | `"Paused"` | `"WaitingForAccess"`
- `item.status`: `"Pending"` | `"Running"` | `"Completed"` | `"Skipped"` | `"Failed"`
- `item.stage`: `"Pending"` | `"WaitingForAccess"` | `"Downloading"` | `"Completed"` | `"ForwardedToCompanion"` | `"Failed"` | `"Skipped"`
- X / Twitter status URLs route to `x-archive` without creating placeholder Cove entities; successful handoffs transition the queue item to `status: "Completed"`, `stage: "ForwardedToCompanion"`, and any linked Save for Later item to `status: "Forwarded"` (with `companionBatchId`).

### 3.4 Queue Retention
- Finished queue items (`Completed`, `Skipped`, `Failed`) are automatically pruned by age (`finishedQueueRetentionDays`, default `30`) and count cap (`maxFinishedQueueItems`, default `500`). `Pending` and `Running` items are never pruned.

### 3.5 Saved Link Tags vs. Cove `tagIds`
- `SavedLinkItemDto.tags` (`string[]`): Free-text triage/organization labels scoped to the Save for Later UI (e.g. `"watch-later"`, `"needs-downloader"`). They are **not** automatically created as Cove library tags.
- `SavedLinkItemDto.tagIds` (`int[]`): Existing Cove library tag IDs pre-selected for the item and carried over directly into `POST /queue` when the item is enqueued.
