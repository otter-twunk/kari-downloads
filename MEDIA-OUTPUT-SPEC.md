# Cove media output spec (v1)

Every video a downloader in this repo hands to Cove should already be in the shape below. Fixing a file at
download time is the cheapest place to do it: the file is still in the job's temp folder, so nothing in the
library is rewritten and no second copy is kept. Cove previews, Apple direct play (cove-apple-playback) and
browsers then all get a file that streams well.

The rules are implemented once, in `extensions/Shared/MediaOutputSpec.cs` (pure rules) and
`extensions/Shared/MediaFinalizer.cs` (probe, remux, verify, swap). The codec rules match
cove-apple-playback's `MediaClassifier`, so a file that passes here is "Tier 0" (nothing to do) there.

## The spec

| Property | Target | When a download does not match |
|---|---|---|
| Container | MP4 (`.mp4`) | Remux TS / MKV / MOV / M4V / WebM / FLV (and spoofed MPEG-TS-in-MP4) into faststart MP4 via stream copy |
| Index (`moov`) | Before the media data (`+faststart`) | Remux |
| Video | H.264 8-bit 4:2:0 (BT.709 / non-`gbr`, level >= 5.0 at 4K), or HEVC 8/10-bit 4:2:0 tagged `hvc1` | `hev1` is retagged `hvc1`; invalid `gbr` matrix and under-leveled 4K H.264 are fixed losslessly via `h264_metadata`. Any other codec, bit depth or chroma (VP9, AV1, MPEG-4, 4:4:4, 10-bit H.264) is **left unchanged** with a warning; Cove's HLS transcode handles playback |
| Audio | Standard AAC-LC (44.1/48 kHz, 1–6 ch), or no audio | Non-AAC, HE-AAC, or non-standard sample rate/channel count tracks are converted to AAC-LC 192k (48 kHz / stereo normalized as needed); conformant AAC tracks are copied |
| Subtitles / data / cover art | Not carried | Dropped by the remux (including `attached_pic` streams that break browser/Safari MSE/AVPlayer) |
| Integrity | Probes cleanly; more than one keyframe in the first 60 s of a file of 30 s or longer | Warning only (a single-keyframe file breaks seeking and Cove preview generation, and fixing it needs a re-encode) |

Guarantees:

- **Video is never re-encoded.** Only stream copy, retagging, and AAC for non-AAC audio. The fixture tests prove
  the decoded pictures are bit-identical before and after.
- **A download never fails because of this step.** If FFmpeg/FFprobe is missing, the probe fails, the remux fails,
  verification fails or there is not enough disk space, the file is kept exactly as downloaded and the reason is
  reported in the job progress.
- **Verified before swap.** The remux goes to a temporary file next to the download. It replaces the original only
  if it probes as MP4, has the index at the front, keeps the same video codec and audio track count, and its
  duration is within max(1 s, 1 %) of the source.
- At most two remuxes run at once per extension.

## Using it in a downloader

Return every video result through `MediaFinalizer.CompleteVideoAsync`:

```csharp
// media-spec step + "Completed download." at 100 %: do not report 100 % yourself first.
return await MediaFinalizer.CompleteVideoAsync(new DownloaderResult(
    LocalPath: Path.GetFileName(localPath),
    OriginalFilename: originalFileName,
    InlineVideoMetadata: new ScrapedVideoDto { ... }),
    host,
    FfmpegLocator.Resolve(_configuration, ExtensionId),   // Cove's bundled FFmpeg; FFprobe is found next to it
    ct,
    requestUrl: request.Url);
```

It finalizes the file, records `InlineVideoMetadata` in the `KariDownloadsBridge` cache (when `InlineVideoMetadata` is present) so `BatchDownloader` can fall back to it if no URL scraper matches, and returns the result with `LocalPath` and `OriginalFilename` following any extension
change (e.g. `.ts` to `.mp4`). `LocalPath` may be a file name in `host.TempDirectory` or an absolute path; the
same form comes back.

A result that is not a video (gallery ZIP, image, audio) is returned as before, with a marker on the line above:

```csharp
// media-spec: not video (gallery result, MediaFinalizer applies to video only)
return new DownloaderResult(LocalPath: ..., InlineGalleryMetadata: ...);
```

Also:

1. Link `Shared/FfmpegLocator.cs`, `Shared/MediaOutputSpec.cs` and `Shared/MediaFinalizer.cs` in the `.csproj`.
2. Keep `IConfiguration`: `_configuration = context.Configuration;` in `ConfigureServices`, and
   `_configuration ??= services.GetService<IConfiguration>();` in `InitializeAsync`.
3. Declare the optional `ffmpeg` external dependency and the `ffmpegPath` setting in `extension.json`.
4. Bump the extension's patch version.

`node scripts/new-extension.mjs --kind downloader --entity Video ...` generates all of this. Lower level,
`MediaFinalizer.FinalizeVideoAsync(path, ffmpegPath, host, ct)` works on a single file and returns
`Outcome` (`AlreadyConformant`, `Optimized`, `LeftUnchanged`), the `Changes` made and any `Warnings`.

## Enforcement

`DownloaderConformanceTests` scans every `IDownloaderProvider` in `extensions/` and fails the build when a
`DownloaderResult` is returned without `MediaFinalizer.CompleteVideoAsync`, unless the line above carries
`// media-spec: not video` and the result has no `InlineVideoMetadata`. The failure message says how to fix it.

## Adoption

| Downloader | Version | Notes |
|---|---|---|
| JustTheGays.com | 0.1.9 | The site serves MP4s with the index at the end; this is where the fix matters most |
| JustTheGays.tv | 0.1.11 | Own HLS remux already writes faststart MP4; the step confirms it and fixes `.ts` fallbacks |
| BoyfriendTV | 0.1.9 | Own HLS remux already writes faststart MP4; the step confirms it |
| Gay0day | 0.1.6 | Direct download |
| GayFappy | 0.1.5 | Video results only; gallery ZIPs are marked not video |
| Gayporntube | 0.1.6 | Direct download |
| Thisvid | 0.1.6 | Direct download |
| X / Twitter | 0.1.5 | Video results only; photo and gallery results are marked not video |
| Gold Gay Tube | 0.1.2 | Parallel Range MP4 and 8-worker HLS; finalized to Golden Playback Profile |
| GaysBeingGay.com | 0.1.1 | Parallel Range MP4s (LiteSpeed/CyberPanel-OLS); faststart & Golden Playback Profile |

## Tests

- `MediaOutputSpecTests`: the rules, the ffmpeg argument builder, the MP4 box scan and ffprobe parsing. No FFmpeg needed.
- `MediaFinalizerFixtureTests` and `JustTheGaysCom_DownloadWithIndexAtEnd_IsFaststartedBeforeHandoff`: generate small
  files with a real FFmpeg (index at the end, MPEG-TS, MKV with PCM audio, HEVC `hev1`, MPEG-4 video, a single keyframe,
  a corrupt file) and check the result. They are skipped when no FFmpeg is found. To run them on a Cove workstation:

  ```powershell
  $env:KARI_TEST_FFMPEG = "$env:COVE_HOME\ffmpeg\ffmpeg.exe"   # or the full path to Cove's bundled ffmpeg.exe
  npm run test
  ```
