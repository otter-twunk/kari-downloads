using System.Diagnostics;
using System.Text.RegularExpressions;
using Cove.Core.DTOs;
using Cove.Core.Interfaces;
using Cove.Plugins;

namespace BatchDownloader;

/// <summary>
/// Short-circuits URL matching through host-specific <see cref="IDownloaderProvider"/> extensions
/// before falling back to <see cref="IDownloaderService.MatchUrlAsync"/>.
///
/// Cove's <see cref="IDownloaderService.MatchUrlAsync"/> invokes every installed provider whose
/// patterns match, including wildcard providers like <c>yt-dlp</c> (which spawns a Python process
/// and fetches the page again, adding 10+ seconds per URL and sending unpaced hits to rate-limited
/// firewalls such as justthegays.com's Sucuri proxy). When a dedicated site provider already owns
/// the URL's host and returns a non-diverted match, we return it directly without touching wildcard
/// providers.
/// </summary>
internal static class DedicatedDownloaderMatcher
{
    private static readonly TimeSpan NetworkPaceThreshold = TimeSpan.FromMilliseconds(25);

    private static volatile ExtensionManager? _extensionManager;
    private static volatile IReadOnlyList<IDownloaderProvider>? _providersOverride;

    public static void AttachExtensionManager(ExtensionManager? extensionManager)
        => _extensionManager = extensionManager;

    internal static void SetProvidersForTests(IReadOnlyList<IDownloaderProvider>? providers)
        => _providersOverride = providers;

    public static async Task<IReadOnlyList<DownloaderMatchDto>> MatchUrlAsync(
        string url,
        IDownloaderService fallbackService,
        CancellationToken ct)
    {
        var providers = _providersOverride ?? _extensionManager?.GetDownloaderProviders();
        if (providers != null && providers.Count > 0)
        {
            var dedicatedProviders = FindDedicatedProvidersForUrl(url, providers);
            if (dedicatedProviders.Count > 0)
            {
                var diverted = false;
                var matches = await HostPacer.RunConditionalAsync(
                    url,
                    async () =>
                    {
                        var results = new List<DownloaderMatchDto>();
                        foreach (var (provider, descriptors) in dedicatedProviders)
                        {
                            ct.ThrowIfCancellationRequested();
                            DownloaderUrlMatch? match;
                            try
                            {
                                match = await provider.MatchAsync(url, ct);
                            }
                            catch (OperationCanceledException) when (ct.IsCancellationRequested)
                            {
                                throw;
                            }
                            catch
                            {
                                continue;
                            }

                            if (match == null)
                                continue;

                            if (match.Divert)
                            {
                                diverted = true;
                                return results;
                            }

                            var descriptor = descriptors.FirstOrDefault(d =>
                                string.Equals(d.Id, match.DownloaderId, StringComparison.OrdinalIgnoreCase))
                                ?? descriptors[0];

                            results.Add(new DownloaderMatchDto(
                                DownloaderId: match.DownloaderId,
                                DownloaderName: descriptor.Name,
                                SupportedEntity: descriptor.SupportedEntity.ToString(),
                                NormalizedUrl: match.NormalizedUrl,
                                Label: match.Label,
                                QualityOptions: match.QualityOptions?
                                    .Select(q => new DownloaderQualityOptionDto(q.Id, q.Label, q.Description))
                                    .ToList() ?? [],
                                SourceUrl: match.SourceUrl));
                        }

                        return results;
                    },
                    shouldPaceAfter: (_, elapsed) => elapsed >= NetworkPaceThreshold,
                    ct);

                if (!diverted && matches.Count > 0)
                    return matches;
            }
        }

        return await HostPacer.RunAsync(url, () => fallbackService.MatchUrlAsync(url, ct), ct);
    }

    internal static List<(IDownloaderProvider Provider, IReadOnlyList<DownloaderDescriptor> Descriptors)> FindDedicatedProvidersForUrl(
        string url,
        IReadOnlyList<IDownloaderProvider> providers)
    {
        var matched = new List<(IDownloaderProvider, IReadOnlyList<DownloaderDescriptor>)>();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return matched;

        foreach (var provider in providers)
        {
            IReadOnlyList<DownloaderDescriptor> descriptors;
            try
            {
                descriptors = provider.GetDownloaders();
            }
            catch
            {
                continue;
            }

            if (descriptors == null || descriptors.Count == 0)
                continue;

            var anyDedicatedMatch = false;
            foreach (var descriptor in descriptors)
            {
                if (descriptor.SupportedUrlPatterns == null)
                    continue;

                foreach (var pattern in descriptor.SupportedUrlPatterns)
                {
                    if (IsDedicatedPatternMatch(pattern, uri))
                    {
                        anyDedicatedMatch = true;
                        break;
                    }
                }

                if (anyDedicatedMatch)
                    break;
            }

            if (anyDedicatedMatch)
                matched.Add((provider, descriptors));
        }

        return matched;
    }

    /// <summary>
    /// Returns true only when <paramref name="pattern"/> is a concrete, host-specific URL pattern
    /// (excluding catch-all wildcards like <c>*</c>, <c>https://*</c>, or <c>http*://*/*</c>) and
    /// <paramref name="uri"/> matches it.
    /// </summary>
    internal static bool IsDedicatedPatternMatch(string? pattern, Uri uri)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return false;

        var trimmed = pattern.Trim();
        var schemeSep = trimmed.IndexOf("://", StringComparison.Ordinal);
        string? patternScheme = null;
        string remainder;
        if (schemeSep >= 0)
        {
            patternScheme = trimmed[..schemeSep];
            remainder = trimmed[(schemeSep + 3)..];
        }
        else
        {
            remainder = trimmed;
        }

        if (!string.IsNullOrEmpty(patternScheme))
        {
            if (string.Equals(patternScheme, "http*", StringComparison.OrdinalIgnoreCase)
                || string.Equals(patternScheme, "*", StringComparison.Ordinal))
            {
                if (!string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
            else if (!string.Equals(patternScheme, uri.Scheme, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        var slashIdx = remainder.IndexOf('/');
        var patternHost = slashIdx >= 0 ? remainder[..slashIdx] : remainder;
        var patternPath = slashIdx >= 0 ? remainder[slashIdx..] : "/*";

        if (string.IsNullOrWhiteSpace(patternHost))
            return false;

        // Strip optional port from patternHost if present
        var colonIdx = patternHost.IndexOf(':');
        if (colonIdx >= 0)
            patternHost = patternHost[..colonIdx];

        // Reject wildcard / non-host-specific patterns (e.g., "*", "*.*", "localhost" without domain? Allow concrete domains with a dot)
        var isSubdomainWildcard = patternHost.StartsWith("*.", StringComparison.Ordinal);
        var concreteHost = isSubdomainWildcard ? patternHost[2..] : patternHost;

        if (string.IsNullOrWhiteSpace(concreteHost)
            || concreteHost.Contains('*')
            || !concreteHost.Contains('.'))
        {
            return false;
        }

        var actualHost = uri.Host;
        var hostMatches = isSubdomainWildcard
            ? string.Equals(actualHost, concreteHost, StringComparison.OrdinalIgnoreCase)
              || actualHost.EndsWith("." + concreteHost, StringComparison.OrdinalIgnoreCase)
            : string.Equals(actualHost, concreteHost, StringComparison.OrdinalIgnoreCase);

        if (!hostMatches)
            return false;

        if (string.IsNullOrEmpty(patternPath) || patternPath == "/*")
            return true;

        var regexPattern = "^" + Regex.Escape(patternPath).Replace("\\*", ".*") + "$";
        return Regex.IsMatch(uri.PathAndQuery, regexPattern, RegexOptions.IgnoreCase);
    }
}
