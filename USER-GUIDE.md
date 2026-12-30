# Cove Downloaders, Scrapers & Batch Tools — User Guide

This guide covers day-to-day usage, initial setup, ongoing maintenance, and per-site configuration for Cove's custom extension suite (`kari-downloads`) and browser companion (`cove-downloader-helper`).

---

## 1. End-to-End Architecture Overview

```mermaid
flowchart TD
  subgraph Capture["1. URL Capture & Session Vault v2"]
    Browser["Browser + cove-downloader-helper"]
    Paste["Paste text/URLs in Paste & Stage"]
    CookieImport["Netscape cookies.txt / Cookie-Editor JSON"]
    Vault["Protocol v2 Session Vault (encrypted store + /test probe)"]
  end

  subgraph Ingest["2. Routing, Download & Companion Intake"]
    Native["Cove Native Downloads (single or /download-batch)"]
    Stage["BatchDownloader: Paste & Stage (auto-synced)"]
    Saved["BatchDownloader: Save for Later (tags, notes, re-check)"]
    Queue["BatchDownloader: Persistent Queue (multi-select & reorder)"]
    XArchive["x-archive Companion (127.0.0.1:8099/api/intake/batches)"]
    DL["Matched Site Downloader + MediaFinalizer (faststart MP4 / AAC)"]
    Import["Cove Library Import (file + source URL)"]
  end

  subgraph Metadata["3. Metadata, Scraping & Library Maintenance"]
    AutoMeta["Auto-Apply Metadata (URL Scraper -> 2-min HTML cache -> InlineVideoMetadata)"]
    BatchScrape["Batch Video Scraper (bulk backfill / blend rules)"]
    Generate["Post-Download Generation (thumbnails, previews, sprites, hashes)"]
    Stats["Playback Stats Maintainer (idle session finalization & affinity backfill)"]
  end

  Browser -- "Send / Pool" --> Native
  Browser -- "Push Site session (v2)" --> Vault
  CookieImport -- "import-netscape" --> Vault
  Vault -- "Cookies + UA + wake signal" --> Queue
  Vault -- "Cookies + UA" --> DL

  Paste --> Stage
  Stage -- "Queue & Start / Append" --> Queue
  Stage -- "Save unsupported or later" --> Saved
  Saved -- "Re-check / Send to Queue" --> Queue
  Queue -- "Bookmark" --> Saved

  Native --> DL
  Queue -- "X / Twitter (default forwardToXArchive)" --> XArchive
  Queue -- "All other sites (or X local yt-dlp)" --> DL
  Saved -- "Enqueue X / Twitter" --> XArchive

  DL --> Import
  Import --> AutoMeta
  AutoMeta --> Generate
  Import -.-> BatchScrape
  Import -.-> Stats
```

### Choosing the Right Tool

| Goal | Best Tool | Why |
|---|---|---|
| Quick 1-click download from Chrome | **Cove Downloader Helper** (`Alt+Shift+C`, floating/site-styled button, or side panel) | Sends directly to Cove's native `/download` or `/download-batch` with duplicate protection and live progress |
| Collect links across tabs and send together | **Cove Downloader Helper — Pool tab** | Persists across browser restarts, de-duplicates URLs, exports `.txt`, or sends as one batch job |
| Stage, organize, bookmark, or run resilient multi-site queues | **Batch URL Downloader** (`karinauts.tools.batch-downloader` — **Paste & Download**) | 3-tab workspace (**Paste & Stage**, **Queue**, **Save for Later**), server-synced staging, multi-select reordering, x-archive forwarding, Session Vault v2, and automatic barrier pause/wake |
| Backfill or refresh metadata on existing library videos | **Batch Video Scraper** (`karinauts.tools.batch-scraper`) | Auto-routes mixed batches by URL (`__auto__`), blends fields safely (`If Empty`, `Overwrite`, `Merge`, `Skip`), and supports Pause/Skip/Drain |
| Keep playback counts accurate | **Playback Stats Maintainer** (`karinauts.tools.playback-stats-maintainer`) | Finalizes idle playback sessions and maintains/reconciles `ViewCount` and `CompleteCount` in `user_entity_affinities` |
| Keep all extensions up to date | **Extension Updater** (`karinauts.tools.extension-updater`) or host scripts | Compares installed versions against Gitea/GitHub/local caches and updates in-app (updating itself last) |

---

## 2. Initial Setup

### 2.1 Core Host Prerequisites

1. **Cove Server (`v1.9.0+`):** Running natively on Windows (`http://127.0.0.1:5073`, remote access over Tailscale `svc:cove`). Individual extensions declare `minCoveVersion` floors between `1.6.0` and `1.8.0`, while the suite targets the `v1.9.0+` host baseline.
2. **FFmpeg & FFprobe (recommended for all video downloaders):**
   - All video downloaders run downloads through `MediaFinalizer` (`MEDIA-OUTPUT-SPEC v1.1`) to deliver **lossless faststart MP4** (`+faststart`, `hvc1` for HEVC, standard AAC-LC audio, no `attached_pic` cover streams) for instant seeking and Apple/WebView playback.
   - Leave each downloader's `ffmpegPath` setting blank to automatically use **Cove's bundled FFmpeg** (falling back to `ffmpeg` on system `PATH`). Only set `ffmpegPath` to override with a specific executable path (with `ffprobe` next to it).
   - Remuxing is strictly lossless for video (never re-encodes video) and **never fails a download** if FFmpeg is missing or a file cannot be remuxed.
3. **`x-archive` Companion or `yt-dlp` (for X / Twitter Downloader):**
   - By default, **X / Twitter Downloader** has `forwardToXArchive` enabled (`true`), forwarding X/Twitter status URLs to the loopback `x-archive` service (`http://127.0.0.1:8099/api/intake/batches`). No `yt-dlp` binary is needed in this mode.
   - **`yt-dlp` is only required when `forwardToXArchive` is disabled (`false`)** for legacy local MP4 downloads. If you disable forwarding, install `yt-dlp` on `PATH`, under `<COVE_HOME>\tools` / `<COVE_HOME>\yt-dlp`, or set `ytDlpPath` (executable path only, no shell arguments).

### 2.2 Installing & Updating Extensions in Cove

You have three supported installation paths:

- **In-app Extension Updater (easiest):** Open **Extension Updater** in Cove's sidebar → click **Check All** → install or update extensions from your configured Manifest JSON Feed (`latest-manifest.json`), Gitea/GitHub Repo Release, Local Extension Packages Cache, or Static ZIP URL.
- **Host Automated Updater (recommended for scheduled maintenance):** Runs `Sync-ExtensionPackages.ps1` (authenticated via `gt` CLI) and `Update-CoveExtensions.ps1 -Apply` from `C:\Users\harls\Server\cove-stack\scripts\` to sync packages, verify SHA256 hashes, and upload `.zip` archives to `127.0.0.1:5073`.
  > [!NOTE]
  > `Sync-ExtensionPackages.ps1` and `Update-CoveExtensions.ps1` live in `C:\Users\harls\Server\cove-stack\scripts\` — they are not inside the `kari-downloads` repository.
- **Manual File Upload:** **Settings › Extensions › Install from File** and upload an extension `.zip` archive.

To see the exact installed or available version of any extension, check **Extension Updater** in Cove or inspect `extensions/catalog.json` and each extension's `extension.json` in `kari-downloads`.

### 2.3 Setting Up `cove-downloader-helper` (Chrome Extension)

1. Install from the Chrome Web Store or load the unpacked `dist/` build in `chrome://extensions` (Developer mode).
2. Click the toolbar icon to open the side panel → go to **Settings**:
   - **Cove URL:** Defaults to `http://localhost:5073` (or enter your Tailscale HTTPS URL for remote devices).
   - **API Token:** Create one in Cove under **Settings › API Tokens** and paste it in if Cove authentication is enabled.
   - Click **Save**, then **Test connection** to verify Cove responds and lists installed downloaders.
   - Choose your **Preferred quality** (Best, 4K, 1440p, or 1080p) and toggle **Site-styled download buttons** or **Floating button** (`Supported sites` recommended).
3. Approve Chrome's optional host permission prompt when first connecting to Cove or enabling buttons.

> [!NOTE]
> The browser extension does **not** request `cookies` permission on install. Cookie access is declared in `optional_permissions` and is only requested when you explicitly click **Push \<Site\> session** in the Download panel on a supported HTTPS site.

---

## 3. Core Workflows

### 3.1 Single Downloads (Native Cove & Browser Helper)

- **From Cove:** Open Cove's Downloads intake, paste a URL, review the matched downloader/quality, and enable **Auto-apply metadata** (and optional follow-ups like `generate`).
- **From Chrome:**
  - Click the **Site-styled Download button** or **Floating Cove button**, press `Alt+Shift+C`, or right-click any page/link → **Send page/link to Cove**.
  - Enable **Confirm before sending** in helper Settings if you want the side panel to open for quality/downloader selection before queuing.
  - On pages with multiple embedded videos, open the **Download** tab in the side panel to select individual clips and send them as a single batch job.
  - Duplicate protection runs across busy button lock, session reservation, active Cove job scan, and Cove library duplicate check (`409` / preflight).

### 3.2 Batch URL Downloader (`BatchDownloader`)

Open **Paste & Download** (`BatchDownloader`) from Cove's sidebar. It provides a 3-tab workspace: **Paste & Stage**, **Queue**, and **Save for Later**, plus a persistent **Site Sessions** bar at the top.

#### Tab 1: Paste & Stage (Persistent Sync)
1. **Paste URLs or free text:** Paste links, chat snippets, or markdown into **Add URLs to Stage** and click **Stage URLs** (or **Stage & Inspect**). URLs are automatically extracted, de-duplicated, and cleaned of trailing punctuation.
   - Your staged list, pasted text, entity defaults, `Auto-apply metadata`, `Allow duplicate downloads`, and **Post-Download Generation** checkboxes persist automatically in `localStorage` and sync to the Cove server (`/api/ext/batch-downloader/staging`), surviving page reloads and server restarts.
2. **Pre-tag & configure post-download generation:**
   - Select an initial **Studio**, **Group / Series**, **Entity Type** (`Auto-detect`, `Video`, `Gallery`, `Image`, `Audio`), **Tags**, or **Performers**.
   - Keep **Auto-apply metadata** enabled: after each `Video` imports, `BatchDownloader` runs any matching Cove URL scraper (reusing the 2-minute shared HTML cache with zero extra site requests) while preserving your pre-selected `StudioId`. Sites without a URL scraper (such as X / Twitter in local mode) fall back to `InlineVideoMetadata` via `KariDownloadsBridge`.
   - Configure **Post-Download Generation** (**Generate covers & thumbnails**, **Generate video previews**, **Generate scrub sprites**, **Compute perceptual hashes**, **Compute MD5 checksums**). These choices persist across sessions, and you can click **Apply to Active Queue** at any time to apply changes to the current/remaining queue immediately.
3. **Inspect, filter & act:**
   - Click **Inspect Staged** to match downloaders, check library duplicates, preview quality options, and detect `x-archive` companion routes. Use **Stop / Reset** if an inspection stalls, or **Retry Pending / Failed** for unfinished items.
   - When more than 5 URLs are staged, filter by **All**, **Matched**, **x-archive**, **Unsupported**, or **In Library**, or search by keyword.
   - Use row checkboxes and the bulk action bar to **Queue & Start**, **Queue Paused**, **Inspect Selected**, **Save for Later**, or **Remove** selected URLs — or click **Save Unsupported** / **Save All for Later** in the header.
   - Click **Queue & Start** (or **Append to Queue** while running/paused) or **Add (Paused)** to send staged items to the queue. Unaccepted/skipped items stay in **Paste & Stage** so links are never silently lost.

#### Tab 2: Queue (Multi-Select & Reordering)
- **Live queue controls:** Use **Pause**, **Resume Queue** / **Start Queue**, **Finish After Current** (drains the active download and pauses before the next), **Skip Current** / per-item **Skip**, **Retry Failed / Skipped**, **Clear Finished**, or **Clear All**.
- **Filter & search:** Switch between **All**, **Active / Pending**, **Forwarded** (`x-archive`), **Completed**, and **Failed / Skipped**, or filter by keyword.
- **Multi-select & dynamic reordering:**
  - Drag rows by their grip handle (`⋮⋮`) to reorder a single item or all checked items at once.
  - Select multiple rows with checkboxes to use the bulk action bar: **Top / Up / Down / Bottom** reordering, **Retry Selected**, **Skip Selected**, **Save for Later**, or **Remove**.
- While browsing **Paste & Stage** or **Save for Later**, a **live queue pill** in the header shows progress and lets you pause/resume or jump straight to **Queue**.

#### Tab 3: Save for Later (Bookmarks & Re-checking)
Use **Save for Later** as a persistent inbox for supported links, `x-archive` links, or unsupported sites waiting for future downloader support:
- **Add links:** Paste one or more URLs directly in **Save Links for Later** (optionally toggling **Attempt page metadata** and adding comma-separated custom tags or notes), or send items from **Paste & Stage** / **Queue**.
- **Filter, sort & edit:** Filter by status (**Active**, **Saved**, **Queued**, **Forwarded**, **Downloaded**, **Archived**, **All**), support status (**Downloadable**, **x-archive Companion**, **Needs Downloader**, **Has Scraper**, **No Scraper**), domain, entity type, or tag; sort by added date, updated date, priority, title, or domain; and edit titles, notes, tags, priority, entity type, or status inline.
- **Re-check & enqueue:** After installing or updating extensions, click **Re-check Unsupported** (or select items and click **Re-check**) to detect newly supported downloaders/scrapers, then click **Send to Queue** on individual or selected links.
- **Bulk actions & export:** Select rows to **Send to Queue**, **Re-check**, add tags (`+ Tag`), **Archive / Restore**, or **Delete**, or export your list via **Export JSON** / **Export URLs**.

### 3.3 Scoped Site Sessions (Protocol v2 Session Vault)

When a site requires login, age verification, or a Cloudflare/Sucuri clearance cookie, use the **Protocol v2 Session Vault** (`sessions/v2`) built into `BatchDownloader`. Sessions are encrypted at rest and never expose raw cookie values in status APIs or the UI.

#### Option A: Browser Push (Recommended)
1. Open the site normally in Chrome, sign in, and solve any CAPTCHA or Cloudflare/Sucuri challenge yourself.
2. Open the **Cove Downloader Helper** side panel → **Download** tab.
3. Click **Push \<Site\> session** and approve Chrome's one-time optional `cookies` + site-origin prompt.
4. The helper sends allowlisted functional/session/consent/Cloudflare cookies (with domain, path, `HostOnly`, `Secure`, `HttpOnly`, and expiry metadata — never analytics/tracker cookies) plus your exact browser `User-Agent` to `POST /api/ext/batch-downloader/sessions/v2`.

#### Option B: Netscape `cookies.txt` or Cookie-Editor JSON Import
1. In Cove's **Batch Downloader**, click **Import cookies.txt** in the **Site Sessions** strip (`POST /api/ext/batch-downloader/sessions/v2/import-netscape`).
2. Choose **Site** (`Auto-detect all supported sites` or a specific `siteKey`), set **Retain** (`24 hours`, `7 days` default, `14 days`, or `30 days`), and optionally adjust the **Browser User-Agent**.
3. Click **Load .txt file** or paste either a **Netscape `cookies.txt`** export (including `#HttpOnly_` lines) or a **Cookie-Editor JSON** array, then click **Import to Vault**. Expired and tracker cookies are stripped automatically.

#### Testing, Scoping & Automatic Queue Wake

```mermaid
stateDiagram-v2
  [*] --> Running: "Queue & Start / Resume"
  Running --> WaitingForAccess: "Cloudflare / Sucuri / Login / Age barrier"
  Running --> CooldownWait: "HTTP 429 RateLimited (Retry-After / 20m)"
  CooldownWait: "WaitingForAccess (RATE_LIMITED deadline active)"

  WaitingForAccess --> Testing: "Push v2 session or Import cookies + optional Test probe"
  Testing --> Running: "Session valid or refreshed -> auto-wake to Pending"
  Testing --> WaitingForAccess: "Probe reports REQUIRES_USER (solve in browser)"

  CooldownWait --> CooldownWait: "Push/Import session preserves RetryAt deadline"
  CooldownWait --> Running: "Cooldown expires -> auto-resume Pending"
```

- **Session status & Test probe:** Each site badge in **Site Sessions** shows usable cookie count and verification state (`Unverified`, `Validated`, or an active barrier such as `CHALLENGE_REQUIRED`, `LOGIN_REQUIRED`, or `RATE_LIMITED`). Click **Test** (`POST /api/ext/batch-downloader/sessions/v2/{siteKey}/test`) to run one controlled verification request, or **×** (`DELETE /api/ext/batch-downloader/sessions/v2/{siteKey}`) to remove the session.
- **BoyfriendTV domain scoping (`boyfriend.tv` vs `boyfriendtv.com`):** Although both domains share the `boyfriend.tv` site key, `boyfriendtv.com` sits behind a stricter Cloudflare challenge (`BOYFRIENDTV_COM_CHALLENGE`). Sign in on `https://www.boyfriend.tv` and push/import cookies from `boyfriend.tv` rather than `boyfriendtv.com`.
- **Automatic queue wake vs `429` cooldowns:** Pushing or importing a v2 session (or passing a **Test** probe) clears stale caches and **automatically wakes** `WaitingForAccess` items back to `Pending` when the block was an access/challenge/login/age barrier. If the site is in an active **`RATE_LIMITED`** (HTTP `429`) cooldown, pushing cookies **preserves the `RetryAt` deadline** so you don't accidentally reset the site's firewall timer.

### 3.4 Generic Scrapers & Batch Video Scraper (`BatchScraper`)

- **Single video or performer:** Use Cove's native **Scrape** button on a Video or Performer page. When a video has a stored source URL, Cove automatically matches the corresponding URL scraper.
- **Bulk scraping / backfill (`BatchScraper`):**
  1. On Cove's **Videos** page, select multiple videos and click **Scrape All** in the bulk action bar.
  2. Choose **Auto-Match by Video URL (`__auto__`)** to automatically route mixed-site selections to the scraper with the longest matching URL/site pattern, and optionally pick a **Fallback Scraper** (for videos with no matching URL).
  3. Configure **Metadata Blend Strategies** per field:

| Strategy | Fields | Behavior |
|---|---|---|
| **If Empty / If Missing** *(safest for backfills)* | Title, Date, Details, Code, Director, Cover | Only fills blank fields; treats raw filenames as empty titles |
| **Overwrite / Replace** | Scalar fields, Cover, Studio, Performers, Tags | Replaces existing values with newly scraped data |
| **Merge** | Performers, Tags, URLs | Appends newly scraped entries without deleting existing ones |
| **Skip** | Any field | Leaves the field completely untouched |

  4. Click **Start Scrape Queue**. You can minimize the modal into a floating status pill, browse Cove, add more videos to the queue, or use **Pause**, **Skip**, and **Finish After Current**.

> [!TIP]
> For backfilling untitled or partially scraped videos without losing manual tags or studios, set **Title / Date / Details / Cover** to `If Empty / If Missing`, **Performers / Tags / URLs** to `Merge`, and **Studio** to `Skip` (or `Replace` only if studio is currently missing).

### 3.5 Playback Stats Maintainer (`PlaybackStatsMaintainer`)

`PlaybackStatsMaintainer` runs automatically in the background (and registers manual tasks in Cove's task list) to finalize idle `Active`/`Paused` playback sessions past the idle timeout and keep `ViewCount` and `CompleteCount` in `user_entity_affinities` accurate:
- **Playback Stats: Finalize Stale Sessions & Backfill** — closes stale playback sessions and increments affinity counts.
- **Playback Stats: Reconcile Affinity Counts** — reconciles `user_entity_affinities` counts against finalized `playback_sessions` without lowering existing counts.

---

## 4. Maintenance & Troubleshooting

### 4.1 Routine Maintenance

| Task | How to Perform | Cadence |
|---|---|---|
| **Update Cove extensions (in-app)** | Open **Extension Updater → Check All → Update All** in Cove | After new releases |
| **Sync & update via host scripts** | Run `C:\Users\harls\Server\cove-stack\scripts\Sync-ExtensionPackages.ps1` and `C:\Users\harls\Server\cove-stack\scripts\Update-CoveExtensions.ps1 -Apply` on the host | After new releases or via scheduled task |
| **Check for outdated extensions (dry run)** | Run `C:\Users\harls\Server\cove-stack\scripts\Update-CoveExtensions.ps1 -CheckOnly` | Anytime |
| **Verify `x-archive` or update `yt-dlp`** | Ensure `x-archive` is running on `http://127.0.0.1:8099` (default forwarding), or update `yt-dlp` (`yt-dlp -U`) if using legacy local X/Twitter mode | Whenever X / Twitter ingestion breaks |
| **Rotate / clear stale Site Sessions** | Click **Test** or **×** in BatchDownloader's **Site Sessions** bar, re-click **Push \<Site\> session** in Chrome, or re-import `cookies.txt` | When a site logs you out or `cf_clearance` expires |
| **Keep `cove-downloader-helper` synced** | Export/import settings JSON in the helper's **Settings** tab when setting up a new machine (Chrome Sync also keeps settings synced) | On new machines |

### 4.2 Common Issues & Fixes

- **Queue auto-paused in `WaitingForAccess` (`CHALLENGE_REQUIRED`, `LOGIN_REQUIRED`, `RATE_LIMITED`):**
  - **If `RATE_LIMITED` (`429`):** Do **not** spam Retry immediately. Wait for the `RetryAt` cooldown (commonly 20 minutes or the server's `Retry-After` header) — extra requests during a block reset the site's firewall timer. Pushing cookies during an active `429` preserves the cooldown deadline and will resume once it expires.
  - **If `CHALLENGE_REQUIRED` / `LOGIN_REQUIRED` / age gate:** Pass the challenge or sign in via Chrome, click **Push \<Site\> session** (or import `cookies.txt`), and optionally click **Test** in **Site Sessions**. `BatchDownloader` automatically wakes `WaitingForAccess` items on that site back to `Pending`.
- **X / Twitter download says `x-archive` rejected forwarding:**
  - Verify the `x-archive` companion service is running on `http://127.0.0.1:8099` (or your configured loopback `xArchiveUrl`) and that `xArchiveToken` (or `X_ARCHIVE_ADMIN_TOKEN` / `COVE_LIBRARIAN_X_ARCHIVE_TOKEN`) is valid if auth is enabled. To download MP4s locally inside Cove instead, disable `forwardToXArchive` in **X / Twitter Downloader** settings and ensure `yt-dlp` is installed.
- **Video plays without scrubbing or fails on Apple devices:**
  - Confirm FFmpeg is available (leave `ffmpegPath` blank so `FfmpegLocator` finds Cove's bundled FFmpeg). `MediaFinalizer` (`MEDIA-OUTPUT-SPEC v1.1`) automatically moves the MP4 `moov` atom to the front (`+faststart`), tags HEVC as `hvc1`, normalizes non-standard audio to AAC-LC, and drops `attached_pic` cover streams.
- **Downloaded video has blank title/studio after BatchDownloader:**
  - Ensure **Auto-apply metadata** is checked in **Paste & Stage** and that the site's matching **Scraper** extension is installed and enabled. For already-imported untitled videos, run **Batch Video Scraper** with `Auto-Match by Video URL` and `If Empty`.
- **Browser helper cannot reach Cove:**
  - Check **Settings → Test connection** in the side panel, confirm Cove is running on `127.0.0.1:5073` (or your Tailscale URL), and confirm Chrome host permission is granted for that origin.

---

## 5. Supported Sites: Quick Comparison & Per-Site Setup

All 16 active sites below have dedicated Cove extensions in `extensions/catalog.json`, faststart MP4 finalization via `MediaFinalizer` (`ffmpegPath` optional, defaults to Cove's bundled FFmpeg), and zero-HTTP URL matching during staging. Check **Extension Updater** in Cove or `extensions/catalog.json` for current installed/release version numbers.

### Quick Comparison Matrix (All 16 Supported Sites)

| Site | Entities | Auth / Challenge Model | Transport / Notes |
|---|---|---|---|
| **BoyfriendTV** (`boyfriend.tv` / `boyfriendtv.com`) | Video, Performer | Cloudflare-gated login; Session Vault v2 (`boyfriend.tv` preferred over `boyfriendtv.com`) or `cookie` + `userAgent` | HLS remux (`MediaFinalizer`); 2.5s pacing |
| **JustTheGays.tv** (`justthegays.tv`) | Video, Performer | Anti-automation `403` / `429`; Session Vault v2 (`better-auth`, `jtg-*`, `kt_*`) | HLS remux (`.ts` -> faststart MP4); `SiteRequestGate` (2.5s pacing, 20m block, 2m HTML cache) |
| **JustTheGays.com** (`justthegays.com`) | Video, Performer | Sucuri `307` / `403` / `429`; Session Vault v2 (`sucuri_cloudproxy_uuid_*`, WP cookies) | Direct MP4 + `MediaFinalizer` (`+faststart` fixes trailing `moov`); 2.5s pacing, 20m block, 2m HTML cache |
| **ThisVid** (`thisvid.com`) | Video | Optional age-verification / login cookies (`PHPSESSID`, `age_*`, `avs_*`, `kt_*`); Session Vault v2 or `cookie` | Parallel Range MP4 + `MediaFinalizer`; optional opt-in `enableYtDlpFallback` |
| **X / Twitter** (`x.com` / `twitter.com`) | Video, Image, Gallery *(inline metadata)* | `x-archive` loopback companion by default; local `yt-dlp` mode uses Session Vault v2 (ephemeral Netscape file) or `cookiesFile` | `http://127.0.0.1:8099/api/intake/batches` by default; `yt-dlp` progressive MP4 + optional public photo fallback when disabled |
| **GayFappy** (`gayfappy.com`) | Video, Gallery | Public by default; Session Vault v2 (`PHPSESSID`, `age_verified`, `kt_*`) if needed | `RequestExecutor`; direct MP4 (`MediaFinalizer`) or Gallery ZIP |
| **Gay0day** (`gay0day.com`) | Video, Performer | Public by default; Session Vault v2 (`PHPSESSID`, `age_verified`, `kt_*`) if needed | `RequestExecutor`; direct MP4 + `MediaFinalizer` |
| **GayPornTube** (`gayporntube.com`) | Video | Public by default; Session Vault v2 (`PHPSESSID`, `age_verified`, `kt_*`) if needed | `RequestExecutor`; parallel Range MP4 + `MediaFinalizer` |
| **XVideos** (`xvideos.com` & mirrors) | Video | Public by default; Session Vault v2 (`session_token`, `xv_*`) if needed | `RequestExecutor`; HLS or parallel Range MP4 across XVideos CDNs + `MediaFinalizer` |
| **xHamster** (`xhamster.com` & mirrors) | Video | Public by default; Session Vault v2 (`prs`, `lang`, `video_quality`, `xh_*`) if needed | `RequestExecutor`; HLS (`HlsDownloadHelper`) or direct MP4 (`xhcdn.com`) + `MediaFinalizer` |
| **GayForFans** (`gayforfans.com`) | Video | Public by default; Session Vault v2 (`PHPSESSID`, `age_verified`, `gff_*`) if needed | `RequestExecutor`; playback token + HLS (`gff.network`) + `MediaFinalizer` |
| **Ice Gay Tube** (`icegaytube.tv`) | Video | Public by default; Session Vault v2 (`PHPSESSID`, `age_verified`) if needed | Multi-quality HLS (`HlsDownloadHelper`) + `MediaFinalizer` |
| **AllBoner** (`allboner.com`) | Video | Public by default; Session Vault v2 (`PHPSESSID`, `age_verified`, `kt_*`) if needed | `RequestExecutor`; multi-quality MP4 (`mjedge.net`) + `MediaFinalizer` |
| **TNAFlix** (`tnaflix.com` / `player.tnaflix.com`) | Video | Public by default; Session Vault v2 (`PHPSESSID`, `age_verified`) if needed | Multi-quality MP4 + `MediaFinalizer` (`RequestExecutor` in scraper) |
| **Gold Gay Tube** (`gold-gay.com`) | Video | Public by default | `RequestExecutor`; multi-quality parallel Range MP4 or HLS + `MediaFinalizer` |
| **GaysBeingGay** (`gaysbeinggay.com`) | Video, Performer | Sucuri firewall (`403` / `429`); Session Vault v2 (`sucuri_cloudproxy_uuid_*`, WP cookies) | `RequestExecutor`; parallel Range MP4 + `MediaFinalizer`; 2.5s pacing |

---

### Per-Site Setup & Tips

#### 5.1 BoyfriendTV (`boyfriend.tv` / `boyfriendtv.com`)
- **Extensions:** `karinauts.downloaders.boyfriendtv`, `karinauts.scrapers.boyfriendtv`
- **Capabilities:** HLS video download with remux to faststart MP4; video & performer scraping and search.
- **Additional Setup (Cloudflare / Login):**
  1. **Recommended:** Sign in and pass age verification on **`https://www.boyfriend.tv`** in Chrome (avoid `boyfriendtv.com`, which sits behind a stricter Cloudflare challenge), then click **Push BoyfriendTV session** in `cove-downloader-helper` (or import `cookies.txt` scoped to `boyfriend.tv`).
  2. **Cove Downloads Login:** Paste your Cookie header into the **Password** field of Cove's native BoyfriendTV login on the Downloads page.
  3. **Extension Settings:** Configure `cookie` (**Cookie Header**) and `userAgent` (**User-Agent Header**) on both the Downloader and Scraper extensions.
- **Optimization Tips:** Keep `User-Agent` matched to the browser that obtained `cf_clearance` (automatic with **Push BoyfriendTV session**); mismatched User-Agents invalidate Cloudflare clearance immediately.

#### 5.2 JustTheGays.tv (`justthegays.tv`)
- **Extensions:** `karinauts.downloaders.just-the-gays-tv`, `karinauts.scrapers.just-the-gays-tv`
- **Capabilities:** HLS video download + remux (fixes `.ts` fallbacks into faststart MP4); video & performer scraping and search.
- **Additional Setup:** None required for public videos; **Push JustTheGays.tv session** (Session Vault v2) supports `better-auth`, `jtg-*`, `kt_*`, and Cloudflare cookies if challenged.
- **Optimization Tips:**
  - Keep **Auto-apply metadata** enabled in `BatchDownloader` so `JustTheGaysTvScraper` reuses the 2-minute shared HTML cache with **0 extra HTTP requests**.
  - Respect the **2.5-second** host pacing and **20-minute** cooldown on `"looks automated"` `403`/`429` responses; avoid running manual `BatchScraper` jobs concurrently with active `justthegays.tv` downloads.

#### 5.3 JustTheGays.com (`justthegays.com`)
- **Extensions:** `karinauts.downloaders.just-the-gays-com`, `karinauts.scrapers.just-the-gays-com`
- **Capabilities:** Direct MP4 download; video & performer scraping and search.
- **Additional Setup:** None required for public videos; **Push JustTheGays.com session** (Session Vault v2) handles Sucuri/Cloudflare challenges.
- **Optimization Tips:** `justthegays.com` often serves MP4s with a trailing `moov` index; keep Cove's bundled FFmpeg available so `MediaFinalizer` relocates `moov` to the front (`+faststart`) before import.

#### 5.4 ThisVid (`thisvid.com`)
- **Extensions:** `karinauts.downloaders.thisvid`, `karinauts.scrapers.thisvid`
- **Capabilities:** Parallel Range MP4 video download; video scraping and search.
- **Additional Setup (Age Verification / Private Videos):**
  - **Recommended:** Sign in / verify age in Chrome and click **Push ThisVid session** in `cove-downloader-helper` (forwards `PHPSESSID`, `age_*`, `avs_*`, `kt_*`, and Cloudflare cookies).
  - **Alternative:** Set `cookie` (**Cookie Header**) on both `ThisVid Downloader` and `ThisVid Scraper`.
  - **Opt-in Extractor Fallback:** `enableYtDlpFallback` can be enabled in settings if native parsing reports an extractor change (never used on login/age denials).
- **Optimization Tips:** Both downloader and scraper read from Session Vault v2 via `KariDownloadsBridge`, so a single session push covers both downloading and post-import scraping.

#### 5.5 X / Twitter (`x.com` / `twitter.com`)
- **Extension:** `karinauts.downloaders.xcom` — *no separate URL scraper; local downloads supply `InlineVideoMetadata` via `KariDownloadsBridge`.*
- **Default Mode — `x-archive` Companion Forwarding (`forwardToXArchive = true`):**
  - By default, `forwardToXArchive` is **`true`**. X/Twitter status URLs are forwarded directly to the loopback `x-archive` service at `http://127.0.0.1:8099/api/intake/batches` (shown in `BatchDownloader` as **x-archive** / **Forwarded** without creating placeholder Cove entities).
  - Optional settings: `xArchiveUrl` (must be a loopback host: `127.0.0.1`, `localhost`, or `::1`) and `xArchiveToken` (Bearer token; falls back to `X_ARCHIVE_ADMIN_TOKEN` or `COVE_LIBRARIAN_X_ARCHIVE_TOKEN` environment variables when blank).
- **Local Download Mode (`forwardToXArchive = false`):**
  - **`yt-dlp` is required only in this mode:** Make `yt-dlp` available on `PATH`, under `<COVE_HOME>\tools` / `<COVE_HOME>\yt-dlp`, or set `ytDlpPath`.
  - **Authenticated / Age-Gated Posts:** Use **Push X / Twitter session** in `cove-downloader-helper` (or import `cookies.txt` into Session Vault v2 for `x.com`) or set `cookiesFile` to a local Netscape cookies export. `XcomDownloader` writes an ephemeral Netscape cookie file for `yt-dlp` with `--user-agent` and deletes it immediately after resolution.
  - **Public Photo Fallback:** Enable `enablePublicPhotoFallback` to allow best-effort downloading of public `pbs.twimg.com/media/` images (1 image → Image entity; 2–4 images → Gallery ZIP).

#### 5.6 GayFappy (`gayfappy.com`)
- **Extensions:** `karinauts.downloaders.gay-fappy`, `karinauts.scrapers.gay-fappy`
- **Capabilities:** Both **Video** downloads (`MediaFinalizer` faststart MP4) and **Gallery** downloads (packed as ZIP); video & gallery scraping and search.
- **Tips:** In `cove-downloader-helper` or `BatchDownloader`'s **Entity** column, override between `Video` and `Gallery` if a page contains both.

#### 5.7 Gay0day (`gay0day.com`)
- **Extensions:** `karinauts.downloaders.gay0day`, `karinauts.scrapers.gay0day`
- **Capabilities:** Direct video download (`MediaFinalizer`); video & performer scraping and search.
- **Tips:** Pair with `BatchScraper` (`Auto-Match by Video URL`) to hydrate performer profiles and tags on older imports.

#### 5.8 GayPornTube (`gayporntube.com`)
- **Extensions:** `karinauts.downloaders.gayporntube`, `karinauts.scrapers.gayporntube`
- **Capabilities:** Parallel Range MP4 video download (`MediaFinalizer`); video scraping and search.
- **Tips:** Use `BatchDownloader` pre-tagging (Studio / Group / Tags) when importing series or playlists so tags attach before post-import scraping.

#### 5.9 XVideos (`xvideos.com`, `xvideos2..5.com`, `xvideos.es`, `xvideos.red`)
- **Extensions:** `karinauts.downloaders.xvideos`, `karinauts.scrapers.xvideos`
- **Capabilities:** HLS and parallel Range MP4 downloads across XVideos mirror domains and CDNs (`MediaFinalizer`); video scraping and search.
- **Tips:** Public by default; Session Vault v2 (`session_token`, `xv_*`) is supported if regional or account gates appear.

#### 5.10 xHamster (`xhamster.com`, `xhamster2..4.com`, `xhamster18..19.com`, `xhamster.desi`, `xh.video`)
- **Extensions:** `karinauts.downloaders.xhamster`, `karinauts.scrapers.xhamster`
- **Capabilities:** HLS and direct MP4 downloads (`xhcdn.com`, finalized via `MediaFinalizer`); video scraping and search.
- **Tips:** Supports all standard `xhamster*` mirror domains and `xh.video` shortlinks; leave `ffmpegPath` blank so HLS streams remux cleanly to faststart MP4.

#### 5.11 GayForFans (`gayforfans.com`)
- **Extensions:** `karinauts.downloaders.gayforfans`, `karinauts.scrapers.gayforfans`
- **Capabilities:** Playback-token resolution and concurrent HLS downloads (`gff.network`, finalized via `MediaFinalizer`); video scraping and search.
- **Tips:** Public by default with Session Vault v2 (`PHPSESSID`, `age_verified`, `gff_*`) available if needed.

#### 5.12 Ice Gay Tube (`icegaytube.tv`)
- **Extensions:** `karinauts.downloaders.icegaytube`, `karinauts.scrapers.icegaytube`
- **Capabilities:** Multi-quality HLS downloads (`HlsDownloadHelper` + `MediaFinalizer`); video scraping and search.
- **Tips:** Set your preferred resolution limit via Cove's max download height or per-item quality selector in `BatchDownloader`.

#### 5.13 AllBoner (`allboner.com`)
- **Extensions:** `karinauts.downloaders.allboner`, `karinauts.scrapers.allboner`
- **Capabilities:** Multi-quality MP4 downloads (`mjedge.net` / `allboner.com`, finalized via `MediaFinalizer`); video scraping and search.
- **Tips:** Public by default with Session Vault v2 (`PHPSESSID`, `age_verified`, `kt_*`) supported if needed.

#### 5.14 TNAFlix (`tnaflix.com`, `player.tnaflix.com`)
- **Extensions:** `karinauts.downloaders.tnaflix`, `karinauts.scrapers.tnaflix`
- **Capabilities:** Multi-quality MP4 downloads (`MediaFinalizer`); video scraping and search.
- **Tips:** Both `tnaflix.com` video pages and `player.tnaflix.com` embed URLs are supported.

#### 5.15 Gold Gay Tube (`gold-gay.com`)
- **Extensions:** `karinauts.downloaders.gold-gay`, `karinauts.scrapers.gold-gay`
- **Capabilities:** Multi-quality parallel Range MP4 and HLS video downloads (`MediaFinalizer`); video scraping and search.
- **Tips:** Keep FFmpeg enabled so both MP4 and HLS variants finalize cleanly for instant seeking.

#### 5.16 GaysBeingGay (`gaysbeinggay.com`)
- **Extensions:** `karinauts.downloaders.gays-being-gay`, `karinauts.scrapers.gays-being-gay`
- **Capabilities:** Parallel Range MP4 downloads (`MediaFinalizer`); video & performer scraping and search (including 404/moved-scene slug recovery).
- **Additional Setup & Tips:** Protected by a Sucuri firewall (`2.5s` host pacing in `SitePolicyRegistry`). Use Session Vault v2 (`Push GaysBeingGay session` or `cookies.txt` import) if a Sucuri challenge appears, and avoid parallel manual `BatchScraper` runs while actively downloading from `gaysbeinggay.com`.
