using System.Buffers.Binary;
using System.Text;
using KariDownloads.Shared;

namespace KariDownloads.Tests;

/// <summary>Pure rules of the Cove media output spec: no FFmpeg needed.</summary>
public sealed class MediaOutputSpecTests
{
    private static MediaStreamInfo H264(int index = 0, string pix = "yuv420p") => new(index, "h264", "avc1", pix);
    private static MediaStreamInfo Aac(int index) => new(index, "aac", "mp4a", null);

    private static MediaProbe Probe(
        string format = "mov,mp4,m4a,3gp,3g2,mj2",
        MediaStreamInfo? video = null,
        IReadOnlyList<MediaStreamInfo>? audio = null,
        bool? moov = true,
        double? duration = 120,
        int? keyframes = 30)
        => new(format, duration, video ?? H264(), audio ?? [Aac(1)], moov, keyframes);

    private static byte[] Box(string type, int payload)
    {
        var box = new byte[8 + payload];
        BinaryPrimitives.WriteUInt32BigEndian(box, (uint)box.Length);
        Encoding.ASCII.GetBytes(type).CopyTo(box, 4);
        return box;
    }

    private static byte[] LargeBox(string type, int payload)
    {
        var box = new byte[16 + payload];
        BinaryPrimitives.WriteUInt32BigEndian(box, 1);
        Encoding.ASCII.GetBytes(type).CopyTo(box, 4);
        BinaryPrimitives.WriteUInt64BigEndian(box.AsSpan(8), (ulong)box.Length);
        return box;
    }

    private static bool? MoovFirst(params byte[][] boxes)
        => MediaOutputSpec.HasMoovBeforeMdat(new MemoryStream(boxes.SelectMany(b => b).ToArray()));

    [Fact]
    public void HasMoovBeforeMdat_ReadsTopLevelBoxOrder()
    {
        Assert.True(MoovFirst(Box("ftyp", 16), Box("moov", 40), Box("mdat", 100)));
        Assert.False(MoovFirst(Box("ftyp", 16), Box("mdat", 100), Box("moov", 40)));
        Assert.False(MoovFirst(Box("ftyp", 16), Box("free", 8), LargeBox("mdat", 64), Box("moov", 40)));
        Assert.Null(MoovFirst(Encoding.ASCII.GetBytes("<html>not a video</html>")));
        Assert.Null(MoovFirst());
    }

    [Fact]
    public void Plan_ConformantMp4_NeedsNothing()
    {
        var plan = MediaOutputSpec.Plan(Probe(), "clip.mp4");
        Assert.False(plan.NeedsRemux);
        Assert.Empty(plan.Changes);
        Assert.Empty(plan.Warnings);
    }

    [Fact]
    public void Plan_IndexAtEnd_NeedsFaststartOnly()
    {
        var plan = MediaOutputSpec.Plan(Probe(moov: false), "clip.mp4");
        Assert.True(plan.NeedsRemux);
        Assert.Contains(plan.Changes, c => c.Contains("faststart"));
        Assert.Empty(plan.TranscodeAudioIndexes);
        Assert.False(plan.HevcTag);
    }

    [Theory]
    [InlineData("mpegts", "clip.ts")]
    [InlineData("mpegts", "clip.mp4")]
    [InlineData("matroska,webm", "clip.mkv")]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", "clip.mov")]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", "clip.m4v")]
    public void Plan_NonMp4ContainerOrExtension_Remuxes(string format, string file)
    {
        var plan = MediaOutputSpec.Plan(Probe(format: format, moov: null), file);
        Assert.True(plan.NeedsRemux);
        Assert.Contains(plan.Changes, c => c.Contains("container to MP4"));
    }

    [Fact]
    public void Plan_H264GbrColorSpace_AddsBt709MetadataFilter()
    {
        var probe = Probe(video: new MediaStreamInfo(0, "h264", "avc1", "yuv420p", ColorSpace: "gbr"));
        var plan = MediaOutputSpec.Plan(probe, "clip.mp4");
        Assert.True(plan.NeedsRemux);
        Assert.Equal("h264_metadata=colour_primaries=1:transfer_characteristics=1:matrix_coefficients=1", plan.VideoBitstreamFilter);
        var args = string.Join(' ', MediaOutputSpec.BuildRemuxArguments("in.mp4", "out.mp4", probe, plan));
        Assert.Contains("-bsf:v h264_metadata=colour_primaries=1:transfer_characteristics=1:matrix_coefficients=1", args);
        Assert.DoesNotContain("-c:v", args);
    }

    [Fact]
    public void Plan_4kH264LevelBelow50_BumpsLevelTo51()
    {
        var probe = Probe(video: new MediaStreamInfo(0, "h264", "avc1", "yuv420p", Level: 40, Width: 3840, Height: 2160));
        var plan = MediaOutputSpec.Plan(probe, "clip.mp4");
        Assert.True(plan.NeedsRemux);
        Assert.Equal("h264_metadata=level=5.1", plan.VideoBitstreamFilter);
        var args = string.Join(' ', MediaOutputSpec.BuildRemuxArguments("in.mp4", "out.mp4", probe, plan));
        Assert.Contains("-bsf:v h264_metadata=level=5.1", args);
    }

    [Fact]
    public void Plan_AttachedCoverArt_TriggersRemuxToStrip()
    {
        var probe = new MediaProbe("mov,mp4,m4a,3gp,3g2,mj2", 120, H264(), [Aac(1)], true, 30, AttachedPicCount: 1);
        var plan = MediaOutputSpec.Plan(probe, "clip.mp4");
        Assert.True(plan.NeedsRemux);
        Assert.Contains(plan.Changes, c => c.Contains("cover-art"));
    }

    [Fact]
    public void Plan_SpoofedMpegTsMp4_AddsHardeningAndAdtsToAsc()
    {
        var probe = Probe(format: "mpegts", moov: null);
        var plan = MediaOutputSpec.Plan(probe, "spoofed.mp4");
        Assert.True(plan.NeedsRemux);
        Assert.True(plan.IsMpegTsInput);
        var args = string.Join(' ', MediaOutputSpec.BuildRemuxArguments("spoofed.mp4", "out.mp4", probe, plan));
        Assert.Contains("-probesize 50M -analyzeduration 30M -ss 0 -fflags +genpts+discardcorrupt -i spoofed.mp4", args);
        Assert.Contains("-bsf:a:0 aac_adtstoasc", args);
    }

    [Theory]
    [InlineData("HE-AAC", 2, 44100)]
    [InlineData("LC", 2, 22050)]
    [InlineData("LC", 8, 48000)]
    public void Plan_NonStandardAacLayout_TranscodesAudio(string profile, int channels, int sampleRate)
    {
        var probe = Probe(audio: [new MediaStreamInfo(1, "aac", "mp4a", null, Profile: profile, Channels: channels, SampleRate: sampleRate)]);
        var plan = MediaOutputSpec.Plan(probe, "clip.mp4");
        Assert.True(plan.NeedsRemux);
        Assert.Equal([0], plan.TranscodeAudioIndexes);
        var args = string.Join(' ', MediaOutputSpec.BuildRemuxArguments("in.mp4", "out.mp4", probe, plan));
        Assert.Contains("-c:a:0 aac", args);
        if (sampleRate is not (44100 or 48000))
            Assert.Contains("-ar:a:0 48000", args);
        if (channels is < 1 or > 6)
            Assert.Contains("-ac:a:0 2", args);
    }

    [Fact]
    public void Plan_HevcHev1_TagsAsHvc1()
    {
        var plan = MediaOutputSpec.Plan(Probe(video: new MediaStreamInfo(0, "hevc", "hev1", "yuv420p10le")), "clip.mp4");
        Assert.True(plan.NeedsRemux);
        Assert.True(plan.HevcTag);
        Assert.Contains(plan.Changes, c => c.Contains("hvc1"));
    }

    [Fact]
    public void Plan_HevcAlreadyHvc1_NeedsNothing()
        => Assert.False(MediaOutputSpec.Plan(Probe(video: new MediaStreamInfo(0, "hevc", "hvc1", "yuv420p")), "clip.mp4").NeedsRemux);

    [Fact]
    public void Plan_OnlyNonAacTracksAreConverted()
    {
        var plan = MediaOutputSpec.Plan(Probe(audio: [Aac(1), new MediaStreamInfo(2, "opus", null, null)]), "clip.mp4");
        Assert.True(plan.NeedsRemux);
        Assert.Equal([1], plan.TranscodeAudioIndexes);
    }

    [Theory]
    [InlineData("vp9", "yuv420p")]
    [InlineData("av1", "yuv420p")]
    [InlineData("mpeg4", "yuv420p")]
    [InlineData("h264", "yuv420p10le")]
    [InlineData("h264", "yuv444p")]
    public void Plan_VideoOutsideSpec_IsLeftUnchangedWithWarning(string codec, string pix)
    {
        var plan = MediaOutputSpec.Plan(Probe(video: new MediaStreamInfo(0, codec, null, pix), moov: false), "clip.mp4");
        Assert.False(plan.NeedsRemux);
        Assert.Contains(plan.Warnings, w => w.Contains("outside the spec"));
    }

    [Fact]
    public void Plan_NoVideo_IsLeftUnchanged()
    {
        var plan = MediaOutputSpec.Plan(new MediaProbe("mp3", 60, null, [new MediaStreamInfo(0, "mp3", null, null)], null, null), "song.mp4");
        Assert.False(plan.NeedsRemux);
        Assert.Contains(plan.Warnings, w => w.Contains("no video"));
    }

    [Fact]
    public void Plan_SingleKeyframe_WarnsButStillFixesWhatItCan()
    {
        var plan = MediaOutputSpec.Plan(Probe(moov: false, duration: 600, keyframes: 1), "clip.mp4");
        Assert.True(plan.NeedsRemux);
        Assert.Contains(plan.Warnings, w => w.Contains("keyframe"));
        Assert.Empty(MediaOutputSpec.Plan(Probe(duration: 10, keyframes: 1), "short.mp4").Warnings);
    }

    [Fact]
    public void BuildRemuxArguments_CopiesStreamsAndNeverReencodesVideo()
    {
        var probe = Probe(
            video: new MediaStreamInfo(2, "hevc", "hev1", "yuv420p"),
            audio: [Aac(0), new MediaStreamInfo(1, "vorbis", null, null)],
            moov: false);
        var plan = MediaOutputSpec.Plan(probe, "clip.mp4");
        var args = MediaOutputSpec.BuildRemuxArguments("in.mp4", "out.mp4", probe, plan);
        var line = string.Join(' ', args);

        Assert.Contains("-map 0:2", line);
        Assert.Contains("-map 0:a?", line);
        Assert.Contains("-c copy", line);
        Assert.Contains("-c:a:1 aac", line);
        Assert.DoesNotContain("-c:a:0 aac", line);
        Assert.Contains("-tag:v hvc1", line);
        Assert.Contains("-movflags +faststart", line);
        Assert.DoesNotContain("libx264", line);
        Assert.DoesNotContain("-c:v", line);
        Assert.Equal("out.mp4", args[^1]);
    }

    [Fact]
    public void ParseFfprobeJson_SkipsCoverArtAndBlankTags()
    {
        const string json = """
            {
              "streams": [
                { "index": 0, "codec_name": "mjpeg", "codec_type": "video", "codec_tag_string": "[0][0][0][0]", "disposition": { "attached_pic": 1 } },
                { "index": 1, "codec_name": "h264", "codec_type": "video", "codec_tag_string": "[27][0][0][0]", "pix_fmt": "yuv420p", "disposition": { "attached_pic": 0 } },
                { "index": 2, "codec_name": "aac", "codec_type": "audio", "codec_tag_string": "[15][0][0][0]" }
              ],
              "format": { "format_name": "mpegts", "duration": "12.345000" }
            }
            """;
        var probe = MediaOutputSpec.ParseFfprobeJson(json, moovBeforeMdat: null, keyframesInWindow: 4);

        Assert.Equal("mpegts", probe.FormatName);
        Assert.Equal(12.345, probe.DurationSeconds!.Value, 3);
        Assert.Equal(1, probe.PrimaryVideo!.Index);
        Assert.Null(probe.PrimaryVideo.CodecTag);
        Assert.Equal(1, probe.AttachedPicCount);
        Assert.Single(probe.AudioStreams);
        Assert.Equal(4, probe.KeyframesInWindow);
    }

    [Fact]
    public async Task Finalizer_WithoutFfmpeg_KeepsFileUntouched()
    {
        var dir = Directory.CreateTempSubdirectory("media-spec-");
        try
        {
            var path = Path.Combine(dir.FullName, "clip.mp4");
            byte[] bytes = [.. Box("ftyp", 16), .. Box("mdat", 32), .. Box("moov", 24)];
            await File.WriteAllBytesAsync(path, bytes);

            var result = await MediaFinalizer.FinalizeVideoAsync(path, Path.Combine(dir.FullName, "no-such-ffmpeg.exe"), host: null, CancellationToken.None);

            Assert.Equal(MediaFinalizeOutcome.LeftUnchanged, result.Outcome);
            Assert.Equal(path, result.Path);
            Assert.Contains(result.Warnings, w => w.Contains("FFmpeg"));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Finalizer_IgnoresNonVideoFiles()
    {
        var path = Path.GetTempFileName();
        try
        {
            var result = await MediaFinalizer.FinalizeVideoAsync(path, "ffmpeg", host: null, CancellationToken.None);
            Assert.Equal(MediaFinalizeOutcome.LeftUnchanged, result.Outcome);
            Assert.Equal(path, result.Path);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
