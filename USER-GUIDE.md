# Cove Downloaders, Scrapers & Batch Tools — User Guide

This guide covers day-to-day usage, initial setup, ongoing maintenance, and per-site configuration and optimization for Cove's custom extension suite (`kari-downloads`) and browser companion (`cove-downloader-helper`).

---

## 1. End-to-End Architecture Overview

```mermaid
flowchart TD
  subgraph Capture["1. URL Capture & Session Sharing"]
    Browser["Browser + cove-downloader-helper"]
    Paste["Paste URLs or free text in Cove"]
  end

  subgraph Ingest["2. Download & Import"]
    Native["Cove Native Downloads (single or /download-batch)"]
    BatchDL["Batch URL Downloader (persistent queue, pre-tagging, Site Sessions)"]
    DL["Matched Site Downloader + MediaFinalizer (faststart MP4 / AAC)"]
    Import["Cove Library Import (file + source URL)"]
  end

  subgraph Metadata["3. Metadata, Scraping & Backfill"]
    AutoMeta["Auto-Apply Metadata (URL Scraper -> 2-min HTML cache -> InlineVideoMetadata fallback)"]
    BatchScrape["Batch Video Scraper (bulk backfill / re-scrape with blend rules)"]
    Generate["Metadata Generation (previews, sprites, HLS)"]
  end

  Browser -- "Send / Pool" --> Native
  Browser -- "Push Site session (explicit click)" --> BatchDL
  Paste --> Native
  Paste --> BatchDL
  Native --> DL
  BatchDL --> DL
  DL --> Import
  Import --> AutoMeta
  AutoMeta --> Generate
  Import -.-> BatchScrape
```

### Choosing the Right Tool

| Goal | Best Tool | Why |
|---|---|---|
| Quick 1-click download from your browser | **Cove Downloader Helper** (`Alt+Shift+C`, floating/site-styled button, or side panel) | Sends directly to Cove's native `/download` or `/download-batch` with duplicate protection and live SignalR progress |
| Collect links across tabs and send together | **Cove Downloader Helper — Pool tab** | Persists across browser restarts, de-duplicates URLs, exports `.txt`, or sends as one batch job |
| Paste messy text/notes with many URLs, pre-tag Studio/Group/Tags/Performers, or run long resilient queues | **Batch URL Downloader** (`karinauts.tools.batch-downloader`) | Extracts URLs from free text, paces per host, auto-pauses on Cloudflare/429 barriers, auto-applies metadata, and triggers metadata generation on queue drain |
| Backfill or refresh metadata on existing library videos | **Batch Video Scraper** (`karinauts.tools.batch-scraper`) | Auto-routes mixed batches by URL (`__auto__`), blends fields safely (`If Empty`, `Merge`, `Overwrite`, `Skip`), and supports Pause/Skip/Drain |
| Keep all extensions up to date | **Extension Updater** (`karinauts.tools.extension-updater`) or host `Update-CoveExtensions.ps1` | Compares installed versions against Gitea/GitHub/local caches and updates in-app (updating itself last) |

---

## 2. Initial Setup

### 2.1 Core Host Prerequisites

1. **Cove Server (`v1.8.0+`)** running natively on Windows (`http://127.0.0.1:5073`, remote access over Tailscale `svc:cove`).
2. **FFmpeg & FFprobe (recommended for all video downloaders):**
   - All video downloaders use `MediaFinalizer` (`MEDIA-OUTPUT-SPEC v1`) to ensure **lossless faststart MP4** (`+faststart`, `hvc1` for HEVC, AAC audio) for instant seeking and Apple/WebView playback.
   - Leave each downloader's `ffmpegPath` setting blank to automatically use **Cove's bundled FFmpeg** (then `ffmpeg` on system `PATH`). Only set `ffmpegPath` if you want to override it with a specific executable path (with `ffprobe` next to it).
   - Remuxing is strictly lossless (never re-encodes video) and **never fails a download** if FFmpeg is missing or a file cannot be remuxed.
3. **`yt-dlp` (required only for X / Twitter Downloader):**
   - Install `yt-dlp` and place it on `PATH`, or in `<COVE_HOME>\tools` / `<COVE_HOME>\yt-dlp`, or set `ytDlpPath` in the X / Twitter Downloader settings. Do not put shell arguments in `ytDlpPath`.

### 2.2 Installing Extensions in Cove

You have three supported installation paths:

- **In-app Extension Updater (easiest):** Open **Extension Updater** in Cove's sidebar → click **Check All** → install or update extensions from your configured Manifest JSON Feed (`latest-manifest.json`), Gitea/GitHub Repo Release, or Local Extension Packages Cache.
- **Host Automated Updater (recommended for scheduled maintenance):** Runs `Sync-ExtensionPackages.ps1` (authenticated via `gt` CLI) + `Update-CoveExtensions.ps1 -Apply` to verify SHA256 hashes and upload `.zip` packages to `127.0.0.1:5073`.
- **Manual File Upload:** **Settings › Extensions › Install from File** and upload an extension `.zip` archive.

### 2.3 Setting Up `cove-downloader-helper` (Chrome Extension)

1. Install from the Chrome Web Store or load the unpacked `dist/` build in `chrome://extensions` (Developer mode).
2. Click the toolbar icon to open the side panel → go to **Settings**:
   - **Cove URL:** Defaults to `http://localhost:5073` (or enter your Tailscale HTTPS URL for remote devices).
   - **API Token:** Create one in Cove under **Settings › API Tokens** and paste it in if Cove authentication is enabled.
   - Click **Save**, then **Test connection** to verify Cove responds and lists installed downloaders.
   - Choose your **Preferred quality** (Best, 4K, 1440p, or 1080p) and toggle **Site-styled download buttons** or **Floating button** (`Supported sites` recommended).
3. Approve Chrome's optional host permission prompt when first connecting to Cove or enabling buttons.

> [!NOTE]
> The browser extension does **not** request `cookies` permission on install. Cookie access is declared in `optional_permissions` and is only requested if you explicitly click **Push \<Site\> session** in the Download panel on a supported HTTPS site.

---

## 3. Generic Workflows

### 3.1 Single Downloads (Native Cove & Browser Helper)

- **From Cove:** Open Cove's Downloads intake, paste a URL, review the matched downloader/quality, and enable **Auto-apply metadata** (and optional follow-ups like `generate`).
- **From Chrome:**
  - Click the **Site-styled Download button** or **Floating Cove button**, press `Alt+Shift+C`, or right-click any page/link → **Send page/link to Cove**.
  - Enable **Confirm before sending** in helper Settings if you want the side panel to open for quality/downloader selection before queuing.
  - On pages with multiple embedded videos, open the **Download** tab in the side panel to select individual clips and send them as a single batch job.
  - Duplicate protection runs at four layers: busy button lock, session reservation, active Cove job scan, and Cove library duplicate check (`409` / preflight).

### 3.2 Batch URL Downloader (`BatchDownloader`)

Open **Batch Downloader** from Cove's sidebar when ingesting multiple URLs or raw text:

1. **Paste URLs or free text:** Paste links, chat snippets, or markdown into **Add URLs to Queue**. URLs are automatically extracted, de-duplicated, and cleaned of trailing punctuation.
2. **Pre-tag & configure post-import actions (optional):**
   - Select an initial **Studio**, **Group / Series**, **Tags**, or **Performers** to attach to every queued item.
   - Keep **Auto-apply metadata** enabled: after each video imports, `BatchDownloader` automatically runs any matching Cove URL scraper (reusing the 2-minute shared HTML cache with zero extra site requests) and preserves your pre-selected `StudioId`. If no URL scraper exists for that site (e.g., X / Twitter), it falls back to the downloader's cached `InlineVideoMetadata` via `KariDownloadsBridge`.
   - Toggle **Generate metadata on drain** to trigger Cove's preview/sprite/HLS generation automatically once the queue finishes.
3. **Inspect & queue:** Click **Inspect Downloaders** to preview matched providers, library duplicates, and quality options, then click **Queue & Start** (or **Append to Queue** while running/paused).
4. **Live queue controls:**
   - **Pause / Resume:** Pauses cleanly and returns the interrupted item to `Pending`.
   - **Finish After Current:** Drains the active download and pauses before starting the next item.
   - **Skip Current / Skip Item:** Advances past a problematic URL.
   - **Retry Failed / Retry Item:** Re-queues failed or skipped items (e.g., after refreshing an expired site session).
   - **Clear Done/Skipped:** Keeps the queue list tidy.

> [!TIP]
> **Automatic Barrier Protection:** If a downloader hits a Cloudflare challenge, Sucuri block, or HTTP `429` rate limit, `SiteRequestGate` reports the barrier via `KariDownloadsBridge` and **`BatchDownloader` automatically pauses the queue** instead of burning through remaining items and extending the site's firewall timer.

### 3.3 Scoped Site Sessions (Authenticated / Challenge-Gated Sites)

When a site requires login, age verification, or a Cloudflare clearance cookie:

1. Open the site normally in Chrome, log in, and solve any CAPTCHA / Cloudflare challenge yourself.
2. Open the **Cove Downloader Helper** side panel → **Download** tab.
3. Click **Push \<Site\> session** and approve Chrome's one-time optional `cookies` + site-origin prompt.
4. Only **allowlisted functional/session/consent cookies** (never analytics/tracker cookies, never `localhost`/IPs/Cove cookies) and your exact browser **User-Agent** are sent directly to your Cove server's `BatchDownloader` session vault (`POST /api/ext/batch-downloader/sessions`).
5. In Cove's **Batch Downloader**, the **Site Sessions** bar displays active session status (cookie count, expiry, and any barrier warning — never raw cookie values) with a one-click **Clear** button. Click **Resume** to continue any paused queue.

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

---

## 4. Maintenance & Troubleshooting

### 4.1 Routine Maintenance

| Task | How to Perform | Cadence |
|---|---|---|
| **Update Cove extensions** | Run **Extension Updater → Check All → Update All** in Cove, or run `scripts/Update-CoveExtensions.ps1 -Apply -ForceSync` on the host | After new releases or via scheduled task |
| **Check for outdated extensions (dry run)** | Run `scripts/Update-CoveExtensions.ps1 -CheckOnly` | Anytime |
| **Update `yt-dlp`** | Update the host `yt-dlp` binary (`yt-dlp -U` or package manager) | Whenever X / Twitter extraction breaks |
| **Rotate / clear stale Site Sessions** | Click **Clear** in BatchDownloader's **Site Sessions** bar, or re-click **Push \<Site\> session** in Chrome | When a site logs you out or `cf_clearance` expires |
| **Keep `cove-downloader-helper` synced** | Export/import settings JSON in the helper's **Settings** tab when setting up a new machine (Chrome Sync also keeps settings synced) | On new machines |

### 4.2 Common Issues & Fixes

- **Queue auto-paused with a barrier / `429` / Sucuri / Cloudflare message:**
  - **Do not spam Retry immediately.** `SiteRequestGate` enforces a 20-minute cooldown (or the server's `Retry-After` header) because sending extra requests during a block resets the site's firewall timer.
  - Wait for the cooldown or visit the site in Chrome, pass the challenge normally, click **Push \<Site\> session**, and then click **Resume** in BatchDownloader.
- **Video plays without scrubbing or fails on Apple devices:**
  - Confirm FFmpeg is available (leave `ffmpegPath` blank so `FfmpegLocator` finds Cove's bundled FFmpeg). `MediaFinalizer` automatically moves the MP4 `moov` atom to the front (`+faststart`) and tags HEVC as `hvc1`.
- **Downloaded video has blank title/studio after BatchDownloader:**
  - Ensure **Auto-apply metadata** is checked in BatchDownloader and that the site's matching **Scraper** extension is installed and enabled. For already-imported untitled videos, run **Batch Video Scraper** with `Auto-Match by Video URL` and `If Empty`.
- **Browser helper cannot reach Cove:**
  - Check **Settings → Test connection** in the side panel, confirm Cove is running on `127.0.0.1:5073` (or your Tailscale URL), and confirm Chrome host permission is granted for that origin.

---

## 5. Per-Site Setup, Capabilities & Optimization

All 8 sites below support **scoped session push** from `cove-downloader-helper`, **faststart MP4 finalization** via `MediaFinalizer` (`ffmpegPath` optional, defaults to Cove's bundled FFmpeg), and **shared cross-extension caching** via `KariDownloadsBridge`.

### Quick Comparison Matrix

| Site | Downloader | Scraper | Entities | Auth / Challenge Notes | Built-in Pacing / Gate |
|---|---|---|---|---|---|
| **BoyfriendTV** | `v0.1.9` | `v0.1.7` | Video, Performer | Cloudflare-gated login; **Session Push** or `cookie` + `userAgent` | HLS remux; session-aware |
| **JustTheGays.tv** | `v0.1.11` | `v0.1.8` | Video, Performer | "Looks automated" 403 / 429; **Session Push** supported | `SiteRequestGate` (2.5s scraper pacing, 20m block, 2m HTML cache) |
| **JustTheGays.com** | `v0.1.9` | `v0.1.8` | Video, Performer | Sucuri 307 / 403 / 429; **Session Push** supported | `SiteRequestGate` (2.5s pacing, 20m block, 2m HTML cache) |
| **ThisVid** | `v0.1.6` | `v0.1.5` | Video | Optional age-verification / login cookies (`PHPSESSID`, `kt_*`) | Session-aware (`cookie` setting or **Session Push**) |
| **X / Twitter** | `v0.1.5` | *(inline metadata)* | Video, Image, Gallery | Requires `yt-dlp`; **Session Push** (ephemeral Netscape file) or `cookiesFile` | Progressive MP4 only; 2-min process timeout |
| **GayFappy** | `v0.1.5` | `v0.1.4` | Video, Gallery | Public by default; **Session Push** available if needed | Gallery ZIP + video `MediaFinalizer` |
| **Gay0day** | `v0.1.6` | `v0.1.4` | Video, Performer | Public by default; **Session Push** available if needed | Direct download + `MediaFinalizer` |
| **GayPornTube** | `v0.1.6` | `v0.1.4` | Video | Public by default; **Session Push** available if needed | Direct download + `MediaFinalizer` |

---

### 5.1 BoyfriendTV (`boyfriend.tv` / `boyfriendtv.com`)
- **Extensions:** `karinauts.downloaders.boyfriendtv` (`v0.1.9`), `karinauts.scrapers.boyfriendtv` (`v0.1.7`)
- **Capabilities:** HLS video download with remux to faststart MP4; video & performer scraping and search.
- **Additional Setup (Cloudflare / Login):**
  - Because BoyfriendTV's login sits behind Cloudflare, choose one of three auth methods:
    1. **Recommended:** Log in and pass age verification in Chrome, then click **Push BoyfriendTV session** in `cove-downloader-helper`. This automatically forwards both allowlisted cookies (`cf_clearance`, `PHPSESSID`, `age_verified`, `rta_terms_accepted`, `kt_*`) **and** your exact browser `User-Agent`.
    2. **Cove Downloads Login:** Paste your Cookie header into the **Password** field of Cove's native BoyfriendTV login on the Downloads page.
    3. **Extension Settings:** Configure `cookie` (**Cookie Header**) and `userAgent` (**User-Agent Header**) on both the Downloader and Scraper extensions.
- **Optimization Tips:**
  - Always keep `User-Agent` matched to the browser that obtained `cf_clearance` (automatic with **Push BoyfriendTV session**); mismatched User-Agents invalidate Cloudflare clearance immediately.
  - Keep FFmpeg available so HLS streams remux directly into faststart MP4 without re-encoding.

### 5.2 JustTheGays.tv (`justthegays.tv`)
- **Extensions:** `karinauts.downloaders.just-the-gays-tv` (`v0.1.11`), `karinauts.scrapers.just-the-gays-tv` (`v0.1.8`)
- **Capabilities:** HLS video download + remux (fixes `.ts` fallbacks into faststart MP4); video & performer scraping and search.
- **Additional Setup:** None required for public videos; **Push JustTheGays.tv session** is available if you encounter a challenge.
- **Optimization Tips:**
  - **Use BatchDownloader with Auto-Apply Metadata enabled:** The downloader caches fetched page HTML in `KariDownloadsBridge` for **2 minutes**, so the post-import `JustTheGaysTvScraper` reads the cached HTML with **0 additional HTTP requests** to the site.
  - **Respect rate limits:** `SiteRequestGate` spaces scraper requests at least **2.5 seconds** apart and enforces a **20-minute cooldown** if the site returns its `"looks automated"` 403 or `429`. Avoid running manual `BatchScraper` jobs concurrently with active `justthegays.tv` downloads.
  - Ensure FFmpeg is configured (Cove's bundled FFmpeg works automatically) so HLS segments remux cleanly into faststart MP4.

### 5.3 JustTheGays.com (`justthegays.com`)
- **Extensions:** `karinauts.downloaders.just-the-gays-com` (`v0.1.9`), `karinauts.scrapers.just-the-gays-com` (`v0.1.8`)
- **Capabilities:** Direct MP4 download; video & performer scraping and search.
- **Additional Setup:** None required for public videos; **Push JustTheGays.com session** is available for Sucuri/Cloudflare barriers.
- **Optimization Tips:**
  - **FFmpeg is especially important here:** `justthegays.com` serves MP4 files with their `moov` index at the end of the file. `MediaFinalizer` losslessly relocates the index to the front (`+faststart`) before Cove imports the video, dramatically improving playback start and scrubbing speed.
  - Like `.tv`, `SiteRequestGate` enforces **2.5-second** host pacing, a **20-minute** Sucuri/429 backoff, and a **2-minute shared HTML cache** between downloader and scraper.

### 5.4 ThisVid (`thisvid.com`)
- **Extensions:** `karinauts.downloaders.thisvid` (`v0.1.6`), `karinauts.scrapers.thisvid` (`v0.1.5`)
- **Capabilities:** Direct video download; video scraping and search.
- **Additional Setup (Age Verification / Private Videos):**
  - **Recommended:** Sign in / verify age in Chrome and click **Push ThisVid session** in `cove-downloader-helper` (forwards `PHPSESSID`, `age_verified`, `kt_*`, and Cloudflare cookies).
  - **Alternative:** Set the `cookie` (**Cookie Header**) setting on both `ThisVid Downloader` and `ThisVid Scraper`.
- **Optimization Tips:**
  - Both the downloader and scraper attach to `KariDownloadsBridge`, so a single **Push ThisVid session** click covers both downloading and post-import scraping without copying cookies into two settings screens.

### 5.5 X / Twitter (`x.com` / `twitter.com`)
- **Extension:** `karinauts.downloaders.xcom` (`v0.1.5`) — *no separate scraper; metadata is supplied via `InlineVideoMetadata` + `KariDownloadsBridge`.*
- **Capabilities:** Progressive MP4 video downloads via `yt-dlp` (including multi-video posts via `MatchAllAsync` and `/video/N` selection); optional public photo/gallery ZIP fallback.
- **Additional Setup:**
  1. **Install `yt-dlp` (Required):** Make `yt-dlp` available on `PATH`, under `<COVE_HOME>\tools` / `<COVE_HOME>\yt-dlp`, or set `ytDlpPath`.
  2. **Authenticated / Age-Gated Posts (Optional):**
     - **Recommended:** Click **Push X / Twitter session** in `cove-downloader-helper` (exports allowlisted `auth_token`, `ct0`, `twid`, `guest_id`, `gt`, `att`, `lang`, plus Cloudflare cookies). `XcomDownloader` writes an ephemeral Netscape cookie file for `yt-dlp` with `--user-agent` and **deletes it immediately after resolution** (even on error/cancellation).
     - **Alternative:** Set `cookiesFile` to the path of a manually exported Netscape-format cookies file (copied temporarily per run; original is preserved).
  3. **Public Photo Fallback (Optional):** Enable `enablePublicPhotoFallback` in extension settings to allow best-effort downloading of exposed public `pbs.twimg.com/media/` images (1 image → Image entity; 2–4 images → Gallery ZIP).
- **Optimization Tips:**
  - Set Cove's maximum video height (or helper's Preferred Quality) to cap progressive MP4 resolution automatically.
  - Because X / Twitter has no URL scraper, keep **Auto-apply metadata** enabled in `BatchDownloader` so `KariDownloadsBridge` applies the downloader's inline title, description, ISO date, source URL, and uploader studio attribution automatically.
  - Keep `yt-dlp` updated regularly when X changes its web extractor endpoints.

### 5.6 GayFappy (`gayfappy.com`)
- **Extensions:** `karinauts.downloaders.gay-fappy` (`v0.1.5`), `karinauts.scrapers.gay-fappy` (`v0.1.4`)
- **Capabilities:** Both **Video** downloads (`MediaFinalizer` faststart MP4) and **Gallery** downloads (packed as ZIP); video & gallery scraping and search.
- **Additional Setup:** None required by default. Leave `ffmpegPath` blank to use Cove's bundled FFmpeg for video results (gallery ZIPs bypass `MediaFinalizer`).
- **Optimization Tips:**
  - In `cove-downloader-helper`, use the **Type override** (`Video` vs `Image/Gallery`) in the Download panel if a page contains both video and gallery assets and you want a specific entity type.

### 5.7 Gay0day (`gay0day.com`)
- **Extensions:** `karinauts.downloaders.gay0day` (`v0.1.6`), `karinauts.scrapers.gay0day` (`v0.1.4`)
- **Capabilities:** Direct video download (`MediaFinalizer`); video & performer scraping and search.
- **Additional Setup:** None required by default; leave `ffmpegPath` blank to use Cove's bundled FFmpeg.
- **Optimization Tips:**
  - Pair with `BatchScraper` (`Auto-Match by Video URL`) to hydrate performer profiles and tags on older imports.

### 5.8 GayPornTube (`gayporntube.com`)
- **Extensions:** `karinauts.downloaders.gayporntube` (`v0.1.6`), `karinauts.scrapers.gayporntube` (`v0.1.4`)
- **Capabilities:** Direct video download (`MediaFinalizer`); video scraping and search.
- **Additional Setup:** None required by default; leave `ffmpegPath` blank to use Cove's bundled FFmpeg.
- **Optimization Tips:**
  - Use `BatchDownloader` pre-tagging (Studio / Group / Tags) when importing series or studio playlists so tags are attached atomically before post-import scraping runs.
