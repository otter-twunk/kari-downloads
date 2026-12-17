using System.Diagnostics;

namespace KariDownloads.Tests.Infrastructure;

/// <summary>
/// Locates a real FFmpeg for media-spec tests: <c>KARI_TEST_FFMPEG</c> (full path to ffmpeg), else <c>ffmpeg</c> on PATH.
/// On a Cove workstation: <c>$env:KARI_TEST_FFMPEG = "$env:COVE_HOME\ffmpeg\ffmpeg.exe"</c>. Without one the tests are skipped.
/// </summary>
internal static class TestFfmpeg
{
    private static readonly Lazy<string?> Located = new(Locate);
    private static readonly Dictionary<string, bool> EncoderCache = new(StringComparer.OrdinalIgnoreCase);

    public static string? Path => Located.Value;

    public static string FfprobePath
    {
        get
        {
            var exe = OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe";
            var dir = System.IO.Path.GetDirectoryName(Path);
            return string.IsNullOrEmpty(dir) ? exe : System.IO.Path.Combine(dir, exe);
        }
    }

    public static bool HasEncoder(string encoder)
    {
        if (Path is null)
            return false;
        lock (EncoderCache)
        {
            if (!EncoderCache.TryGetValue(encoder, out var has))
            {
                var (code, stdout, _) = Run(Path, ["-hide_banner", "-encoders"]);
                has = code == 0 && stdout.Split('\n').Any(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1) == encoder);
                EncoderCache[encoder] = has;
            }
            return has;
        }
    }

    /// <summary>Runs ffmpeg with the given arguments and fails the test on a non-zero exit.</summary>
    public static void Make(params string[] args)
    {
        var (code, _, stderr) = Run(Path!, ["-nostdin", "-y", "-v", "error", .. args]);
        Assert.True(code == 0, "ffmpeg fixture generation failed: " + stderr);
    }

    public static (int ExitCode, string StdOut, string StdErr) Run(string fileName, IEnumerable<string> args)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(fileName)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        foreach (var a in args)
            process.StartInfo.ArgumentList.Add(a);
        process.Start();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return (process.ExitCode, stdout.Result, stderr.Result);
    }

    private static string? Locate()
    {
        var candidates = new List<string>();
        var configured = Environment.GetEnvironmentVariable("KARI_TEST_FFMPEG");
        if (!string.IsNullOrWhiteSpace(configured))
            candidates.Add(configured.Trim().Trim('"'));
        candidates.Add(OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");

        foreach (var candidate in candidates)
        {
            try
            {
                if (Run(candidate, ["-version"]).ExitCode == 0)
                    return candidate;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // not found
            }
        }
        return null;
    }
}

/// <summary>A fact that is skipped when no FFmpeg (or the named encoder) is available.</summary>
public sealed class RequiresFfmpegFactAttribute : FactAttribute
{
    public RequiresFfmpegFactAttribute(string? encoder = null)
    {
        if (TestFfmpeg.Path is null)
            Skip = "FFmpeg not found; set KARI_TEST_FFMPEG to run media-spec fixture tests.";
        else if (encoder is not null && !TestFfmpeg.HasEncoder(encoder))
            Skip = $"FFmpeg build has no {encoder} encoder.";
    }
}
