using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cove.Plugins;
using KariDownloads.Shared.Access;

namespace KariDownloads.Shared;

/// <summary>
/// Shared utilities for Cove <see cref="IDownloaderProvider"/> implementations in this repository.
/// Link into any downloader project via:
/// <c>&lt;Compile Include="..\Shared\DownloaderUtilities.cs" Link="Shared\DownloaderUtilities.cs" /&gt;</c>
/// </summary>
internal static class DownloaderUtilities
{
    public const string DefaultUserAgent = "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private static readonly Regex HtmlTagRegex = new("<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex BracketedTagRegex = new(@"\[(?<tag>[^\[\]]+)\]", RegexOptions.Compiled);
    private static readonly Regex WhitespaceRegex = new(@"[ \t\r\n]+", RegexOptions.Compiled);
    private static readonly Regex UrlRegex = new(@"https?://[^\s<>""'\)\]\}]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex JsonLdScriptRegex = new(
        @"<script\b[^>]*type\s*=\s*['""]application/ld\+json['""][^>]*>(?<json>.*?)</script>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex MetaTagRegex = new(@"<meta\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex AttributeRegex = new(
        @"([a-zA-Z_:][-a-zA-Z0-9_:.]*)\s*=\s*(?:(['""])(.*?)\2|([^\s>]+))",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly SocketsHttpHandler FallbackSocketsHandler = new()
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
    };

    public static HttpClient CreateFallbackHttpClient() => new(FallbackSocketsHandler, disposeHandler: false);

    public sealed record BracketedMetadata(string Title, string? Details, List<string> TagNames);

    public static string GetExtensionVersion(Type extensionType)
    {
        ArgumentNullException.ThrowIfNull(extensionType);

        var assembly = extensionType.Assembly;
        var informationalVersion = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion?
            .Split('+', 2, StringSplitOptions.TrimEntries)[0];

        if (!string.IsNullOrWhiteSpace(informationalVersion))
            return informationalVersion;

        return assembly.GetName().Version?.ToString(3) ?? "0.1.0";
    }

    public static bool IsHttpUrl(string? url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                || uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsHost(Uri uri, string host)
    {
        var normalizedHost = host.Trim().TrimStart('.');
        return uri.Host.Equals(normalizedHost, StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith("." + normalizedHost, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsHost(string? url, string host)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && IsHost(uri, host);
    }

    public static bool IsAnyHost(string? url, params ReadOnlySpan<string> hosts)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        foreach (var host in hosts)
        {
            if (IsHost(uri, host))
                return true;
        }

        return false;
    }

    public static string DeriveTitleFromUrl(string url, string fallback = "Downloaded Media")
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return fallback;

        var lastSegment = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        if (string.IsNullOrWhiteSpace(lastSegment))
            return fallback;

        var withoutExt = Path.GetFileNameWithoutExtension(lastSegment);
        var candidate = string.IsNullOrWhiteSpace(withoutExt) ? lastSegment : withoutExt;
        var cleaned = Uri.UnescapeDataString(candidate.Replace('-', ' ').Replace('_', ' ')).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
    }

    private static readonly char[] AdditionalInvalidChars = [':', '*', '?', '"', '<', '>', '|', '\\'];

    public static string SanitizeFileName(string name, string fallback = "downloaded")
    {
        if (string.IsNullOrWhiteSpace(name))
            return fallback;

        var invalid = Path.GetInvalidFileNameChars();
        var sanitized = new string(name.Select(ch => invalid.Contains(ch) || AdditionalInvalidChars.Contains(ch) ? '_' : ch).ToArray()).Trim().Trim('.');
        return string.IsNullOrWhiteSpace(sanitized) ? fallback : sanitized;
    }

    public static string EnsureExtensionFromUrl(string url, string fallbackExtension)
    {
        var normalizedFallback = fallbackExtension.StartsWith('.') ? fallbackExtension : "." + fallbackExtension;
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var extension = Path.GetExtension(uri.AbsolutePath);
            if (!string.IsNullOrWhiteSpace(extension) && extension.Length <= 6)
                return extension.ToLowerInvariant();
        }

        return normalizedFallback.ToLowerInvariant();
    }

    public static string? ExtractHtmlTitle(string html)
    {
        var ogTitle = ExtractMetaContent(html, "og:title") ?? ExtractMetaContent(html, "twitter:title");
        if (!string.IsNullOrWhiteSpace(ogTitle))
            return ogTitle;

        var h1 = ExtractFirstMatch(html, @"(?is)<h1[^>]*>(.*?)</h1>");
        if (!string.IsNullOrWhiteSpace(h1))
            return h1;

        return ExtractFirstMatch(html, @"(?is)<title[^>]*>(.*?)</title>");
    }

    public static string? ExtractMetaContent(string html, string propertyName)
    {
        foreach (Match metaTag in MetaTagRegex.Matches(html))
        {
            var attributes = ParseAttributes(metaTag.Value);
            var property = attributes.GetValueOrDefault("property")
                ?? attributes.GetValueOrDefault("name")
                ?? attributes.GetValueOrDefault("itemprop");
            if (propertyName.Equals(property, StringComparison.OrdinalIgnoreCase)
                && attributes.TryGetValue("content", out var content)
                && !string.IsNullOrWhiteSpace(content))
            {
                return WebUtility.HtmlDecode(content).Trim();
            }
        }

        return null;
    }

    public static IReadOnlyList<JsonDocument> ExtractJsonLdBlocks(string html)
    {
        var docs = new List<JsonDocument>();
        foreach (Match match in JsonLdScriptRegex.Matches(html))
        {
            var rawJson = match.Groups["json"].Value.Trim();
            if (string.IsNullOrWhiteSpace(rawJson))
                continue;

            try
            {
                docs.Add(JsonDocument.Parse(rawJson));
            }
            catch (JsonException)
            {
                // Ignore malformed JSON-LD blocks on target pages.
            }
        }

        return docs;
    }

    public static IReadOnlyList<string> ExtractUrls(string text)
    {
        var urls = new List<string>();
        var decoded = WebUtility.HtmlDecode(text);
        foreach (Match match in UrlRegex.Matches(decoded))
        {
            var url = match.Value.Trim().TrimEnd('.', ',', ';', ':');
            if (Uri.TryCreate(url, UriKind.Absolute, out _) && !urls.Contains(url, StringComparer.OrdinalIgnoreCase))
                urls.Add(url);
        }

        return urls;
    }

    public static BracketedMetadata ExtractBracketedMetadata(string? title, string? details, string fallbackTitle)
    {
        var titleValue = string.IsNullOrWhiteSpace(title) ? fallbackTitle : title.Trim();
        var fallbackValue = string.IsNullOrWhiteSpace(fallbackTitle) ? "Untitled" : fallbackTitle.Trim();
        var tagNames = new List<string>();

        AddBracketedTags(titleValue, tagNames);
        if (!string.IsNullOrWhiteSpace(details))
            AddBracketedTags(details, tagNames);

        var cleanedTitle = StripBracketedText(titleValue);
        if (string.IsNullOrWhiteSpace(cleanedTitle))
            cleanedTitle = fallbackValue;

        var cleanedDetails = string.IsNullOrWhiteSpace(details) ? null : StripBracketedText(details);

        return new BracketedMetadata(
            cleanedTitle,
            string.IsNullOrWhiteSpace(cleanedDetails) ? null : cleanedDetails,
            tagNames);
    }

    public static string? ExtractFirstMatch(string html, string pattern)
    {
        var value = ExtractFirstRawMatch(html, pattern);
        return string.IsNullOrWhiteSpace(value) ? null : CleanHtmlFragment(value);
    }

    public static string? ExtractFirstRawMatch(string html, string pattern)
    {
        var match = Regex.Match(html, pattern, RegexOptions.IgnoreCase | RegexOptions.Singleline);
        return match.Success ? match.Groups[1].Value : null;
    }

    public static string CleanHtmlFragment(string value)
    {
        var decoded = WebUtility.HtmlDecode(value);
        var withoutTags = HtmlTagRegex.Replace(decoded, string.Empty);
        return WhitespaceRegex.Replace(withoutTags, " ").Trim();
    }

    /// <summary>
    /// Streams a remote file to <paramref name="host"/>.TempDirectory while reporting progress on a 0..100 scale.
    /// </summary>
    public static async Task<string> DownloadToTempFileAsync(
        HttpClient client,
        string mediaUrl,
        IDownloaderHost host,
        string localFileName,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? headers = null,
        double startProgress = 10.0,
        double endProgress = 95.0,
        RequestSessionContext? sessionOverride = null)
    {
        Directory.CreateDirectory(host.TempDirectory);
        var sanitizedLocalName = SanitizeFileName(localFileName, "downloaded.bin");
        var destinationPath = Path.Combine(host.TempDirectory, sanitizedLocalName);

        var mediaUri = new Uri(mediaUrl);
        var session = sessionOverride != null &&
            string.Equals(KariDownloadsBridge.NormalizeSiteKey(mediaUri.IdnHost), sessionOverride.SiteKey, StringComparison.OrdinalIgnoreCase)
            ? sessionOverride
            : await KariDownloadsBridge.GetSessionHeadersForUriAsync(mediaUri, AccessOperation.Media, ct);
        using var request = new HttpRequestMessage(HttpMethod.Get, mediaUri);
        EffectiveHeaders.Apply(request, headers, session, EffectiveHeaders.DefaultUserAgent);

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.TooManyRequests ||
            response.StatusCode == HttpStatusCode.Unauthorized ||
            response.StatusCode == HttpStatusCode.Forbidden ||
            response.Headers.Contains("cf-mitigated"))
        {
            var siteKey = KariDownloadsBridge.NormalizeSiteKey(mediaUri.IdnHost) ?? mediaUri.IdnHost;
            var failure = AccessClassifier.Classify(response, string.Empty, AccessOperation.Media, siteKey, DateTimeOffset.UtcNow);
            if (failure != null)
            {
                if (failure.Kind is AccessKind.RateLimited or AccessKind.ChallengeRequired or AccessKind.LoginRequired)
                {
                    var legacyKind = failure.Kind switch
                    {
                        AccessKind.RateLimited => SiteBarrierKind.RateLimited,
                        AccessKind.ChallengeRequired => SiteBarrierKind.ChallengeRequired,
                        _ => SiteBarrierKind.LoginRequired
                    };
                    await KariDownloadsBridge.ReportBarrierAsync(mediaUrl, legacyKind, AccessWire.FormatUserMessage(failure), failure.RetryAt, ct);
                }
                throw AccessWire.ToCompatibleException(failure);
            }
        }
        response.EnsureSuccessStatusCode();

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (!string.IsNullOrWhiteSpace(mediaType) &&
            (mediaType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) ||
             mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase) ||
             mediaType.Equals("text/plain", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException($"NON_MEDIA_RESPONSE ({mediaType})");
        }

        var totalBytes = response.Content.Headers.ContentLength;
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        try
        {
            await using var output = new FileStream(
                destinationPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 64 * 1024,
                useAsync: true);

            var buffer = new byte[64 * 1024];
            long totalRead = 0;
            var lastReportedProgress = startProgress;
            var lastReportTick = Environment.TickCount64;
            int bytesRead;
            var sniffed = false;
            while ((bytesRead = await input.ReadAsync(buffer, ct)) > 0)
            {
                if (!sniffed)
                {
                    sniffed = true;
                    if (LooksLikeHtmlOrJsonError(buffer.AsSpan(0, bytesRead)))
                        throw new InvalidDataException("NON_MEDIA_RESPONSE (HTML/JSON payload)");
                }

                await output.WriteAsync(buffer.AsMemory(0, bytesRead), ct);
                totalRead += bytesRead;

                if (totalBytes is > 0)
                {
                    var fraction = Math.Clamp((double)totalRead / totalBytes.Value, 0.0, 1.0);
                    var progress = startProgress + (endProgress - startProgress) * fraction;
                    var now = Environment.TickCount64;
                    if (progress - lastReportedProgress >= 0.5 || now - lastReportTick >= 250)
                    {
                        lastReportedProgress = progress;
                        lastReportTick = now;
                        host.ReportProgress(progress, $"Downloaded {totalRead / 1024:N0} KB of {totalBytes.Value / 1024:N0} KB");
                    }
                }
            }

            if (totalRead == 0 || (totalBytes is > 0 && totalRead != totalBytes.Value))
                throw new InvalidDataException("INCOMPLETE_MEDIA");
        }
        catch
        {
            try { if (File.Exists(destinationPath)) File.Delete(destinationPath); } catch { }
            throw;
        }

        host.ReportProgress(endProgress, "Download complete.");
        return destinationPath;
    }

    /// <summary>
    /// Downloads a remote media file to <paramref name="host"/>.TempDirectory using parallel HTTP Range requests
    /// when the server supports <c>206 Partial Content</c>. Overcomes per-connection CDN/PHP throttling (such as
    /// AhaCDN <c>limit_rate</c> or GayPornTube <c>remote_control.php</c> ~60s execution cutoffs) with per-read
    /// idle timeouts and mid-chunk byte-offset resume, while seamlessly falling back to single-stream download
    /// when the server returns <c>200 OK</c> or the file fits in a single chunk.
    /// </summary>
    public static async Task<string> DownloadToTempFileParallelAsync(
        HttpClient client,
        string mediaUrl,
        IDownloaderHost host,
        string localFileName,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? headers = null,
        double startProgress = 10.0,
        double endProgress = 95.0,
        int maxConcurrency = 8,
        long chunkSizeBytes = 2 * 1024 * 1024,
        RequestSessionContext? sessionOverride = null,
        TimeSpan? idleReadTimeout = null,
        int maxAttemptsPerChunk = 6)
    {
        Directory.CreateDirectory(host.TempDirectory);
        var sanitizedLocalName = SanitizeFileName(localFileName, "downloaded.bin");
        var destinationPath = Path.Combine(host.TempDirectory, sanitizedLocalName);
        var effectiveConcurrency = Math.Clamp(maxConcurrency, 1, 16);
        var effectiveChunkSize = Math.Max(256 * 1024L, chunkSizeBytes);
        var effectiveIdleTimeout = idleReadTimeout is { } t && t > TimeSpan.Zero ? t : TimeSpan.FromSeconds(20);
        var effectiveMaxAttempts = Math.Clamp(maxAttemptsPerChunk, 1, 10);

        var mediaUri = new Uri(mediaUrl);
        var session = sessionOverride != null &&
            string.Equals(KariDownloadsBridge.NormalizeSiteKey(mediaUri.IdnHost), sessionOverride.SiteKey, StringComparison.OrdinalIgnoreCase)
            ? sessionOverride
            : await KariDownloadsBridge.GetSessionHeadersForUriAsync(mediaUri, AccessOperation.Media, ct);

        HttpResponseMessage? initialResponse = null;
        Exception? initialError = null;
        for (var initAttempt = 1; initAttempt <= Math.Min(3, effectiveMaxAttempts); initAttempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (initAttempt > 1)
                await Task.Delay(TimeSpan.FromMilliseconds(300 * initAttempt + Random.Shared.Next(50, 200)), ct);

            try
            {
                using var initialRequest = new HttpRequestMessage(HttpMethod.Get, mediaUri);
                EffectiveHeaders.Apply(initialRequest, headers, session, EffectiveHeaders.DefaultUserAgent);
                initialRequest.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, effectiveChunkSize - 1);

                using var initTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                initTimeoutCts.CancelAfter(effectiveIdleTimeout);

                var resp = await client.SendAsync(initialRequest, HttpCompletionOption.ResponseHeadersRead, initTimeoutCts.Token);
                if (resp.StatusCode == HttpStatusCode.TooManyRequests ||
                    resp.StatusCode == HttpStatusCode.Unauthorized ||
                    resp.StatusCode == HttpStatusCode.Forbidden ||
                    resp.Headers.Contains("cf-mitigated"))
                {
                    var siteKey = KariDownloadsBridge.NormalizeSiteKey(mediaUri.IdnHost) ?? mediaUri.IdnHost;
                    var failure = AccessClassifier.Classify(resp, string.Empty, AccessOperation.Media, siteKey, DateTimeOffset.UtcNow);
                    resp.Dispose();
                    if (failure != null)
                    {
                        if (failure.Kind is AccessKind.RateLimited or AccessKind.ChallengeRequired or AccessKind.LoginRequired)
                        {
                            var legacyKind = failure.Kind switch
                            {
                                AccessKind.RateLimited => SiteBarrierKind.RateLimited,
                                AccessKind.ChallengeRequired => SiteBarrierKind.ChallengeRequired,
                                _ => SiteBarrierKind.LoginRequired
                            };
                            await KariDownloadsBridge.ReportBarrierAsync(mediaUrl, legacyKind, AccessWire.FormatUserMessage(failure), failure.RetryAt, ct);
                        }
                        throw AccessWire.ToCompatibleException(failure);
                    }
                    throw new HttpRequestException($"Initial media request rejected for {mediaUri}");
                }

                if ((int)resp.StatusCode is >= 500 and <= 504 && initAttempt < Math.Min(3, effectiveMaxAttempts))
                {
                    resp.Dispose();
                    continue;
                }

                resp.EnsureSuccessStatusCode();
                initialResponse = resp;
                break;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (initAttempt < Math.Min(3, effectiveMaxAttempts) && !AccessWire.TryRead(ex, out _))
            {
                initialError = ex;
            }
        }

        if (initialResponse is null)
            throw new HttpRequestException($"Failed to start media download from {mediaUri}: {initialError?.Message}", initialError);

        using (initialResponse)
        {
            var mediaType = initialResponse.Content.Headers.ContentType?.MediaType;
            if (!string.IsNullOrWhiteSpace(mediaType) &&
                (mediaType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) ||
                 mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase) ||
                 mediaType.Equals("text/plain", StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidDataException($"NON_MEDIA_RESPONSE ({mediaType})");
            }

            var contentRange = initialResponse.Content.Headers.ContentRange;
            var canParallel = initialResponse.StatusCode == HttpStatusCode.PartialContent
                && contentRange is { HasLength: true, Length: > 0 }
                && contentRange.Length.Value > effectiveChunkSize;

            if (!canParallel)
            {
                var totalBytes = initialResponse.Content.Headers.ContentLength;
                await using var input = await initialResponse.Content.ReadAsStreamAsync(ct);
                try
                {
                    await using var output = new FileStream(
                        destinationPath,
                        FileMode.Create,
                        FileAccess.Write,
                        FileShare.None,
                        bufferSize: 64 * 1024,
                        useAsync: true);

                    var buffer = new byte[64 * 1024];
                    long totalRead = 0;
                    var lastReportedProgress = startProgress;
                    var lastReportTick = Environment.TickCount64;
                    int bytesRead;
                    var sniffed = false;
                    while ((bytesRead = await input.ReadAsync(buffer, ct)) > 0)
                    {
                        if (!sniffed)
                        {
                            sniffed = true;
                            if (LooksLikeHtmlOrJsonError(buffer.AsSpan(0, bytesRead)))
                                throw new InvalidDataException("NON_MEDIA_RESPONSE (HTML/JSON payload)");
                        }

                        await output.WriteAsync(buffer.AsMemory(0, bytesRead), ct);
                        totalRead += bytesRead;

                        if (totalBytes is > 0)
                        {
                            var fraction = Math.Clamp((double)totalRead / totalBytes.Value, 0.0, 1.0);
                            var progress = startProgress + (endProgress - startProgress) * fraction;
                            var now = Environment.TickCount64;
                            if (progress - lastReportedProgress >= 0.5 || now - lastReportTick >= 250)
                            {
                                lastReportedProgress = progress;
                                lastReportTick = now;
                                host.ReportProgress(progress, $"Downloaded {totalRead / 1024:N0} KB of {totalBytes.Value / 1024:N0} KB");
                            }
                        }
                    }

                    if (totalRead == 0 || (totalBytes is > 0 && totalRead != totalBytes.Value))
                        throw new InvalidDataException("INCOMPLETE_MEDIA");
                }
                catch
                {
                    try { if (File.Exists(destinationPath)) File.Delete(destinationPath); } catch { }
                    throw;
                }

                host.ReportProgress(endProgress, "Download complete.");
                return destinationPath;
            }

            var totalLength = contentRange!.Length!.Value;
            var resolvedUri = initialResponse.RequestMessage?.RequestUri is { IsAbsoluteUri: true } finalUri
                ? finalUri
                : mediaUri;
            var startTick = Environment.TickCount64;
            long totalWritten = 0;
            var lastTick = startTick;
            var lastPct = startProgress;
            var progressLock = new object();

            void ReportParallelProgress(long written)
            {
                var fraction = Math.Clamp((double)written / totalLength, 0.0, 1.0);
                var progress = startProgress + (endProgress - startProgress) * fraction;
                var now = Environment.TickCount64;
                lock (progressLock)
                {
                    if (progress - lastPct < 0.5 && now - lastTick < 250)
                        return;
                    lastPct = progress;
                    lastTick = now;
                }

                var elapsedSec = Math.Max(0.1, (now - startTick) / 1000.0);
                var mbPerSec = written / (1024.0 * 1024.0) / elapsedSec;
                host.ReportProgress(
                    progress,
                    $"Downloaded {written / (1024.0 * 1024.0):F1} MB of {totalLength / (1024.0 * 1024.0):F1} MB ({mbPerSec:F1} MB/s)");
            }

            try
            {
                using var fileHandle = File.OpenHandle(
                    destinationPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    FileOptions.Asynchronous,
                    preallocationSize: totalLength);

                // Stream chunk 0 from the initial 206 response directly to offset 0.
                // If chunk 0 terminates early or stalls after delivering partial bytes, keep what was written
                // and let the parallel range loop resume seamlessly from firstChunkWritten.
                long firstChunkWritten = 0;
                try
                {
                    await using var firstStream = await initialResponse.Content.ReadAsStreamAsync(ct);
                    var buffer = new byte[64 * 1024];
                    var sniffed = false;
                    while (true)
                    {
                        using var readTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        readTimeoutCts.CancelAfter(effectiveIdleTimeout);
                        var read = await firstStream.ReadAsync(buffer, readTimeoutCts.Token);
                        if (read == 0)
                            break;

                        if (!sniffed)
                        {
                            sniffed = true;
                            if (LooksLikeHtmlOrJsonError(buffer.AsSpan(0, read)))
                                throw new InvalidDataException("NON_MEDIA_RESPONSE (HTML/JSON payload)");
                        }

                        var maxAllowed = totalLength - firstChunkWritten;
                        if (read > maxAllowed)
                            read = (int)maxAllowed;
                        if (read <= 0)
                            break;

                        await RandomAccess.WriteAsync(fileHandle, buffer.AsMemory(0, read), firstChunkWritten, ct);
                        firstChunkWritten += read;
                        var currentTotal = Interlocked.Add(ref totalWritten, read);
                        ReportParallelProgress(currentTotal);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (InvalidDataException)
                {
                    throw;
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    // Chunk 0 stalled or ended early; remaining bytes (including offset 0 if 0 bytes read)
                    // will be fetched by the resilient parallel range workers below.
                }

                // Build remaining chunk ranges starting after whatever chunk 0 actually delivered.
                var ranges = new List<(long Start, long End)>();
                for (var offset = firstChunkWritten; offset < totalLength; offset += effectiveChunkSize)
                {
                    var end = Math.Min(offset + effectiveChunkSize - 1, totalLength - 1);
                    ranges.Add((offset, end));
                }

                using var semaphore = new SemaphoreSlim(effectiveConcurrency, effectiveConcurrency);
                using var batchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var batchToken = batchCts.Token;

                var tasks = ranges.Select(range => Task.Run(async () =>
                {
                    await semaphore.WaitAsync(batchToken);
                    try
                    {
                        var expectedBytes = range.End - range.Start + 1;
                        long chunkWritten = 0;
                        Exception? lastError = null;
                        var failedAttempts = 0;

                        while (chunkWritten < expectedBytes)
                        {
                            batchToken.ThrowIfCancellationRequested();
                            var currentStart = range.Start + chunkWritten;
                            var attemptStartWritten = chunkWritten;

                            try
                            {
                                using var chunkReq = new HttpRequestMessage(HttpMethod.Get, resolvedUri);
                                EffectiveHeaders.Apply(chunkReq, headers, session, EffectiveHeaders.DefaultUserAgent);
                                chunkReq.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(currentStart, range.End);

                                using var headerTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(batchToken);
                                headerTimeoutCts.CancelAfter(effectiveIdleTimeout);

                                using var chunkResp = await client.SendAsync(chunkReq, HttpCompletionOption.ResponseHeadersRead, headerTimeoutCts.Token);

                                if (chunkResp.StatusCode == HttpStatusCode.TooManyRequests)
                                {
                                    failedAttempts++;
                                    if (failedAttempts < effectiveMaxAttempts)
                                    {
                                        var retryAfterSec = chunkResp.Headers.RetryAfter?.Delta?.TotalSeconds ?? (0.5 * failedAttempts);
                                        var delayMs = (int)Math.Min(10_000, Math.Max(400, retryAfterSec * 1000)) + Random.Shared.Next(100, 400);
                                        await Task.Delay(delayMs, batchToken);
                                        continue;
                                    }

                                    var siteKey = KariDownloadsBridge.NormalizeSiteKey(resolvedUri.IdnHost) ?? resolvedUri.IdnHost;
                                    var failure = AccessClassifier.Classify(chunkResp, string.Empty, AccessOperation.Media, siteKey, DateTimeOffset.UtcNow);
                                    if (failure != null)
                                    {
                                        await KariDownloadsBridge.ReportBarrierAsync(mediaUrl, SiteBarrierKind.RateLimited, AccessWire.FormatUserMessage(failure), failure.RetryAt, batchToken);
                                        throw AccessWire.ToCompatibleException(failure);
                                    }
                                }

                                if (chunkResp.StatusCode == HttpStatusCode.Unauthorized ||
                                    chunkResp.StatusCode == HttpStatusCode.Forbidden ||
                                    chunkResp.Headers.Contains("cf-mitigated"))
                                {
                                    var siteKey = KariDownloadsBridge.NormalizeSiteKey(resolvedUri.IdnHost) ?? resolvedUri.IdnHost;
                                    var failure = AccessClassifier.Classify(chunkResp, string.Empty, AccessOperation.Media, siteKey, DateTimeOffset.UtcNow);
                                    if (failure != null)
                                        throw AccessWire.ToCompatibleException(failure);
                                }

                                chunkResp.EnsureSuccessStatusCode();
                                if (chunkResp.StatusCode != HttpStatusCode.PartialContent)
                                    throw new InvalidDataException($"UNEXPECTED_RANGE_STATUS ({(int)chunkResp.StatusCode})");

                                await using var chunkStream = await chunkResp.Content.ReadAsStreamAsync(batchToken);
                                var buffer = new byte[64 * 1024];
                                var sniffFirstBytes = currentStart == 0;
                                while (chunkWritten < expectedBytes)
                                {
                                    using var readTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(batchToken);
                                    readTimeoutCts.CancelAfter(effectiveIdleTimeout);

                                    var read = await chunkStream.ReadAsync(buffer, readTimeoutCts.Token);
                                    if (read == 0)
                                        break;

                                    if (sniffFirstBytes)
                                    {
                                        sniffFirstBytes = false;
                                        if (LooksLikeHtmlOrJsonError(buffer.AsSpan(0, read)))
                                            throw new InvalidDataException("NON_MEDIA_RESPONSE (HTML/JSON payload)");
                                    }

                                    if (chunkWritten + read > expectedBytes)
                                        read = (int)(expectedBytes - chunkWritten);
                                    if (read <= 0)
                                        break;

                                    await RandomAccess.WriteAsync(fileHandle, buffer.AsMemory(0, read), range.Start + chunkWritten, batchToken);
                                    chunkWritten += read;
                                    var currentTotal = Interlocked.Add(ref totalWritten, read);
                                    ReportParallelProgress(currentTotal);
                                }

                                if (chunkWritten < expectedBytes)
                                    throw new InvalidDataException($"INCOMPLETE_RANGE ({chunkWritten}/{expectedBytes})");
                            }
                            catch (OperationCanceledException) when (batchToken.IsCancellationRequested)
                            {
                                throw;
                            }
                            catch (Exception ex) when (!AccessWire.TryRead(ex, out _) && (ex is not InvalidDataException || ex.Message.StartsWith("INCOMPLETE_RANGE", StringComparison.Ordinal)))
                            {
                                // Mid-chunk resume: if we made forward progress before EOF/stall, don't burn
                                // the full retry budget as aggressively, and keep all already-written bytes.
                                var madeProgress = chunkWritten > attemptStartWritten;
                                failedAttempts++;
                                lastError = ex;

                                var maxAllowedFailures = madeProgress ? effectiveMaxAttempts + 4 : effectiveMaxAttempts;
                                if (failedAttempts >= maxAllowedFailures)
                                    throw;

                                var backoffMs = madeProgress
                                    ? 200 + Random.Shared.Next(50, 200)
                                    : Math.Min(5000, 300 * (1 << Math.Min(failedAttempts - 1, 4))) + Random.Shared.Next(50, 250);
                                await Task.Delay(backoffMs, batchToken);
                            }
                        }
                    }
                    catch
                    {
                        await batchCts.CancelAsync();
                        throw;
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                }, batchToken)).ToArray();

                await Task.WhenAll(tasks);

                if (Volatile.Read(ref totalWritten) != totalLength)
                    throw new InvalidDataException($"INCOMPLETE_MEDIA ({Volatile.Read(ref totalWritten)}/{totalLength})");
            }
            catch
            {
                try { if (File.Exists(destinationPath)) File.Delete(destinationPath); } catch { }
                throw;
            }

            host.ReportProgress(endProgress, "Download complete.");
            return destinationPath;
        }
    }

    /// <summary>
    /// Downloads multiple images concurrently (up to 4 in flight) into a staging folder and packs them into a .zip archive in <paramref name="host"/>.TempDirectory.
    /// </summary>
    public static async Task<string> CreateGalleryZipAsync(
        HttpClient client,
        IReadOnlyList<string> imageUrls,
        IDownloaderHost host,
        string archiveBaseName,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        if (imageUrls.Count == 0)
            throw new InvalidOperationException("Cannot create a gallery archive from an empty image URL list.");

        Directory.CreateDirectory(host.TempDirectory);
        var safeBaseName = SanitizeFileName(archiveBaseName, "gallery");
        var stagingDir = Path.Combine(host.TempDirectory, $"staging_{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDir);

        try
        {
            using var semaphore = new SemaphoreSlim(4, 4);
            using var batchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var batchToken = batchCts.Token;
            var completed = 0;
            var tasks = new Task[imageUrls.Count];

            for (var i = 0; i < imageUrls.Count; i++)
            {
                var index = i;
                var imageUrl = imageUrls[i];
                tasks[i] = Task.Run(async () =>
                {
                    await semaphore.WaitAsync(batchToken);
                    try
                    {
                        batchToken.ThrowIfCancellationRequested();
                        var ext = EnsureExtensionFromUrl(imageUrl, ".jpg");
                        var itemFileName = $"{index + 1:D3}{ext}";
                        var itemPath = Path.Combine(stagingDir, itemFileName);
                        var imageUri = new Uri(imageUrl);

                        // Retry up to 3 times per image on transient failures only (never on barriers).
                        Exception? lastEx = null;
                        var succeeded = false;
                        for (var attempt = 1; attempt <= 3; attempt++)
                        {
                            batchToken.ThrowIfCancellationRequested();
                            if (attempt > 1)
                            {
                                await Task.Delay(300 * (1 << (attempt - 1)), batchToken);
                            }

                            try
                            {
                                var session = await KariDownloadsBridge.GetSessionHeadersForUriAsync(imageUri, AccessOperation.Media, batchToken);
                                using var request = new HttpRequestMessage(HttpMethod.Get, imageUri);
                                EffectiveHeaders.Apply(request, headers, session, EffectiveHeaders.DefaultUserAgent);

                                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, batchToken);
                                if (response.StatusCode == HttpStatusCode.TooManyRequests ||
                                    response.StatusCode == HttpStatusCode.Unauthorized ||
                                    response.StatusCode == HttpStatusCode.Forbidden ||
                                    response.Headers.Contains("cf-mitigated"))
                                {
                                    var siteKey = KariDownloadsBridge.NormalizeSiteKey(imageUri.IdnHost) ?? imageUri.IdnHost;
                                    var failure = AccessClassifier.Classify(response, string.Empty, AccessOperation.Media, siteKey, DateTimeOffset.UtcNow);
                                    if (failure != null)
                                    {
                                        batchCts.Cancel();
                                        throw AccessWire.ToCompatibleException(failure);
                                    }
                                }

                                response.EnsureSuccessStatusCode();
                                var mediaType = response.Content.Headers.ContentType?.MediaType;
                                if (!string.IsNullOrWhiteSpace(mediaType) &&
                                    mediaType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
                                {
                                    throw new InvalidDataException("NON_IMAGE_RESPONSE (HTML payload)");
                                }

                                await using var input = await response.Content.ReadAsStreamAsync(batchToken);
                                await using var output = new FileStream(
                                    itemPath,
                                    FileMode.Create,
                                    FileAccess.Write,
                                    FileShare.None,
                                    bufferSize: 64 * 1024,
                                    useAsync: true);
                                var buf = new byte[64 * 1024];
                                long bytesWritten = 0;
                                int read;
                                var sniffed = false;
                                while ((read = await input.ReadAsync(buf, batchToken)) > 0)
                                {
                                    if (!sniffed)
                                    {
                                        sniffed = true;
                                        if (LooksLikeHtmlOrJsonError(buf.AsSpan(0, read)))
                                            throw new InvalidDataException("NON_IMAGE_RESPONSE (HTML/JSON payload)");
                                    }
                                    await output.WriteAsync(buf.AsMemory(0, read), batchToken);
                                    bytesWritten += read;
                                }
                                if (bytesWritten == 0)
                                    throw new InvalidDataException("EMPTY_IMAGE_RESPONSE");

                                succeeded = true;
                                break;
                            }
                            catch (Exception ex) when (AccessWire.TryRead(ex, out _))
                            {
                                batchCts.Cancel();
                                throw;
                            }
                            catch (Exception ex) when (ex is HttpRequestException or IOException)
                            {
                                lastEx = ex;
                            }
                        }

                        if (!succeeded)
                            throw new InvalidOperationException($"Failed to download gallery image #{index + 1} from {imageUrl}: {lastEx?.Message}", lastEx);

                        var done = Interlocked.Increment(ref completed);
                        var progress = 10.0 + (80.0 * done / imageUrls.Count);
                        host.ReportProgress(progress, $"Downloaded gallery image {done}/{imageUrls.Count}");
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                }, batchToken);
            }

            await Task.WhenAll(tasks);

            var zipPath = Path.Combine(host.TempDirectory, $"{safeBaseName}.zip");
            if (File.Exists(zipPath))
                File.Delete(zipPath);

            ZipFile.CreateFromDirectory(stagingDir, zipPath, CompressionLevel.Fastest, includeBaseDirectory: false);
            host.ReportProgress(98.0, "Packed gallery ZIP archive.");
            return zipPath;
        }
        finally
        {
            if (Directory.Exists(stagingDir))
            {
                try { Directory.Delete(stagingDir, recursive: true); } catch { /* best-effort cleanup */ }
            }
        }
    }

    private static bool LooksLikeHtmlOrJsonError(ReadOnlySpan<byte> prefix)
    {
        var trimmed = prefix;
        while (!trimmed.IsEmpty && trimmed[0] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            trimmed = trimmed[1..];
        if (trimmed.IsEmpty)
            return false;

        var sample = Encoding.UTF8.GetString(trimmed[..Math.Min(trimmed.Length, 32)]);
        return sample.StartsWith("<!doctype", StringComparison.OrdinalIgnoreCase)
            || sample.StartsWith("<html", StringComparison.OrdinalIgnoreCase)
            || sample.StartsWith("{", StringComparison.Ordinal);
    }

    private static Dictionary<string, string> ParseAttributes(string tag)
    {
        var attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match attribute in AttributeRegex.Matches(tag))
        {
            attributes[attribute.Groups[1].Value] = attribute.Groups[3].Success
                ? attribute.Groups[3].Value
                : attribute.Groups[4].Value;
        }

        return attributes;
    }

    private static void AddBracketedTags(string value, List<string> tagNames)
    {
        foreach (Match match in BracketedTagRegex.Matches(value))
        {
            var tagName = match.Groups["tag"].Value.Trim().TrimEnd('\\').Trim();
            if (!string.IsNullOrWhiteSpace(tagName) && !tagNames.Contains(tagName, StringComparer.OrdinalIgnoreCase))
                tagNames.Add(tagName);
        }
    }

    private static string StripBracketedText(string value)
    {
        var withoutBracketedTags = BracketedTagRegex.Replace(value, " ");
        return WhitespaceRegex.Replace(withoutBracketedTags, " ").Trim();
    }
}
