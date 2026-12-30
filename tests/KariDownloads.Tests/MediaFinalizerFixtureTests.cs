using System.Security.Cryptography;
using KariDownloads.Shared;
using KariDownloads.Tests.Infrastructure;

namespace KariDownloads.Tests;

/// <summary>
/// End-to-end media spec checks against small files generated with a real FFmpeg (skipped when none is available;
/// set KARI_TEST_FFMPEG). Each fixture is a few seconds of 160x120 test pattern, so the suite stays fast.
/// </summary>
public sealed class MediaFinalizerFixtureTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("media-finalizer-");

    public void Dispose()
    {
        try { _dir.Delete(recursive: true); } catch { /* best effort */ }
    }

    private string PathFor(string name) => Path.Combine(_dir.FullName, name);

    private static string[] Source(double seconds = 3, int fps = 10)
        =>
        [
            "-f", "lavfi", "-i", $"testsrc=duration={seconds}:size=160x120:rate={fps}",
            "-f", "lavfi", "-i", $"sine=frequency=440:duration={seconds}"
        ];

    /// <summary>
    /// MD5 of the decoded video frames. Equal before and after means the pictures are bit-identical, so the video
    /// was not re-encoded (a lossy encode would change them), whatever container it moved between.
    /// </summary>
    private static string VideoStreamHash(string path)
    {
        var (code, stdout, stderr) = TestFfmpeg.Run(TestFfmpeg.Path!,
            ["-nostdin", "-v", "error", "-i", path, "-map", "0:v:0", "-f", "md5", "-"]);
        Assert.True(code == 0, stderr);
        return stdout.Trim();
    }

    private static MediaProbe ProbeFile(string path)
    {
        var probe = MediaFinalizer.ProbeAsync(TestFfmpeg.FfprobePath, path, CancellationToken.None).GetAwaiter().GetResult();
        Assert.NotNull(probe);
        return probe;
    }

    private static Task<MediaFinalizeResult> Finalize(string path)
        => MediaFinalizer.FinalizeVideoAsync(path, TestFfmpeg.Path!, host: null, CancellationToken.None);

    private static void AssertOutcome(MediaFinalizeOutcome expected, MediaFinalizeResult result)
        => Assert.True(expected == result.Outcome,
            $"Expected {expected}, got {result.Outcome}. Changes: [{string.Join("; ", result.Changes)}] Warnings: [{string.Join("; ", result.Warnings)}]");

    private static string Sha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    [RequiresFfmpegFact("libx264")]
    public async Task Mp4WithIndexAtEnd_IsRemuxedLosslessly()
    {
        var path = PathFor("downloaded.mp4");
        TestFfmpeg.Make([.. Source(), "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest", path]);
        Assert.False(ProbeFile(path).MoovBeforeMdat);
        var videoBefore = VideoStreamHash(path);

        var result = await Finalize(path);

        AssertOutcome(MediaFinalizeOutcome.Optimized, result);
        Assert.Equal(path, result.Path);
        Assert.Contains(result.Changes, c => c.Contains("faststart"));
        var after = ProbeFile(path);
        Assert.True(after.MoovBeforeMdat);
        Assert.Equal("aac", after.AudioStreams.Single().CodecName);
        Assert.Equal(videoBefore, VideoStreamHash(path));
        Assert.Single(_dir.GetFiles());
    }

    [RequiresFfmpegFact("libx264")]
    public async Task ConformantMp4_IsNotTouched()
    {
        var path = PathFor("downloaded.mp4");
        TestFfmpeg.Make([.. Source(), "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest", "-movflags", "+faststart", path]);
        var hash = Sha(path);

        var result = await Finalize(path);

        AssertOutcome(MediaFinalizeOutcome.AlreadyConformant, result);
        Assert.Equal(hash, Sha(path));
    }

    [RequiresFfmpegFact("libx264")]
    public async Task MpegTs_IsRemuxedToMp4AndOriginalRemoved()
    {
        var path = PathFor("downloaded.ts");
        TestFfmpeg.Make([.. Source(), "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest", "-f", "mpegts", path]);
        var videoBefore = VideoStreamHash(path);

        var result = await Finalize(path);

        AssertOutcome(MediaFinalizeOutcome.Optimized, result);
        Assert.Equal(PathFor("downloaded.mp4"), result.Path);
        Assert.False(File.Exists(path));
        var after = ProbeFile(result.Path);
        Assert.True(MediaOutputSpec.IsMp4Family(after.FormatName));
        Assert.True(after.MoovBeforeMdat);
        Assert.Equal(videoBefore, VideoStreamHash(result.Path));
    }

    [RequiresFfmpegFact("libx264")]
    public async Task MkvWithPcmAudio_ConvertsOnlyTheAudio()
    {
        var path = PathFor("downloaded.mkv");
        TestFfmpeg.Make([.. Source(), "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "pcm_s16le", "-shortest", path]);
        var videoBefore = VideoStreamHash(path);

        var result = await Finalize(path);

        AssertOutcome(MediaFinalizeOutcome.Optimized, result);
        Assert.EndsWith(".mp4", result.Path);
        var after = ProbeFile(result.Path);
        Assert.Equal("aac", after.AudioStreams.Single().CodecName);
        Assert.Equal(videoBefore, VideoStreamHash(result.Path));
    }

    [RequiresFfmpegFact("libx265")]
    public async Task HevcTaggedHev1_IsRetaggedHvc1()
    {
        var path = PathFor("downloaded.mp4");
        TestFfmpeg.Make([.. Source(), "-c:v", "libx265", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-x265-params", "log-level=error",
            "-tag:v", "hev1", "-c:a", "aac", "-shortest", "-movflags", "+faststart", path]);
        Assert.Equal("hev1", ProbeFile(path).PrimaryVideo!.CodecTag);

        var result = await Finalize(path);

        AssertOutcome(MediaFinalizeOutcome.Optimized, result);
        Assert.Equal("hvc1", ProbeFile(path).PrimaryVideo!.CodecTag);
    }

    [RequiresFfmpegFact]
    public async Task VideoOutsideSpec_IsLeftUnchanged()
    {
        var path = PathFor("downloaded.mp4");
        TestFfmpeg.Make([.. Source(), "-c:v", "mpeg4", "-c:a", "aac", "-shortest", path]);
        var hash = Sha(path);

        var result = await Finalize(path);

        AssertOutcome(MediaFinalizeOutcome.LeftUnchanged, result);
        Assert.Contains(result.Warnings, w => w.Contains("outside the spec"));
        Assert.Equal(hash, Sha(path));
    }

    [RequiresFfmpegFact("libx264")]
    public async Task SingleKeyframe_IsReportedAndStillFaststarted()
    {
        var path = PathFor("downloaded.mp4");
        TestFfmpeg.Make([.. Source(seconds: 32, fps: 5), "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-g", "100000",
            "-keyint_min", "100000", "-sc_threshold", "0", "-c:a", "aac", "-shortest", path]);

        var result = await Finalize(path);

        AssertOutcome(MediaFinalizeOutcome.Optimized, result);
        Assert.Contains(result.Warnings, w => w.Contains("keyframe"));
        Assert.True(ProbeFile(path).MoovBeforeMdat);
    }

    [RequiresFfmpegFact("libx264")]
    public async Task GbrColorSpace_IsFixedToBt709Losslessly()
    {
        var path = PathFor("gbr.mp4");
        TestFfmpeg.Make([.. Source(), "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
            "-bsf:v", "h264_metadata=matrix_coefficients=0", "-c:a", "aac", "-shortest", "-movflags", "+faststart", path]);
        Assert.Equal("gbr", ProbeFile(path).PrimaryVideo!.ColorSpace);

        var result = await Finalize(path);

        AssertOutcome(MediaFinalizeOutcome.Optimized, result);
        Assert.Contains(result.Changes, c => c.Contains("GBR"));
        var after = ProbeFile(path);
        Assert.Equal("bt709", after.PrimaryVideo!.ColorSpace);
        Assert.True(after.MoovBeforeMdat);
    }

    [RequiresFfmpegFact("libx264")]
    public async Task LowSampleRateAac_IsNormalizedTo48kHz()
    {
        var path = PathFor("lowsr.mp4");
        TestFfmpeg.Make([.. Source(), "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-ar", "22050", "-shortest", "-movflags", "+faststart", path]);
        Assert.Equal(22050, ProbeFile(path).AudioStreams.Single().SampleRate);
        var videoBefore = VideoStreamHash(path);

        var result = await Finalize(path);

        AssertOutcome(MediaFinalizeOutcome.Optimized, result);
        var after = ProbeFile(path);
        Assert.Equal(48000, after.AudioStreams.Single().SampleRate);
        Assert.Equal(videoBefore, VideoStreamHash(path));
    }

    [RequiresFfmpegFact("libx264")]
    public async Task AttachedCoverArt_IsStrippedLosslessly()
    {
        var cover = PathFor("cover.jpg");
        var path = PathFor("with-cover.mp4");
        TestFfmpeg.Make(["-f", "lavfi", "-i", "color=c=blue:s=64x64:d=1", "-frames:v", "1", cover]);
        TestFfmpeg.Make([.. Source(), "-i", cover,
            "-map", "0:v:0", "-map", "1:a:0", "-map", "2:v:0",
            "-c:v:0", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
            "-c:a:0", "aac", "-c:v:1", "mjpeg", "-disposition:v:1", "attached_pic",
            "-movflags", "+faststart", path]);
        var before = ProbeFile(path);
        Assert.NotNull(before.PrimaryVideo);
        Assert.Equal(1, before.AttachedPicCount);
        var videoBefore = VideoStreamHash(path);

        var result = await Finalize(path);

        AssertOutcome(MediaFinalizeOutcome.Optimized, result);
        Assert.Contains(result.Changes, c => c.Contains("cover-art"));
        var after = ProbeFile(path);
        Assert.Equal(0, after.AttachedPicCount);
        Assert.True(after.MoovBeforeMdat);
        Assert.Equal(videoBefore, VideoStreamHash(path));
    }

    [RequiresFfmpegFact]
    public async Task CorruptFile_IsLeftUnchanged()
    {
        var path = PathFor("downloaded.mp4");
        var bytes = RandomNumberGenerator.GetBytes(4096);
        await File.WriteAllBytesAsync(path, bytes);

        var result = await Finalize(path);

        AssertOutcome(MediaFinalizeOutcome.LeftUnchanged, result);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
    }
}
