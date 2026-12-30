using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;

namespace KariDownloads.Shared;

/// <summary>
/// "Cove media output v1": the shape every downloaded video should have before it is handed to Cove.
/// See MEDIA-OUTPUT-SPEC.md. Only lossless or cheap fixes are planned here; video is never re-encoded.
/// The codec rules mirror cove-apple-playback's MediaClassifier so both layers agree on "conformant".
/// </summary>
internal static class MediaOutputSpec
{
    public const string SpecVersion = "1";

    /// <summary>Files at least this long need more than one keyframe in the probed window.</summary>
    public const double SparseKeyframeMinDurationSeconds = 30;

    /// <summary>Seconds from the start of the file that the keyframe check reads.</summary>
    public const int KeyframeProbeWindowSeconds = 60;

    public static readonly IReadOnlySet<string> VideoFileExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mov", ".mkv", ".webm", ".ts", ".m2ts", ".mts", ".avi", ".flv", ".wmv"
    };

    private static readonly HashSet<string> Mp4FileExtensions = new(StringComparer.OrdinalIgnoreCase) { ".mp4" };

    private static readonly HashSet<string> TransportStreamExtensions = new(StringComparer.OrdinalIgnoreCase) { ".ts", ".m2ts", ".mts" };

    private static readonly HashSet<string> H264Codecs = new(StringComparer.OrdinalIgnoreCase) { "h264", "avc", "avc1" };

    private static readonly HashSet<string> HevcCodecs = new(StringComparer.OrdinalIgnoreCase) { "hevc", "h265", "hvc1", "hev1" };

    private static readonly HashSet<string> AudioCodecs = new(StringComparer.OrdinalIgnoreCase) { "aac", "mp4a" };

    private static readonly HashSet<string> Pix8Bit420 = new(StringComparer.OrdinalIgnoreCase) { "yuv420p", "yuvj420p", "nv12" };

    private static readonly HashSet<string> Pix10Bit420 = new(StringComparer.OrdinalIgnoreCase) { "yuv420p10le", "yuv420p10be", "p010le" };

    public static bool IsVideoFile(string path) => VideoFileExtensions.Contains(Path.GetExtension(path));

    public static bool IsMp4Family(string? formatName)
    {
        if (string.IsNullOrWhiteSpace(formatName))
            return false;
        foreach (var part in formatName.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part is "mp4" or "mov" or "m4v")
                return true;
        }
        return false;
    }

    public static bool IsMpegTs(string? formatName, string? filePath = null)
    {
        if (!string.IsNullOrWhiteSpace(filePath) && TransportStreamExtensions.Contains(Path.GetExtension(filePath)))
            return true;
        if (string.IsNullOrWhiteSpace(formatName))
            return false;
        foreach (var part in formatName.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Equals("mpegts", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static bool IsH264(string? codec) => !string.IsNullOrWhiteSpace(codec) && H264Codecs.Contains(codec.Trim());

    public static bool IsHevc(string? codec) => !string.IsNullOrWhiteSpace(codec) && HevcCodecs.Contains(codec.Trim());

    /// <summary>True when the video stream can be kept as is (stream copy) and still meet the spec.</summary>
    public static bool IsConformantVideo(MediaStreamInfo video)
    {
        var codec = video.CodecName?.Trim();
        if (string.IsNullOrEmpty(codec))
            return false;

        var pixFmt = video.PixelFormat?.Trim();
        if (H264Codecs.Contains(codec))
            return string.IsNullOrEmpty(pixFmt) || Pix8Bit420.Contains(pixFmt);
        if (HevcCodecs.Contains(codec))
            return string.IsNullOrEmpty(pixFmt) || Pix8Bit420.Contains(pixFmt) || Pix10Bit420.Contains(pixFmt);
        return false;
    }

    public static bool IsConformantAudio(MediaStreamInfo audio)
    {
        if (string.IsNullOrWhiteSpace(audio.CodecName) || !AudioCodecs.Contains(audio.CodecName.Trim()))
            return false;
        if (audio.SampleRate is { } sr && sr is not (44100 or 48000))
            return false;
        if (audio.Channels is { } ch && ch is < 1 or > 6)
            return false;
        if (!string.IsNullOrWhiteSpace(audio.Profile) && audio.Profile.Contains("HE-AAC", StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    /// <summary>Decides what (if anything) must change for <paramref name="probe"/> to meet the spec.</summary>
    public static MediaFixPlan Plan(MediaProbe probe, string filePath)
    {
        var warnings = new List<string>();
        var video = probe.PrimaryVideo;
        if (video is null)
            return MediaFixPlan.Leave("no video stream found; file left unchanged");

        if (probe.DurationSeconds is >= SparseKeyframeMinDurationSeconds && probe.KeyframesInWindow is <= 1)
        {
            warnings.Add(
                $"only {probe.KeyframesInWindow} keyframe in the first {KeyframeProbeWindowSeconds}s; seeking and Cove " +
                "preview generation may fail (needs a re-encode, which downloads never do)");
        }

        if (!IsConformantVideo(video))
        {
            warnings.Insert(0,
                $"video is {Describe(video)}, outside the spec (H.264 8-bit 4:2:0 or HEVC 8/10-bit 4:2:0); " +
                "left unchanged so Cove can transcode it for playback");
            return new MediaFixPlan([], [], NeedsRemux: false, HevcTag: false, warnings);
        }

        var changes = new List<string>();
        var isMpegTs = IsMpegTs(probe.FormatName, filePath);
        var container = IsMp4Family(probe.FormatName) && Mp4FileExtensions.Contains(Path.GetExtension(filePath));
        if (!container)
            changes.Add($"remux {probe.FormatName ?? "unknown"} container to MP4");
        else if (probe.MoovBeforeMdat == false)
            changes.Add("move MP4 index (moov) to the front (faststart)");

        if (probe.AttachedPicCount > 0)
            changes.Add("strip embedded cover-art stream");

        var hevcTag = IsHevc(video.CodecName) && !string.Equals(video.CodecTag, "hvc1", StringComparison.OrdinalIgnoreCase);
        if (hevcTag)
            changes.Add($"tag HEVC as hvc1 (was {video.CodecTag ?? "unknown"})");

        string? videoBsf = null;
        if (IsH264(video.CodecName))
        {
            var bsfParts = new List<string>();
            var pixFmt = video.PixelFormat?.Trim();
            if (string.Equals(video.ColorSpace, "gbr", StringComparison.OrdinalIgnoreCase)
                && (string.IsNullOrEmpty(pixFmt) || pixFmt.StartsWith("yuv", StringComparison.OrdinalIgnoreCase)))
            {
                bsfParts.Add("colour_primaries=1:transfer_characteristics=1:matrix_coefficients=1");
                changes.Add("fix invalid GBR color matrix to BT.709");
            }

            var maxDim = Math.Max(video.Width ?? 0, video.Height ?? 0);
            if (maxDim >= 3840 && video.Level is > 0 and < 50)
            {
                bsfParts.Add("level=5.1");
                changes.Add($"bump 4K H.264 level from {(video.Level.Value / 10.0).ToString("0.0", CultureInfo.InvariantCulture)} to 5.1");
            }

            if (bsfParts.Count > 0)
                videoBsf = "h264_metadata=" + string.Join(':', bsfParts);
        }

        var transcodeAudio = new List<int>();
        for (var i = 0; i < probe.AudioStreams.Count; i++)
        {
            if (!IsConformantAudio(probe.AudioStreams[i]))
            {
                transcodeAudio.Add(i);
                changes.Add($"convert audio track {i + 1} ({DescribeAudio(probe.AudioStreams[i])}) to AAC");
            }
        }

        return new MediaFixPlan(
            changes,
            transcodeAudio,
            NeedsRemux: changes.Count > 0,
            hevcTag,
            warnings,
            VideoBitstreamFilter: videoBsf,
            IsMpegTsInput: isMpegTs);
    }

    /// <summary>
    /// ffmpeg arguments for a planned fix: copies the video and every conformant audio track bit for bit,
    /// converts only the planned audio tracks, drops subtitle/data/cover-art streams, and writes faststart MP4.
    /// </summary>
    public static IReadOnlyList<string> BuildRemuxArguments(string inputPath, string outputPath, MediaProbe probe, MediaFixPlan plan)
    {
        var video = probe.PrimaryVideo ?? throw new InvalidOperationException("No video stream to remux.");
        var args = new List<string> { "-nostdin", "-y", "-v", "error" };

        if (plan.IsMpegTsInput)
        {
            args.AddRange([
                "-probesize", "50M",
                "-analyzeduration", "30M",
                "-ss", "0",
                "-fflags", "+genpts+discardcorrupt"
            ]);
        }

        args.AddRange([
            "-i", inputPath,
            "-map", "0:" + video.Index.ToString(CultureInfo.InvariantCulture),
            "-map", "0:a?",
            "-map_metadata", "0",
            "-c", "copy"
        ]);

        var transcodeSet = plan.TranscodeAudioIndexes.ToHashSet();
        foreach (var audioIndex in plan.TranscodeAudioIndexes)
        {
            var n = audioIndex.ToString(CultureInfo.InvariantCulture);
            args.AddRange(["-c:a:" + n, "aac", "-b:a:" + n, "192k"]);
            if (audioIndex >= 0 && audioIndex < probe.AudioStreams.Count)
            {
                var audio = probe.AudioStreams[audioIndex];
                if (audio.SampleRate is { } sr && sr is not (44100 or 48000))
                    args.AddRange(["-ar:a:" + n, "48000"]);
                if (audio.Channels is { } ch && ch is < 1 or > 6)
                    args.AddRange(["-ac:a:" + n, "2"]);
            }
        }

        if (plan.IsMpegTsInput)
        {
            for (var i = 0; i < probe.AudioStreams.Count; i++)
            {
                if (!transcodeSet.Contains(i)
                    && !string.IsNullOrWhiteSpace(probe.AudioStreams[i].CodecName)
                    && AudioCodecs.Contains(probe.AudioStreams[i].CodecName!.Trim()))
                {
                    args.AddRange(["-bsf:a:" + i.ToString(CultureInfo.InvariantCulture), "aac_adtstoasc"]);
                }
            }
        }

        if (plan.HevcTag)
            args.AddRange(["-tag:v", "hvc1"]);

        if (!string.IsNullOrWhiteSpace(plan.VideoBitstreamFilter))
            args.AddRange(["-bsf:v", plan.VideoBitstreamFilter]);

        args.AddRange(["-sn", "-dn", "-movflags", "+faststart", "-f", "mp4", outputPath]);
        return args;
    }

    /// <summary>
    /// Reads top-level ISO BMFF boxes. True when <c>moov</c> precedes <c>mdat</c>, false when <c>mdat</c> comes first,
    /// null when neither is found (not an MP4/MOV file, or truncated).
    /// </summary>
    public static bool? HasMoovBeforeMdat(Stream stream)
    {
        if (!stream.CanSeek)
            return null;

        Span<byte> header = stackalloc byte[8];
        Span<byte> largeSize = stackalloc byte[8];
        long position = 0;
        var length = stream.Length;

        while (position + 8 <= length)
        {
            stream.Position = position;
            if (stream.Read(header) != 8)
                return null;

            long size = BinaryPrimitives.ReadUInt32BigEndian(header[..4]);
            var type = header[4..8];
            var headerLength = 8;
            if (size == 1)
            {
                if (stream.Read(largeSize) != 8)
                    return null;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(largeSize);
                headerLength = 16;
            }
            else if (size == 0)
            {
                size = length - position;
            }

            if (type.SequenceEqual("moov"u8))
                return true;
            if (type.SequenceEqual("mdat"u8))
                return false;
            if (size < headerLength)
                return null;

            position += size;
        }

        return null;
    }

    /// <summary>Parses <c>ffprobe -print_format json -show_format -show_streams</c> output.</summary>
    public static MediaProbe ParseFfprobeJson(string json, bool? moovBeforeMdat, int? keyframesInWindow)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string? formatName = null;
        double? duration = null;
        if (root.TryGetProperty("format", out var format))
        {
            formatName = GetString(format, "format_name");
            duration = ParseDouble(GetString(format, "duration"));
        }

        MediaStreamInfo? primaryVideo = null;
        var audio = new List<MediaStreamInfo>();
        var attachedPicCount = 0;
        double? videoDuration = null;
        if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in streams.EnumerateArray())
            {
                var type = GetString(s, "codec_type");
                var info = new MediaStreamInfo(
                    s.TryGetProperty("index", out var idx) && idx.TryGetInt32(out var i) ? i : -1,
                    GetString(s, "codec_name"),
                    NormalizeTag(GetString(s, "codec_tag_string")),
                    GetString(s, "pix_fmt"),
                    Profile: GetString(s, "profile"),
                    Level: GetInt(s, "level"),
                    ColorSpace: GetString(s, "color_space"),
                    Width: GetInt(s, "width"),
                    Height: GetInt(s, "height"),
                    Channels: GetInt(s, "channels"),
                    SampleRate: GetInt(s, "sample_rate"));

                var attachedPic = s.TryGetProperty("disposition", out var disposition)
                    && disposition.TryGetProperty("attached_pic", out var ap)
                    && ap.ValueKind == JsonValueKind.Number && ap.GetInt32() == 1;

                if (attachedPic)
                {
                    attachedPicCount++;
                }
                else if (type == "video" && primaryVideo is null)
                {
                    primaryVideo = info;
                    videoDuration = ParseDouble(GetString(s, "duration"));
                }
                else if (type == "audio")
                {
                    audio.Add(info);
                }
            }
        }

        return new MediaProbe(formatName, duration ?? videoDuration, primaryVideo, audio, moovBeforeMdat, keyframesInWindow, attachedPicCount);
    }

    private static string Describe(MediaStreamInfo s)
        => string.Join(' ', new[] { s.CodecName ?? "unknown codec", s.PixelFormat }.Where(v => !string.IsNullOrWhiteSpace(v)));

    private static string DescribeAudio(MediaStreamInfo s)
    {
        var parts = new List<string> { s.CodecName ?? "unknown" };
        if (!string.IsNullOrWhiteSpace(s.Profile) && s.Profile.Contains("HE-AAC", StringComparison.OrdinalIgnoreCase))
            parts.Add(s.Profile);
        if (s.SampleRate is { } sr && sr is not (44100 or 48000))
            parts.Add($"{sr}Hz");
        if (s.Channels is { } ch && ch is < 1 or > 6)
            parts.Add($"{ch}ch");
        return string.Join(' ', parts);
    }

    // ffprobe prints "[0][0][0][0]" for streams without a FourCC (e.g. MPEG-TS); treat that as no tag.
    private static string? NormalizeTag(string? tag)
        => string.IsNullOrWhiteSpace(tag) || tag.StartsWith('[') ? null : tag.Trim();

    private static string? GetString(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? GetInt(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
            return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n))
            return n;
        if (value.ValueKind == JsonValueKind.String
            && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return null;
    }

    private static double? ParseDouble(string? value)
        => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
}

internal sealed record MediaStreamInfo(
    int Index,
    string? CodecName,
    string? CodecTag,
    string? PixelFormat,
    string? Profile = null,
    int? Level = null,
    string? ColorSpace = null,
    int? Width = null,
    int? Height = null,
    int? Channels = null,
    int? SampleRate = null);

internal sealed record MediaProbe(
    string? FormatName,
    double? DurationSeconds,
    MediaStreamInfo? PrimaryVideo,
    IReadOnlyList<MediaStreamInfo> AudioStreams,
    bool? MoovBeforeMdat,
    int? KeyframesInWindow,
    int AttachedPicCount = 0);

internal sealed record MediaFixPlan(
    IReadOnlyList<string> Changes,
    IReadOnlyList<int> TranscodeAudioIndexes,
    bool NeedsRemux,
    bool HevcTag,
    IReadOnlyList<string> Warnings,
    string? VideoBitstreamFilter = null,
    bool IsMpegTsInput = false)
{
    public static MediaFixPlan Leave(string warning) => new([], [], false, false, [warning]);
}
