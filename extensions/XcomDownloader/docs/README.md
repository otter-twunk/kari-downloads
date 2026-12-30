# X / Twitter Downloader

`karinauts.downloaders.xcom` (`v0.2.1`) requires Cove `1.8.0` or later. Install `artifacts/packages/karinauts.downloaders.xcom-0.2.1.zip` (or the rolling `karinauts.downloaders.xcom-latest.zip` release asset) in Cove via **Settings → Extensions → Install from File** (or **Install from URL**).

By default, `XcomDownloader` acts as a thin forwarding adapter that hands X/Twitter status URLs off to your local `x-archive` companion service (`POST /api/intake/batches`). If you prefer Cove to download media directly on this machine, disable `forwardToXArchive` to use the local `yt-dlp` + `MediaFinalizer` fallback mode (and optionally `enablePublicPhotoFallback` for public images).

## Supported URLs

Paste `https://x.com/<handle>/status/<id>` or its `twitter.com` equivalent into Cove's downloader intake:

- Accepted hosts: `x.com`, `www.x.com`, `m.x.com`, `mobile.x.com`, `twitter.com`, `www.twitter.com`, `m.twitter.com`, `mobile.twitter.com`.
- Accepted path suffixes: `/status/<id>`, `/i/web/status/<id>`, `/video/<N>`, and `/photo/<N>`.
- Both `http://` and `https://` links are accepted and canonicalized to `https://x.com/...`.
- Tracking query parameters and ordinary URL fragments are stripped; profiles, feeds, search pages, arbitrary subdomains, embedded credentials, and non-default ports are rejected.

## How Dispatch Works

```mermaid
flowchart TD
    A["Valid XStatusRef from XcomUrlParser"] --> B{"forwardToXArchive"}
    B -->|"true (default)"| C["Validate loopback xArchiveUrl (127.0.0.1, localhost, or ::1)"]
    C --> D["POST /api/intake/batches with urls, label=cove-xcom-adapter, Idempotency-Key, optional Bearer token"]
    D --> E["x-archive archives post and hands off to Cove automatically"]
    B -->|"false (local fallback)"| F["Resolve video via yt-dlp (twitter.* extractors only)"]
    F -->|"Progressive MP4 found"| G["Download video.twimg.com MP4 and run MediaFinalizer.CompleteVideoAsync"]
    F -->|"No progressive MP4 or failed, and enablePublicPhotoFallback=true"| H["Inspect public status HTML for https://pbs.twimg.com/media/ meta tags"]
    H -->|"1 photo"| I["Download image via Image intake"]
    H -->|"2-4 photos"| J["Package numbered gallery.zip via Gallery intake"]
```

### Default Mode: Forwarding to `x-archive` (`forwardToXArchive = true`)

When `forwardToXArchive` is enabled (the default in `XcomDownloaderExtension`), `MatchAllAsync` immediately creates a `Forward to x-archive (status <id>)` match without invoking `yt-dlp`.

When the download task runs:

1. `xArchiveUrl` (default `http://127.0.0.1:8099`) is validated to ensure it uses `http` or `https`, has no embedded credentials, and targets a loopback host (`127.0.0.1`, `localhost`, or `::1`). Non-loopback URLs are rejected.
2. The extension sends `POST <xArchiveUrl>/api/intake/batches` with:
   - JSON body: `{"urls": ["<canonicalUrl>"], "label": "cove-xcom-adapter"}`
   - Header `Idempotency-Key: cove-xcom-<statusId>`
   - Optional `Authorization: Bearer <token>` header from `xArchiveToken`, or from the `X_ARCHIVE_ADMIN_TOKEN` or `COVE_LIBRARIAN_X_ARCHIVE_TOKEN` environment variables if `xArchiveToken` is blank.
3. After `x-archive` accepts the batch, the extension reports `100%` progress and surfaces the batch handoff message (`Forwarded to x-archive (batch <batchId>); x-archive will archive and hand off to Cove automatically.`) instead of writing a duplicate local download file.

### Opt-Out Local Fallback (`forwardToXArchive = false`)

Set `forwardToXArchive` to `false` in the extension settings to resolve and download X media locally inside Cove:

- **Videos (`yt-dlp` + `MediaFinalizer`)**: A child `yt-dlp` process (`twitter.*` extractors only) resolves progressive MP4 streams from `video.twimg.com`. Adaptive HLS/DASH and separate audio/video tracks are excluded. Cove's HTTP client downloads the selected MP4 into an isolated temporary folder and passes it through `MediaFinalizer.CompleteVideoAsync` (using optional `ffmpeg` for faststart MP4 / `hvc1` / AAC conformance; never fails the job if `ffmpeg` is missing). Multiple videos on one post appear as separate matches with `#cove-media=<id>` fragments.
- **Optional public photos (`enablePublicPhotoFallback`)**: Because `yt-dlp`'s Twitter extractor excludes photos, you can also enable `enablePublicPhotoFallback` in local fallback mode. When video resolution fails or finds no progressive MP4 (and no `#cove-media` fragment is selected), the extension inspects the public status HTML for `og:image`, `og:image:secure_url`, `twitter:image`, or `twitter:image:src` meta tags pointing to `https://pbs.twimg.com/media/`. One exposed photo uses single-image intake; 2–4 exposed photos are packaged into a numbered `gallery.zip` with `X / Twitter` studio attribution. `/photo/<N>` selects the corresponding exposed image when present.
  - This fallback is best effort: X frequently returns login walls or omits image metadata, and restricted/blurred tombstones (`TweetTombstone`, `BlurredMediaTombstone`) are never downloaded as media. Mixed posts always prioritize video first.

## Settings & External Dependencies

| Setting | Type | Default | Purpose |
| :--- | :--- | :--- | :--- |
| `forwardToXArchive` | `BOOLEAN` | `true` | Forwards X/Twitter status URLs to the loopback `x-archive` companion service (`POST /api/intake/batches`) for canonical archiving and CoveLibrarian handoff. Set to `false` to use local `yt-dlp` resolution. |
| `xArchiveUrl` | `STRING` | `http://127.0.0.1:8099` | Loopback base URL for the `x-archive` companion service. Non-loopback hosts, non-HTTP(S) schemes, and embedded credentials are rejected. |
| `xArchiveToken` | `STRING` | Blank (env fallback) | Optional Bearer token for `x-archive` `/api/intake/batches`. Falls back to `X_ARCHIVE_ADMIN_TOKEN`, then `COVE_LIBRARIAN_X_ARCHIVE_TOKEN`, when blank. |
| `ytDlpPath` | `STRING` | Auto-discovered / `yt-dlp` on `PATH` | Full path to the `yt-dlp` executable for local fallback mode (no shell commands or arguments). Checks `<COVE_HOME>/tools`, `<COVE_HOME>/yt-dlp`, and sibling `tools` directories before `PATH`. |
| `cookiesFile` | `STRING` | Blank | Optional path to a user-supplied Netscape-format X cookies export file for local fallback mode. Browser cookie extraction is disabled. |
| `enablePublicPhotoFallback` | `BOOLEAN` | `false` | Opt-in best-effort public HTML photo extraction (`pbs.twimg.com/media/`) in local fallback mode when no progressive MP4 is found. |
| `ffmpegPath` | `STRING` | Cove bundled FFmpeg / `ffmpeg` on `PATH` | Optional path to the `ffmpeg` executable (with `ffprobe` expected alongside it) used by `MediaFinalizer` in local fallback mode. |

### External Dependencies

The extension ZIP contains only the compiled plugin, not external tools:

- **`yt-dlp`** (marked required in `extension.json`, used when `forwardToXArchive` is `false`): Install [yt-dlp](https://github.com/yt-dlp/yt-dlp#installation) separately and keep it updated. Configure `ytDlpPath`, place it in `<COVE_HOME>/tools`, `<COVE_HOME>/yt-dlp`, or a sibling `tools` folder, or add it to `PATH` (restart Cove after `PATH` changes).
- **`ffmpeg`** (optional): Used by `MediaFinalizer` in local fallback mode to remux MP4s to faststart / AAC conformance. Cove's bundled FFmpeg is detected automatically, or you can specify `ffmpegPath`. If absent, downloads are kept as-is.

## Failures, Security & Cookie Privacy

- **Common errors**:
  - *Non-loopback `xArchiveUrl` or unreachable `x-archive`*: Ensure `xArchiveUrl` points to `127.0.0.1`, `localhost`, or `::1` and that `x-archive` is running (and `xArchiveToken` or env token matches if auth is enabled).
  - *Missing `yt-dlp`*: In local fallback mode, install `yt-dlp` or set `ytDlpPath`.
  - *Incompatible metadata or extractor failure*: Update `yt-dlp` and retry.
  - *Rate limit / login / protected or deleted post*: Rate limits report a `SiteBarrierKind.RateLimited` barrier; login-gated, protected, or deleted posts fail cleanly without leaking raw stderr.
- **Cookie handling & `PrivateCookieLease`**:
  - User `yt-dlp` config (`--ignore-config`) and browser cookie extraction (`--no-cookies-from-browser`) are always disabled.
  - Cookies are only used in local fallback mode when either `cookiesFile` points to an existing Netscape export or an ephemeral Protocol v2 `x.com` session (cookies + browser `User-Agent`) is retrieved from `KariDownloadsBridge`.
  - In both cases, `PrivateCookieLease` writes the cookie content to a restricted temporary file inside an isolated directory (`%LOCALAPPDATA%\KariDownloads\private-leases\<guid>\cookies.txt` on Windows, or `$XDG_RUNTIME_DIR/KariDownloads/private-leases/<guid>/cookies.txt` on Unix) protected with current-user-only ACLs (`0600` file / `0700` directory permissions on Unix), leaving any original `cookiesFile` untouched.
  - `YtDlpResolver` disposes the `PrivateCookieLease`—immediately deleting the temporary cookie file and directory—in its `finally` block as soon as `yt-dlp` exits (including on errors or cancellation).
  - Whenever a new lease is created, `PrivateCookieLease` also sweeps and removes any orphaned temporary lease directories older than 15 minutes (`TimeSpan.FromMinutes(15)`).
- **Process & cleanup safeguards**:
  - Only `yt-dlp`'s `twitter.*` extractors are enabled, proxy and Python injection environment variables are stripped, stdout/stderr reads are bounded, and `yt-dlp` times out after 2 minutes (killing the entire process tree on timeout or cancellation).
  - Failed or partial local downloads delete only their own temporary work directory. Raw stderr and cookies are never logged.

## Verification & Release

Offline xUnit tests in `tests/KariDownloads.Tests/XcomDownloaderTests.cs` use `FakeDownloaderHost` HTTP fixtures and a fake `IXcomProcessRunner` boundary to verify:

- **x-archive forwarding adapter**: `ForwardingAdapterRoutesStatusToXArchiveWithLabelAndIdempotencyKey` (verifies `POST http://127.0.0.1:8099/api/intake/batches`, `cove-xcom-adapter` label, `Idempotency-Key`, Bearer auth header, batch handoff response, and zero temp files) and `ForwardingAdapterRejectsNonLoopbackXArchiveUrl` (verifies non-loopback `xArchiveUrl` rejection).
- **URL parsing & locator**: `AcceptsStatusUrls`, `RejectsOtherUrls`, and `FindsExistingNativeToolThroughShadowLoadedAssembly`.
- **Local `yt-dlp` fallback & privacy**: `ExplicitCookieExportUsesTemporaryCopyAndPreservesOriginal`, `MatchesActualQualitiesAndNormalizesTracking`, `DownloadsSelectedProgressiveVideoAndMetadata`, `MatchesAndDownloadsEachVideoByStableMediaId`, `ResolverFailuresAreActionableAndDoNotLeakStderr`, `EmptyMetadataUnavailableQualityAndCancellationLeaveNoFiles`, `IncompleteDownloadCleansOnlyOwnedDirectory`, and `MissingExecutableHasUsefulError`.
- **Public photo fallback**: `PublicPhotoFallbackCreatesImageOrGallery` (1-image and 4-photo gallery ZIP) and `RestrictedPageNeverImportsPreviewImage` (`BlurredMediaTombstone` protection).

Run full repository validation, UI builds, tests, and Release packaging checks with:

```bash
npm run verify
```

The repository catalog registers tag prefix `xcom-downloader/`. Building the package writes `artifacts/packages/karinauts.downloaders.xcom-0.2.1.zip`, which does not automatically install into a running Cove instance; pushing release tags or updating the rolling release requires explicit approval.
