using System.Diagnostics;
using System.Globalization;
using Cove.Plugins;

namespace KariDownloads.Shared;

internal enum MediaFinalizeOutcome
{
    /// <summary>The file already met the spec; it was not touched.</summary>
    AlreadyConformant,

    /// <summary>The file was remuxed (and verified) to meet the spec.</summary>
    Optimized,

    /// <summary>The file was kept exactly as downloaded (not video, outside the spec, no FFmpeg, or the fix failed).</summary>
    LeftUnchanged
}

internal sealed record MediaFinalizeResult(
    MediaFinalizeOutcome Outcome,
    string Path,
    IReadOnlyList<string> Changes,
    IReadOnlyList<string> Warnings)
{
    public string Summary => Outcome switch
    {
        MediaFinalizeOutcome.AlreadyConformant => "Video already meets the Cove media spec.",
        MediaFinalizeOutcome.Optimized => "Optimised video for playback: " + string.Join("; ", Changes) + ".",
        _ => "Kept video as downloaded" + (Warnings.Count > 0 ? ": " + Warnings[0] : ".")
    };
}

/// <summary>
/// Brings a downloaded video in line with <see cref="MediaOutputSpec"/> before it is handed to Cove:
/// probe, plan, remux into a temporary file, verify, then swap. Lossless only (stream copy, plus AAC for
/// non-AAC audio). Never fails a download: on any problem the original file is kept and a warning returned.
/// </summary>
internal static class MediaFinalizer
{
    private static readonly SemaphoreSlim Gate = new(2, 2);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan RemuxTimeout = TimeSpan.FromMinutes(30);
    private const long FreeSpaceHeadroomBytes = 512L * 1024 * 1024;

    /// <summary>
    /// The one way a downloader finishes a video download: brings the result's file in line with the spec, then
    /// returns the result with <see cref="DownloaderResult.LocalPath"/> and <see cref="DownloaderResult.OriginalFilename"/>
    /// following any extension change (e.g. <c>.ts</c> to <c>.mp4</c>). LocalPath may be a file name relative to
    /// <see cref="IDownloaderHost.TempDirectory"/> or an absolute path; the same form is returned. Reports
    /// "Completed download." at 100 % when done, so callers should not report 100 % themselves.
    /// DownloaderConformanceTests fails the build when a downloader returns a video result without this.
    /// </summary>
    public static async Task<DownloaderResult> CompleteVideoAsync(
        DownloaderResult result,
        IDownloaderHost host,
        string ffmpegPath,
        CancellationToken ct,
        string? requestUrl = null)
    {
        var rooted = System.IO.Path.IsPathRooted(result.LocalPath);
        var fullPath = rooted ? result.LocalPath : System.IO.Path.Combine(host.TempDirectory, result.LocalPath);

        var finalized = await FinalizeVideoAsync(fullPath, ffmpegPath, host, ct);
        if (result.InlineVideoMetadata is { } inlineMetadata)
            await KariDownloadsBridge.RecordInlineVideoMetadataAsync(inlineMetadata, ct, requestUrl);
        host.ReportProgress(100.0, "Completed download.");
        if (string.Equals(finalized.Path, fullPath, StringComparison.OrdinalIgnoreCase))
            return result;

        var extension = System.IO.Path.GetExtension(finalized.Path);
        return result with
        {
            LocalPath = rooted ? finalized.Path : System.IO.Path.GetRelativePath(host.TempDirectory, finalized.Path),
            OriginalFilename = string.IsNullOrEmpty(result.OriginalFilename)
                ? result.OriginalFilename
                : System.IO.Path.ChangeExtension(result.OriginalFilename, extension)
        };
    }

    public static async Task<MediaFinalizeResult> FinalizeVideoAsync(
        string path,
        string ffmpegPath,
        IDownloaderHost? host,
        CancellationToken ct,
        double progress = 97.0)
    {
        var result = await FinalizeCoreAsync(path, ffmpegPath, host, ct, progress);
        host?.ReportProgress(progress, result.Summary);
        return result;
    }

    private static async Task<MediaFinalizeResult> FinalizeCoreAsync(
        string path,
        string ffmpegPath,
        IDownloaderHost? host,
        CancellationToken ct,
        double progress)
    {
        if (!MediaOutputSpec.IsVideoFile(path) || !File.Exists(path))
            return Unchanged(path, "not a video file; left unchanged");

        var ffprobePath = ResolveFfprobe(ffmpegPath);
        if (!await IsRunnableAsync(ffmpegPath, ct) || !await IsRunnableAsync(ffprobePath, ct))
            return Unchanged(path, "FFmpeg/FFprobe not found; set the extension's ffmpegPath setting to enable playback optimisation");

        await Gate.WaitAsync(ct);
        try
        {
            host?.ReportProgress(progress, "Checking video against the Cove media spec...");
            var probe = await ProbeAsync(ffprobePath, path, ct);
            if (probe is null)
                return Unchanged(path, "FFprobe could not read the file; left unchanged");

            var plan = MediaOutputSpec.Plan(probe, path);
            if (!plan.NeedsRemux)
            {
                var conformant = probe.PrimaryVideo is not null && MediaOutputSpec.IsConformantVideo(probe.PrimaryVideo);
                return new MediaFinalizeResult(
                    conformant ? MediaFinalizeOutcome.AlreadyConformant : MediaFinalizeOutcome.LeftUnchanged, path, [], plan.Warnings);
            }

            var size = new FileInfo(path).Length;
            if (!HasFreeSpace(path, size + FreeSpaceHeadroomBytes))
                return new MediaFinalizeResult(MediaFinalizeOutcome.LeftUnchanged, path, [], [.. plan.Warnings, "not enough free disk space to remux; left unchanged"]);

            var directory = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!;
            var tempOutput = System.IO.Path.Combine(directory,
                System.IO.Path.GetFileNameWithoutExtension(path) + ".finalize-" + Guid.NewGuid().ToString("N") + ".mp4");
            try
            {
                host?.ReportProgress(progress, "Optimising video for playback: " + string.Join("; ", plan.Changes) + "...");
                var args = MediaOutputSpec.BuildRemuxArguments(path, tempOutput, probe, plan);
                var run = await RunAsync(ffmpegPath, args, RemuxTimeout, ct);
                if (run.ExitCode != 0 || !File.Exists(tempOutput) || new FileInfo(tempOutput).Length == 0)
                    return new MediaFinalizeResult(MediaFinalizeOutcome.LeftUnchanged, path, [], [.. plan.Warnings, "FFmpeg remux failed: " + Tail(run.StdErr)]);

                var verifyProblem = await VerifyAsync(ffprobePath, tempOutput, probe, plan, ct);
                if (verifyProblem is not null)
                    return new MediaFinalizeResult(MediaFinalizeOutcome.LeftUnchanged, path, [], [.. plan.Warnings, "remuxed file failed verification (" + verifyProblem + "); kept the original"]);

                var finalPath = Swap(path, tempOutput);
                return new MediaFinalizeResult(MediaFinalizeOutcome.Optimized, finalPath, plan.Changes, plan.Warnings);
            }
            finally
            {
                TryDelete(tempOutput);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Unchanged(path, "playback optimisation failed (" + ex.GetType().Name + ": " + ex.Message + "); left unchanged");
        }
        finally
        {
            Gate.Release();
        }
    }

    internal static string ResolveFfprobe(string ffmpegPath)
    {
        var exe = OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe";
        var directory = System.IO.Path.GetDirectoryName(ffmpegPath);
        if (!string.IsNullOrEmpty(directory))
        {
            var sibling = System.IO.Path.Combine(directory, exe);
            if (File.Exists(sibling))
                return sibling;
        }
        return exe;
    }

    internal static async Task<MediaProbe?> ProbeAsync(string ffprobePath, string path, CancellationToken ct)
    {
        var info = await RunAsync(ffprobePath,
            ["-v", "error", "-analyzeduration", "20000000", "-probesize", "20000000", "-print_format", "json", "-show_format", "-show_streams", path],
            ProbeTimeout, ct);
        if (info.ExitCode != 0 || string.IsNullOrWhiteSpace(info.StdOut))
            return null;

        bool? moov = null;
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            moov = MediaOutputSpec.HasMoovBeforeMdat(stream);
        }
        catch (IOException)
        {
        }

        var keyframes = await CountKeyframesAsync(ffprobePath, path, ct);
        try
        {
            return MediaOutputSpec.ParseFfprobeJson(info.StdOut, moov, keyframes);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static async Task<int?> CountKeyframesAsync(string ffprobePath, string path, CancellationToken ct)
    {
        var window = "%+" + MediaOutputSpec.KeyframeProbeWindowSeconds.ToString(CultureInfo.InvariantCulture);
        var run = await RunAsync(ffprobePath,
            ["-v", "error", "-select_streams", "V:0", "-read_intervals", window, "-show_entries", "packet=flags", "-of", "csv=p=0", path],
            ProbeTimeout, ct);
        if (run.ExitCode != 0)
            return null;
        return run.StdOut.Split('\n').Count(line => line.Contains('K'));
    }

    private static async Task<string?> VerifyAsync(string ffprobePath, string output, MediaProbe source, MediaFixPlan plan, CancellationToken ct)
    {
        var result = await ProbeAsync(ffprobePath, output, ct);
        if (result is null)
            return "unreadable";
        if (!MediaOutputSpec.IsMp4Family(result.FormatName))
            return "not MP4";
        if (result.MoovBeforeMdat != true)
            return "index not at the front";
        if (result.AttachedPicCount > 0)
            return "embedded cover art still present";
        if (result.PrimaryVideo is null
            || !string.Equals(Normalize(result.PrimaryVideo.CodecName), Normalize(source.PrimaryVideo?.CodecName), StringComparison.OrdinalIgnoreCase))
            return "video stream changed";
        if (result.AudioStreams.Count != source.AudioStreams.Count)
            return $"audio tracks {source.AudioStreams.Count} -> {result.AudioStreams.Count}";
        if (source.DurationSeconds is { } before && result.DurationSeconds is { } after)
        {
            var tolerance = plan.IsMpegTsInput
                ? Math.Max(12.0, before * 0.25)
                : Math.Max(1.0, before * 0.01);
            if (Math.Abs(before - after) > tolerance)
                return $"duration {before:0.##}s -> {after:0.##}s";
        }
        return null;
    }

    private static string? Normalize(string? codec) => MediaOutputSpec.IsHevc(codec) ? "hevc" : codec;

    private static string Swap(string original, string tempOutput)
    {
        var finalPath = System.IO.Path.ChangeExtension(original, ".mp4");
        if (string.Equals(System.IO.Path.GetFullPath(finalPath), System.IO.Path.GetFullPath(original), StringComparison.OrdinalIgnoreCase))
        {
            File.Move(tempOutput, original, overwrite: true);
            return original;
        }

        if (File.Exists(finalPath))
        {
            finalPath = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(finalPath)!,
                System.IO.Path.GetFileNameWithoutExtension(original) + "-" + Guid.NewGuid().ToString("N")[..8] + ".mp4");
        }

        File.Move(tempOutput, finalPath);
        TryDelete(original);
        return finalPath;
    }

    private static bool HasFreeSpace(string path, long required)
    {
        try
        {
            var root = System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(path));
            return string.IsNullOrEmpty(root) || new DriveInfo(root).AvailableFreeSpace >= required;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static async Task<bool> IsRunnableAsync(string binary, CancellationToken ct)
    {
        try
        {
            var run = await RunAsync(binary, ["-version"], TimeSpan.FromSeconds(15), ct);
            return run.ExitCode == 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunAsync(
        string fileName, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        foreach (var arg in args)
            process.StartInfo.ArgumentList.Add(arg);

        process.Start();
        var stdout = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeoutCts.Token);
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
            return (process.ExitCode, await stdout, await stderr);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch
            {
                // best effort
            }

            if (ct.IsCancellationRequested)
                throw;
            return (-1, "", "timed out after " + timeout);
        }
    }

    private static MediaFinalizeResult Unchanged(string path, string warning)
        => new(MediaFinalizeOutcome.LeftUnchanged, path, [], [warning]);

    private static string Tail(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= 300 ? trimmed : "..." + trimmed[^300..];
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
