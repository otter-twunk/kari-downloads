using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace KariDownloads.Shared.Access;

internal sealed class PrivateCookieLease : IAsyncDisposable
{
    public string DirectoryPath { get; }
    public string FilePath { get; }

    private PrivateCookieLease(string directoryPath)
    {
        DirectoryPath = directoryPath;
        FilePath = Path.Combine(directoryPath, "cookies.txt");
    }

    public static string GetDefaultPrivateRoot()
    {
        var baseDir = OperatingSystem.IsWindows()
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : (Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR")
               ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "xdg-runtime"));
        if (string.IsNullOrWhiteSpace(baseDir))
            baseDir = Path.GetTempPath();
        return Path.Combine(baseDir, "KariDownloads", "private-leases");
    }

    public static async Task<PrivateCookieLease> CreateAsync(
        string? privateRoot,
        string content,
        CancellationToken ct)
    {
        var root = string.IsNullOrWhiteSpace(privateRoot) ? GetDefaultPrivateRoot() : privateRoot;
        EnsurePrivateDirectory(root);
        SweepStaleLeases(root, TimeSpan.FromMinutes(15));

        var leaseDir = Path.Combine(root, Guid.NewGuid().ToString("N"));
        EnsurePrivateDirectory(leaseDir);

        var lease = new PrivateCookieLease(leaseDir);
        try
        {
            await using var stream = new FileStream(
                lease.FilePath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                useAsync: true);
            var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content);
            await stream.WriteAsync(bytes, ct);

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(lease.FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            return lease;
        }
        catch
        {
            try { Directory.Delete(leaseDir, recursive: true); } catch { }
            throw;
        }
    }

    public ValueTask DisposeAsync()
    {
        try
        {
            if (Directory.Exists(DirectoryPath))
                Directory.Delete(DirectoryPath, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup; stale leases are also swept on next lease creation.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup.
        }

        return ValueTask.CompletedTask;
    }

    private static void EnsurePrivateDirectory(string dir)
    {
        Directory.CreateDirectory(dir);
        if (OperatingSystem.IsWindows())
        {
            var info = new DirectoryInfo(dir);
            var sec = new DirectorySecurity();
            sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            var currentUser = WindowsIdentity.GetCurrent().User;
            if (currentUser != null)
            {
                sec.AddAccessRule(new FileSystemAccessRule(
                    currentUser,
                    FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow));
                info.SetAccessControl(sec);
            }
        }
        else
        {
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static void SweepStaleLeases(string root, TimeSpan maxAge)
    {
        try
        {
            var cutoff = DateTime.UtcNow - maxAge;
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                var info = new DirectoryInfo(dir);
                if (info.CreationTimeUtc < cutoff)
                {
                    try { info.Delete(recursive: true); } catch { }
                }
            }
        }
        catch
        {
            // Best-effort orphan sweep.
        }
    }
}

internal sealed record ProcessExecutionResult(int ExitCode, string StandardOutput, string StandardError);

internal static class SafeProcessRunner
{
    private const int DefaultMaxOutputChars = 2 * 1024 * 1024;

    private static readonly string[] StrippedEnvVars =
    [
        "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy",
        "PYTHONPATH", "PYTHONSTARTUP", "PYTHONHOME"
    ];

    public static async Task<ProcessExecutionResult> RunAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        TimeSpan timeout,
        CancellationToken ct,
        int maxOutputChars = DefaultMaxOutputChars)
    {
        Directory.CreateDirectory(workingDirectory);

        var psi = new ProcessStartInfo
        {
            FileName = executablePath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (var name in StrippedEnvVars)
            psi.Environment.Remove(name);

        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = psi };
        if (!process.Start())
            throw new InvalidOperationException("EXTERNAL_PROCESS_START_FAILED");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        var stdoutTask = ReadBoundedStreamAsync(process.StandardOutput, maxOutputChars, timeoutCts.Token);
        var stderrTask = ReadBoundedStreamAsync(process.StandardError, 64 * 1024, timeoutCts.Token);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            return new ProcessExecutionResult(process.ExitCode, stdout, stderr);
        }
        catch
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            try { await process.WaitForExitAsync(CancellationToken.None); } catch { }
            throw;
        }
    }

    private static async Task<string> ReadBoundedStreamAsync(StreamReader reader, int maxChars, CancellationToken ct)
    {
        var buffer = new char[4096];
        var sb = new StringBuilder();
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
        {
            if (sb.Length + read > maxChars)
                throw new InvalidDataException("EXTERNAL_OUTPUT_LIMIT");
            sb.Append(buffer, 0, read);
        }
        return sb.ToString();
    }
}

internal static class YtDlpCommandBuilder
{
    private static readonly HashSet<string> AllowedHeaderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "User-Agent", "Referer", "Origin", "Accept", "Accept-Language"
    };

    public static IReadOnlyList<string> BuildResolveArgs(
        string extractorPattern,
        Uri pageUri,
        string? cookieFilePath,
        string? userAgent)
    {
        if (extractorPattern is not ("twitter.*" or "thisvid.*"))
            throw new ArgumentException("EXTRACTOR_NOT_APPROVED");

        var args = new List<string>
        {
            "--ignore-config",
            "--no-cookies-from-browser",
            "--no-warnings",
            "--skip-download",
            "--dump-single-json",
            "--socket-timeout", "20",
            "--retries", "0",
            "--use-extractors", extractorPattern
        };

        if (!string.IsNullOrWhiteSpace(cookieFilePath))
            args.AddRange(["--cookies", cookieFilePath]);
        else
            args.Add("--no-cookies");

        if (!string.IsNullOrWhiteSpace(userAgent) && userAgent.Length <= 512 && !userAgent.Any(char.IsControl))
            args.AddRange(["--user-agent", userAgent]);

        args.AddRange(["--", pageUri.AbsoluteUri]);
        return args;
    }

    public static IReadOnlyDictionary<string, string> ParseSafeHeaders(JsonElement formatElement, Uri pageUri)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!formatElement.TryGetProperty("http_headers", out var headers) ||
            headers.ValueKind != JsonValueKind.Object)
        {
            return result;
        }

        foreach (var prop in headers.EnumerateObject())
        {
            if (!AllowedHeaderNames.Contains(prop.Name) || prop.Value.ValueKind != JsonValueKind.String)
                continue;

            var value = prop.Value.GetString();
            if (string.IsNullOrEmpty(value) || value.Length > 8192 || value.Any(char.IsControl))
                continue;

            if (prop.Name.Equals("Referer", StringComparison.OrdinalIgnoreCase))
            {
                var safeRef = EffectiveHeaders.SanitizeReferer(value, pageUri);
                if (safeRef != null)
                    result["Referer"] = safeRef;
            }
            else
            {
                result[prop.Name] = value;
            }
        }

        return result;
    }

    public static AccessFailure ClassifyStderr(string siteKey, string host, string? stderr)
    {
        var s = stderr ?? string.Empty;
        if (s.Contains("HTTP Error 429", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("HTTP 429", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("rate limit", StringComparison.OrdinalIgnoreCase))
        {
            return new AccessFailure(siteKey, host, AccessKind.RateLimited, "RATE_LIMITED",
                DateTimeOffset.UtcNow + AccessClassifier.DefaultRateLimitWindow, 429);
        }

        if (s.Contains("log in", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("login", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("Nsfw", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("authentication", StringComparison.OrdinalIgnoreCase))
        {
            return new AccessFailure(siteKey, host, AccessKind.LoginRequired, "LOGIN_REQUIRED");
        }

        if (s.Contains("private", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("protected", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("following", StringComparison.OrdinalIgnoreCase))
        {
            return new AccessFailure(siteKey, host, AccessKind.PermissionDenied, "PERMISSION_DENIED");
        }

        if (s.Contains("age", StringComparison.OrdinalIgnoreCase))
            return new AccessFailure(siteKey, host, AccessKind.AgeVerificationRequired, "AGE_VERIFICATION_REQUIRED");

        if (s.Contains("No status found", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("deleted", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("suspended", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("HTTP Error 404", StringComparison.OrdinalIgnoreCase))
        {
            return new AccessFailure(siteKey, host, AccessKind.ContentUnavailable, "CONTENT_UNAVAILABLE");
        }

        return new AccessFailure(siteKey, host, AccessKind.ExtractorChanged, "EXTERNAL_RESOLVER_FAILED");
    }
}
