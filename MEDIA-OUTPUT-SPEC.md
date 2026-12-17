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
| Container | MP4 (`.mp4`/`.m4v`) | Remux TS / MKV / MOV / WebM / FLV into MP4, stream copy |
| Index (`moov`) | Before the media data (`+faststart`) | Remux |
| Video | H.264 8-bit 4:2:0, or HEVC 8/10-bit 4:2:0 tagged `hvc1` | `hev1` is retagged `hvc1`. Any other codec, bit depth or chroma (VP9, AV1, MPEG-4, 4:4:4, 10-bit H.264) is **left unchanged** with a warning; Cove's HLS transcode handles playback |
| Audio | AAC, or no audio | Non-AAC tracks are converted to AAC 192k; AAC tracks are copied |
| Subtitles / data streams | Not carried | Dropped by the remux |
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

After the file is in `host.TempDirectory`, and before returning `DownloaderResult`:

```csharp
var finalized = await MediaFinalizer.FinalizeVideoAsync(
    localPath,
    FfmpegLocator.Resolve(_configuration, ExtensionId),   // Cove's bundled FFmpeg; FFprobe is found next to it
    host,
    ct);
localPath = finalized.Path;   // the extension may change (e.g. .ts -> .mp4); derive OriginalFilename from this
```

Also:

1. Link `Shared/FfmpegLocator.cs`, `Shared/MediaOutputSpec.cs` and `Shared/MediaFinalizer.cs` in the `.csproj`.
2. Keep `IConfiguration` from `ConfigureServices(..., context)` (`_configuration = context.Configuration;`).
3. Declare the optional `ffmpeg` external dependency and the `ffmpegPath` setting in `extension.json`
   (see `extensions/JustTheGaysComDownloader/extension.json`).
4. Bump the extension's patch version.

`FinalizeVideoAsync` reports progress itself and returns `Outcome` (`AlreadyConformant`, `Optimized`,
`LeftUnchanged`), the `Changes` made and any `Warnings`.

## Adoption

| Downloader | Status |
|---|---|
| JustTheGays.com | Uses `MediaFinalizer` (v0.1.6). This site serves MP4s with the index at the end |
| JustTheGays.tv, BoyfriendTV | Own HLS remux already writes faststart MP4; to move onto `MediaFinalizer` |
| Gay0day, GayFappy, Gayporntube, Thisvid, X | Not yet using it; to adopt `MediaFinalizer` |

The next step is a build test that fails when a downloader returns a `DownloaderResult` for a video without going
through `MediaFinalizer`, so new downloaders cannot skip it.

## Tests

- `MediaOutputSpecTests`: the rules, the ffmpeg argument builder, the MP4 box scan and ffprobe parsing. No FFmpeg needed.
- `MediaFinalizerFixtureTests` and `JustTheGaysCom_DownloadWithIndexAtEnd_IsFaststartedBeforeHandoff`: generate small
  files with a real FFmpeg (index at the end, MPEG-TS, MKV with PCM audio, HEVC `hev1`, MPEG-4 video, a single keyframe,
  a corrupt file) and check the result. They are skipped when no FFmpeg is found. To run them on a Cove workstation:

  ```powershell
  $env:KARI_TEST_FFMPEG = "$env:COVE_HOME\ffmpeg\ffmpeg.exe"   # or the full path to Cove's bundled ffmpeg.exe
  npm run test
  ```
