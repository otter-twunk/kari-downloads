using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.RegularExpressions;
using Cove.Plugins;

namespace KariDownloads.Shared;

/// <summary>
/// Shared high-throughput HLS downloader for Cove <see cref="IDownloaderProvider"/> extensions.
/// Fetches master/media playlists via <see cref="HttpClient"/>, tracks redirected base URIs for
/// relative paths, detects direct MP4 payloads without extra round trips, downloads MPEG-TS segments
/// using a bounded sliding-window concurrent worker pool with ordered disk flushing and retries,
/// and automatically falls back to FFmpeg for encrypted/fMP4/byterange or CDN-restricted playlists.
/// </summary>
internal static class HlsDownloadHelper
{
    public const int DefaultMaxConcurrency = 6;

    private static readonly Regex ResolutionRegex = new(
        @"RESOLUTION\s*=\s*(?<w>\d+)x(?<h>\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BandwidthRegex = new(
        @"BANDWIDTH\s*=\s*(?<bw>\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex NameRegex = new(
        @"NAME\s*=\s*""(?<name>[^""]+)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FfmpegTimeRegex = new(
        @"time=(?<hours>\d{2}):(?<mins>\d{2}):(?<secs>\d{2}(?:\.\d+)?)",
        RegexOptions.Compiled);

    private static readonly ConcurrentDictionary<string, bool> FfmpegAvailabilityCache = new(StringComparer.OrdinalIgnoreCase);

    internal sealed record HlsVariant(
        string Url,
        int? Height,
        long? Bandwidth,
        string? Name);

    internal sealed record ParsedMediaPlaylist(
        List<string> SegmentUrls,
        double? TotalDurationSeconds,
        bool RequiresFfmpegDemux);

    public static async Task<string> DownloadHlsAsync(
        HttpClient client,
        string playlistUrl,
        string destinationTsPath,
        IDownloaderHost host,
        IReadOnlyDictionary<string, string>? headers = null,
        string? qualityId = null,
        int? maxHeight = null,
        string? ffmpegBinary = null,
        int maxConcurrency = DefaultMaxConcurrency,
        double progressStart = 12.0,
        double progressEnd = 92.0,
        Func<string, HttpRequestMessage>? createSegmentRequest = null,
        string? progressLabel = null,
        CancellationToken ct = default)
    {
        var directory = Path.GetDirectoryName(destinationTsPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var effectiveHeaders = BuildEffectiveHeaders(headers);
        var activePlaylistUrl = playlistUrl;
        double? totalDurationSeconds = null;

        try
        {
            string playlistText;
            using (var initialReq = CreateRequest(playlistUrl, effectiveHeaders))
            using (var initialResp = await client.SendAsync(initialReq, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                initialResp.EnsureSuccessStatusCode();
                if (initialResp.RequestMessage?.RequestUri is { IsAbsoluteUri: true } finalUri)
                    activePlaylistUrl = finalUri.AbsoluteUri;

                var contentType = initialResp.Content.Headers.ContentType?.MediaType;
                var contentLength = initialResp.Content.Headers.ContentLength;
                await using var respStream = await initialResp.Content.ReadAsStreamAsync(ct);

                var peekBuffer = new byte[512];
                var peekRead = await ReadPrefixAsync(respStream, peekBuffer, ct);

                if (IsDirectVideoResponse(contentType, peekBuffer.AsSpan(0, peekRead)))
                {
                    var directMp4Path = Path.ChangeExtension(destinationTsPath, ".mp4");
                    await StreamDirectVideoAsync(
                        respStream,
                        peekBuffer,
                        peekRead,
                        contentLength,
                        directMp4Path,
                        progressStart,
                        progressEnd,
                        host,
                        ct);
                    return directMp4Path;
                }

                using var ms = new MemoryStream(Math.Max(peekRead, 4096));
                if (peekRead > 0)
                    ms.Write(peekBuffer, 0, peekRead);
                await respStream.CopyToAsync(ms, ct);
                playlistText = Encoding.UTF8.GetString(ms.ToArray());
            }

            if (playlistText.Contains("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
            {
                var variants = ParseVariants(playlistText, activePlaylistUrl);
                var bestVariant = SelectVariant(variants, qualityId, maxHeight);
                if (bestVariant != null)
                {
                    var (variantText, variantFinalUrl) = await FetchTextWithRetryAsync(client, bestVariant.Url, effectiveHeaders, ct);
                    activePlaylistUrl = variantFinalUrl;
                    playlistText = variantText;
                }
            }

            var mediaPlaylist = ParseMediaPlaylist(playlistText, activePlaylistUrl);
            totalDurationSeconds = mediaPlaylist.TotalDurationSeconds;

            if (mediaPlaylist.SegmentUrls.Count > 0 && !mediaPlaylist.RequiresFfmpegDemux)
            {
                return await DownloadSegmentsConcurrentAsync(
                    client,
                    mediaPlaylist.SegmentUrls,
                    destinationTsPath,
                    effectiveHeaders,
                    maxConcurrency,
                    progressStart,
                    progressEnd,
                    createSegmentRequest,
                    progressLabel,
                    host,
                    ct);
            }

            if (mediaPlaylist.SegmentUrls.Count == 0 && string.IsNullOrWhiteSpace(ffmpegBinary))
                throw new InvalidOperationException($"HLS playlist contained no downloadable segments: {activePlaylistUrl}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            throw;
        }
        catch
        {
            if (string.IsNullOrWhiteSpace(ffmpegBinary) || !IsFfmpegAvailable(ffmpegBinary))
                throw;

            activePlaylistUrl = playlistUrl;
        }

        if (string.IsNullOrWhiteSpace(ffmpegBinary) || !IsFfmpegAvailable(ffmpegBinary))
            throw new InvalidOperationException($"HLS playlist requires FFmpeg demuxing, but FFmpeg is unavailable: {activePlaylistUrl}");

        var fallbackMp4Path = Path.ChangeExtension(destinationTsPath, ".mp4");
        return await DownloadWithFfmpegAsync(
            ffmpegBinary,
            activePlaylistUrl,
            fallbackMp4Path,
            totalDurationSeconds,
            effectiveHeaders,
            progressStart,
            progressEnd,
            progressLabel,
            host,
            ct);
    }

    internal static bool IsDirectVideoResponse(string? contentType, ReadOnlySpan<byte> prefix)
    {
        if (!string.IsNullOrWhiteSpace(contentType))
        {
            if (contentType.Equals("video/mp4", StringComparison.OrdinalIgnoreCase)
                || contentType.Equals("video/quicktime", StringComparison.OrdinalIgnoreCase)
                || contentType.Equals("video/x-m4v", StringComparison.OrdinalIgnoreCase)
                || contentType.Equals("video/webm", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (prefix.Length >= 8)
        {
            var looksLikeM3u8 = prefix[0] == (byte)'#'
                && prefix[1] == (byte)'E'
                && prefix[2] == (byte)'X'
                && prefix[3] == (byte)'T';
            var hasFtyp = prefix[4] == (byte)'f'
                && prefix[5] == (byte)'t'
                && prefix[6] == (byte)'y'
                && prefix[7] == (byte)'p';
            if (!looksLikeM3u8 && hasFtyp)
                return true;
        }

        return false;
    }

    internal static List<HlsVariant> ParseVariants(string masterPlaylist, string baseUrl)
    {
        var variants = new List<HlsVariant>();
        if (string.IsNullOrWhiteSpace(masterPlaylist) || !Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri))
            return variants;

        var lines = masterPlaylist.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (!line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.OrdinalIgnoreCase))
                continue;

            int? height = null;
            var resMatch = ResolutionRegex.Match(line);
            if (resMatch.Success && int.TryParse(resMatch.Groups["h"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedH))
                height = parsedH;

            long? bandwidth = null;
            var bwMatch = BandwidthRegex.Match(line);
            if (bwMatch.Success && long.TryParse(bwMatch.Groups["bw"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedBw))
                bandwidth = parsedBw;

            var nameMatch = NameRegex.Match(line);
            var name = nameMatch.Success ? nameMatch.Groups["name"].Value : null;

            string? uriLine = null;
            for (var j = i + 1; j < lines.Length; j++)
            {
                if (lines[j].StartsWith('#'))
                    continue;
                uriLine = lines[j];
                i = j;
                break;
            }

            if (!string.IsNullOrWhiteSpace(uriLine) && Uri.TryCreate(baseUri, uriLine, out var resolved))
                variants.Add(new HlsVariant(resolved.AbsoluteUri, height, bandwidth, name));
        }

        return variants;
    }

    internal static HlsVariant? SelectVariant(IReadOnlyList<HlsVariant> variants, string? qualityId, int? maxHeight)
    {
        if (variants.Count == 0)
            return null;

        if (!string.IsNullOrWhiteSpace(qualityId))
        {
            var requestedHeight = TryParseHeight(qualityId);
            var exact = variants
                .Where(v => (!string.IsNullOrWhiteSpace(v.Name) && string.Equals(v.Name, qualityId, StringComparison.OrdinalIgnoreCase))
                    || (v.Height != null && string.Equals($"hls-{v.Height}p", qualityId, StringComparison.OrdinalIgnoreCase))
                    || (requestedHeight != null && v.Height == requestedHeight))
                .OrderByDescending(v => v.Bandwidth ?? 0)
                .FirstOrDefault();
            if (exact != null)
                return exact;
        }

        var candidates = variants.AsEnumerable();
        if (maxHeight is > 0)
        {
            var withinLimit = candidates.Where(v => v.Height == null || v.Height <= maxHeight.Value).ToList();
            if (withinLimit.Count > 0)
                candidates = withinLimit;
        }

        return candidates
            .OrderByDescending(v => v.Height ?? 0)
            .ThenByDescending(v => v.Bandwidth ?? 0)
            .FirstOrDefault();
    }

    internal static ParsedMediaPlaylist ParseMediaPlaylist(string mediaPlaylist, string baseUrl)
    {
        var segments = new List<string>();
        double totalDuration = 0;
        var hasDuration = false;
        var requiresFfmpeg = false;

        if (string.IsNullOrWhiteSpace(mediaPlaylist) || !Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri))
            return new ParsedMediaPlaylist(segments, null, false);

        var lines = mediaPlaylist.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var line in lines)
        {
            if (line.StartsWith('#'))
            {
                if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
                {
                    var durPart = line["#EXTINF:".Length..];
                    var commaIdx = durPart.IndexOf(',');
                    if (commaIdx >= 0)
                        durPart = durPart[..commaIdx];
                    if (double.TryParse(durPart.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var dur) && dur > 0)
                    {
                        totalDuration += dur;
                        hasDuration = true;
                    }
                }
                else if (line.StartsWith("#EXT-X-KEY:", StringComparison.OrdinalIgnoreCase)
                    && !line.Contains("METHOD=NONE", StringComparison.OrdinalIgnoreCase))
                {
                    requiresFfmpeg = true;
                }
                else if (line.StartsWith("#EXT-X-MAP:", StringComparison.OrdinalIgnoreCase)
                    || line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.OrdinalIgnoreCase))
                {
                    requiresFfmpeg = true;
                }

                continue;
            }

            if (Uri.TryCreate(baseUri, line, out var resolved))
                segments.Add(resolved.AbsoluteUri);
        }

        return new ParsedMediaPlaylist(segments, hasDuration ? totalDuration : null, requiresFfmpeg);
    }

    public static bool IsFfmpegAvailable(string ffmpegBinary)
    {
        if (string.IsNullOrWhiteSpace(ffmpegBinary))
            return false;

        if (FfmpegAvailabilityCache.TryGetValue(ffmpegBinary, out var cached) && cached)
            return true;

        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = ffmpegBinary,
                Arguments = "-version",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (proc == null)
                return false;
            proc.WaitForExit(3000);
            var available = proc.ExitCode == 0;
            if (available)
                FfmpegAvailabilityCache[ffmpegBinary] = true;
            return available;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<string> DownloadSegmentsConcurrentAsync(
        HttpClient client,
        IReadOnlyList<string> segmentUrls,
        string destinationTsPath,
        IReadOnlyDictionary<string, string> headers,
        int maxConcurrency,
        double progressStart,
        double progressEnd,
        Func<string, HttpRequestMessage>? createSegmentRequest,
        string? progressLabel,
        IDownloaderHost host,
        CancellationToken ct)
    {
        if (File.Exists(destinationTsPath))
            File.Delete(destinationTsPath);

        var total = segmentUrls.Count;
        var label = string.IsNullOrWhiteSpace(progressLabel) ? "HLS segment" : progressLabel;
        var concurrency = Math.Clamp(maxConcurrency, 1, Math.Max(1, total));
        var maxWindow = concurrency * 2;
        var span = Math.Max(0.0, progressEnd - progressStart);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = linkedCts.Token;

        using var downloadSlots = new SemaphoreSlim(concurrency, concurrency);
        using var windowSlots = new SemaphoreSlim(maxWindow, maxWindow);
        using var segmentReady = new SemaphoreSlim(0, maxWindow);

        var completedLock = new object();
        var completed = new Dictionary<int, byte[]>(maxWindow);
        Exception? workerError = null;
        var startTick = Environment.TickCount64;
        long totalBytesWritten = 0;
        var lastReportTick = startTick;
        var lastReportedPct = progressStart;

        await using var output = new FileStream(destinationTsPath, FileMode.Create, FileAccess.Write, FileShare.None, 262144, useAsync: true);

        var writerTask = Task.Run(async () =>
        {
            var nextIndex = 0;
            while (nextIndex < total)
            {
                await segmentReady.WaitAsync(token);

                while (true)
                {
                    byte[]? data = null;
                    lock (completedLock)
                    {
                        if (completed.Remove(nextIndex, out var found))
                            data = found;
                    }

                    if (data == null)
                        break;

                    await output.WriteAsync(data, token);
                    totalBytesWritten += data.Length;
                    nextIndex++;
                    windowSlots.Release();

                    var pct = progressStart + (span * nextIndex / total);
                    var now = Environment.TickCount64;
                    if (nextIndex == total || nextIndex == 1 || pct - lastReportedPct >= 1.5 || now - lastReportTick >= 250)
                    {
                        lastReportedPct = pct;
                        lastReportTick = now;
                        var elapsedSec = Math.Max(0.1, (now - startTick) / 1000.0);
                        var mbDone = totalBytesWritten / (1024.0 * 1024.0);
                        var mbPerSec = mbDone / elapsedSec;
                        host.ReportProgress(pct, $"Downloading {label} {nextIndex}/{total} ({mbDone:F1} MB, {mbPerSec:F1} MB/s)...");
                    }
                }
            }
        }, token);

        var activeTasks = new List<Task>(maxWindow);
        try
        {
            for (var i = 0; i < total; i++)
            {
                await windowSlots.WaitAsync(token);
                var segIndex = i;
                var segUrl = segmentUrls[segIndex];

                var segTask = Task.Run(async () =>
                {
                    try
                    {
                        await downloadSlots.WaitAsync(token);
                        byte[] bytes;
                        try
                        {
                            bytes = await DownloadSegmentWithRetryAsync(client, segUrl, headers, createSegmentRequest, token);
                        }
                        finally
                        {
                            downloadSlots.Release();
                        }

                        lock (completedLock)
                        {
                            completed[segIndex] = bytes;
                        }
                        segmentReady.Release();
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        lock (completedLock)
                        {
                            workerError ??= ex;
                        }
                        await linkedCts.CancelAsync();
                        throw;
                    }
                }, token);

                activeTasks.Add(segTask);
                if (activeTasks.Count >= maxWindow)
                    activeTasks.RemoveAll(t => t.IsCompletedSuccessfully);
            }

            await Task.WhenAll(activeTasks);
            await writerTask;
        }
        catch
        {
            await linkedCts.CancelAsync();
            try { await Task.WhenAll(activeTasks); } catch { /* surface primary exception */ }
            try { await writerTask; } catch { /* surface primary exception */ }

            if (workerError != null && !ct.IsCancellationRequested)
                ExceptionDispatchInfo.Capture(workerError).Throw();
            throw;
        }

        return destinationTsPath;
    }

    private static async Task<byte[]> DownloadSegmentWithRetryAsync(
        HttpClient client,
        string segmentUrl,
        IReadOnlyDictionary<string, string> headers,
        Func<string, HttpRequestMessage>? createSegmentRequest,
        CancellationToken ct)
    {
        const int maxAttempts = 5;
        var segmentTimeout = TimeSpan.FromSeconds(25);
        Exception? lastError = null;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (attempt > 1)
            {
                var delayMs = (250 * (1 << Math.Min(attempt - 1, 4))) + Random.Shared.Next(50, 200);
                await Task.Delay(delayMs, ct);
            }

            try
            {
                using var req = createSegmentRequest != null
                    ? createSegmentRequest(segmentUrl)
                    : CreateRequest(segmentUrl, headers);
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attemptCts.CancelAfter(segmentTimeout);

                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseContentRead, attemptCts.Token);

                if (resp.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    var retryAfterSeconds = resp.Headers.RetryAfter?.Delta?.TotalSeconds ?? 2.0;
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(retryAfterSeconds, 10.0)), ct);
                    continue;
                }

                if (resp.Headers.TryGetValues("x-ratelimit-remaining", out var rateLimitVals))
                {
                    var firstVal = rateLimitVals.FirstOrDefault();
                    if (int.TryParse(firstVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rem) && rem < 50)
                        await Task.Delay(1000, ct);
                }

                if (!resp.IsSuccessStatusCode)
                {
                    var code = (int)resp.StatusCode;
                    if (code is >= 500 and <= 504 && attempt < maxAttempts)
                        continue;

                    resp.EnsureSuccessStatusCode();
                }

                return await resp.Content.ReadAsByteArrayAsync(attemptCts.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (attempt < maxAttempts)
            {
                lastError = ex;
            }
        }

        throw new InvalidOperationException($"Failed to download HLS segment {segmentUrl}: {lastError?.Message}", lastError);
    }

    private static async Task<(string Text, string FinalUrl)> FetchTextWithRetryAsync(
        HttpClient client,
        string url,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken ct)
    {
        Exception? lastError = null;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (attempt > 1)
                await Task.Delay(250 * attempt, ct);

            try
            {
                using var req = CreateRequest(url, headers);
                using var resp = await client.SendAsync(req, ct);
                resp.EnsureSuccessStatusCode();
                var finalUrl = resp.RequestMessage?.RequestUri is { IsAbsoluteUri: true } uri
                    ? uri.AbsoluteUri
                    : url;
                var text = await resp.Content.ReadAsStringAsync(ct);
                return (text, finalUrl);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (attempt < 3)
            {
                lastError = ex;
            }
        }

        throw new InvalidOperationException($"Failed to fetch HLS playlist {url}: {lastError?.Message}", lastError);
    }

    private static async Task<string> DownloadWithFfmpegAsync(
        string ffmpegBinary,
        string hlsUrl,
        string outputMp4Path,
        double? totalDurationSeconds,
        IReadOnlyDictionary<string, string> headers,
        double progressStart,
        double progressEnd,
        string? progressLabel,
        IDownloaderHost host,
        CancellationToken ct)
    {
        if (File.Exists(outputMp4Path))
            File.Delete(outputMp4Path);

        var headerSb = new StringBuilder();
        foreach (var (k, v) in headers)
            headerSb.Append($"{k}: {v}\r\n");

        var psi = new ProcessStartInfo
        {
            FileName = ffmpegBinary,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = false
        };

        psi.ArgumentList.Add("-nostdin");
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-loglevel");
        psi.ArgumentList.Add("warning");
        psi.ArgumentList.Add("-stats");
        psi.ArgumentList.Add("-headers");
        psi.ArgumentList.Add(headerSb.ToString());
        psi.ArgumentList.Add("-http_persistent");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("-multiple_requests");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("-reconnect");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("-reconnect_at_eof");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("-reconnect_streamed");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("-reconnect_delay_max");
        psi.ArgumentList.Add("5");
        psi.ArgumentList.Add("-rw_timeout");
        psi.ArgumentList.Add("30000000");
        psi.ArgumentList.Add("-analyzeduration");
        psi.ArgumentList.Add("5000000");
        psi.ArgumentList.Add("-probesize");
        psi.ArgumentList.Add("5000000");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(hlsUrl);
        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add("0:v:0");
        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add("0:a:0?");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("copy");
        psi.ArgumentList.Add("-bsf:a");
        psi.ArgumentList.Add("aac_adtstoasc");
        psi.ArgumentList.Add("-movflags");
        psi.ArgumentList.Add("+faststart");
        psi.ArgumentList.Add(outputMp4Path);

        using var process = new Process { StartInfo = psi };
        if (!process.Start())
            throw new InvalidOperationException($"Failed to start FFmpeg process ({ffmpegBinary}) for HLS download.");

        var span = Math.Max(0.0, progressEnd - progressStart);
        var label = string.IsNullOrWhiteSpace(progressLabel) ? "HLS" : progressLabel;
        var lastStderrLines = new Queue<string>(8);

        var readErrorTask = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                var line = await process.StandardError.ReadLineAsync(ct);
                if (line == null)
                    break;

                if (lastStderrLines.Count >= 8)
                    lastStderrLines.Dequeue();
                lastStderrLines.Enqueue(line);

                var timeMatch = FfmpegTimeRegex.Match(line);
                if (timeMatch.Success)
                {
                    var h = double.Parse(timeMatch.Groups["hours"].Value, CultureInfo.InvariantCulture);
                    var m = double.Parse(timeMatch.Groups["mins"].Value, CultureInfo.InvariantCulture);
                    var s = double.Parse(timeMatch.Groups["secs"].Value, CultureInfo.InvariantCulture);
                    var currentSecs = (h * 3600) + (m * 60) + s;

                    if (totalDurationSeconds is > 0)
                    {
                        var fraction = Math.Clamp(currentSecs / totalDurationSeconds.Value, 0.0, 1.0);
                        host.ReportProgress(progressStart + (span * fraction), $"Remuxing {label} ({currentSecs:F0}s / {totalDurationSeconds.Value:F0}s)...");
                    }
                    else
                    {
                        host.ReportProgress(progressStart + (span * 0.5), $"Remuxing {label} ({currentSecs:F0}s processed)...");
                    }
                }
            }
        }, ct);

        try
        {
            await process.WaitForExitAsync(ct);
            await readErrorTask;
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch { /* best effort cleanup */ }
            throw;
        }

        if (process.ExitCode != 0 || !File.Exists(outputMp4Path) || new FileInfo(outputMp4Path).Length == 0)
        {
            var tail = string.Join(" | ", lastStderrLines);
            throw new InvalidOperationException($"FFmpeg failed to remux HLS stream (exit code {process.ExitCode}): {tail}");
        }

        return outputMp4Path;
    }

    private static Dictionary<string, string> BuildEffectiveHeaders(IReadOnlyDictionary<string, string>? headers)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["User-Agent"] = DownloaderUtilities.DefaultUserAgent
        };

        if (headers != null)
        {
            foreach (var (k, v) in headers)
            {
                if (string.IsNullOrWhiteSpace(v))
                    continue;

                if (string.Equals(k, "Referer", StringComparison.OrdinalIgnoreCase))
                {
                    if (Uri.TryCreate(v.Trim(), UriKind.Absolute, out var refUri)
                        && (refUri.Scheme == Uri.UriSchemeHttps || refUri.Scheme == Uri.UriSchemeHttp))
                    {
                        result[k] = refUri.AbsoluteUri;
                    }
                    continue;
                }

                result[k] = v;
            }
        }

        return result;
    }

    private static HttpRequestMessage CreateRequest(string url, IReadOnlyDictionary<string, string> headers)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        foreach (var (k, v) in headers)
            req.Headers.TryAddWithoutValidation(k, v);
        return req;
    }

    private static async Task<int> ReadPrefixAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct);
            if (read == 0)
                break;
            total += read;
        }
        return total;
    }

    private static async Task StreamDirectVideoAsync(
        Stream source,
        byte[] prefix,
        int prefixLength,
        long? totalBytes,
        string destinationPath,
        double progressStart,
        double progressEnd,
        IDownloaderHost host,
        CancellationToken ct)
    {
        if (File.Exists(destinationPath))
            File.Delete(destinationPath);

        host.ReportProgress(progressStart, "Downloading direct video stream...");
        await using var output = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        if (prefixLength > 0)
            await output.WriteAsync(prefix.AsMemory(0, prefixLength), ct);

        var copyBuffer = new byte[81920];
        long downloaded = prefixLength;
        var span = Math.Max(0.0, progressEnd - progressStart);
        var lastReportedPct = progressStart;

        int read;
        while ((read = await source.ReadAsync(copyBuffer, ct)) > 0)
        {
            await output.WriteAsync(copyBuffer.AsMemory(0, read), ct);
            downloaded += read;

            if (totalBytes is > 0)
            {
                var pct = progressStart + (span * Math.Clamp(downloaded / (double)totalBytes.Value, 0.0, 1.0));
                if (pct - lastReportedPct >= 1.0)
                {
                    lastReportedPct = pct;
                    host.ReportProgress(pct, $"Downloading video ({downloaded / 1048576.0:F1} MB)...");
                }
            }
        }
    }

    private static int? TryParseHeight(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var trimmed = value.Trim();
        if (trimmed.StartsWith("hls-", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed["hls-".Length..];
        trimmed = trimmed.TrimEnd('p', 'P');
        return int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : null;
    }
}
