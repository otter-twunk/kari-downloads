using System.Text.RegularExpressions;

namespace KariDownloads.Tests;

/// <summary>
/// Enforces the Cove media output spec at build time: every <c>DownloaderResult</c> a downloader returns must go
/// through <c>MediaFinalizer.CompleteVideoAsync</c>, unless the line above says <c>// media-spec: not video</c>
/// (and the result carries no video metadata). See MEDIA-OUTPUT-SPEC.md.
/// </summary>
public sealed class DownloaderConformanceTests
{
    internal const string OptOutMarker = "media-spec: not video";

    private static readonly Regex ProviderClass = new(@"class\s+\w+\s*:[^{]*\bIDownloaderProvider\b", RegexOptions.Compiled);
    private static readonly Regex ExplicitResult = new(@"\bnew\s+DownloaderResult\s*\(", RegexOptions.Compiled);
    private static readonly Regex TargetTypedReturn = new(@"\breturn\s+new\s*\(", RegexOptions.Compiled);
    private static readonly Regex DownloadAsyncDecl = new(@"Task<DownloaderResult\?>\s+DownloadAsync\s*\(", RegexOptions.Compiled);

    public static TheoryData<string> DownloaderSources()
    {
        var data = new TheoryData<string>();
        foreach (var file in ProviderFiles())
            data.Add(Path.GetRelativePath(RepoRoot(), file).Replace('\\', '/'));
        return data;
    }

    [Theory]
    [MemberData(nameof(DownloaderSources))]
    public void EveryVideoResult_GoesThroughMediaFinalizer(string relativePath)
    {
        var source = File.ReadAllText(Path.Combine(RepoRoot(), relativePath));
        var violations = FindViolations(source);
        Assert.True(violations.Count == 0,
            $"{relativePath} returns DownloaderResult without MediaFinalizer.CompleteVideoAsync (see MEDIA-OUTPUT-SPEC.md):\n"
            + string.Join("\n", violations));
    }

    [Fact]
    public void Scan_FindsTheRepositoryDownloaders()
    {
        var names = ProviderFiles().Select(Path.GetFileNameWithoutExtension).ToList();
        foreach (var expected in new[]
                 {
                     "Gay0dayDownloaderExtension", "GayFappyDownloaderExtension", "GayporntubeDownloaderExtension",
                     "ThisvidDownloaderExtension", "XcomDownloaderExtension", "JustTheGaysComDownloaderExtension",
                     "JustTheGaysTvDownloaderExtension", "BoyfriendtvDownloaderExtension"
                 })
        {
            Assert.Contains(expected, names);
        }
    }

    [Fact]
    public void Checker_FlagsBareResultsAndAcceptsWrappedOrMarkedOnes()
    {
        const string bare = """
            class D : CoveExtensionBase, IDownloaderProvider
            {
                public async Task<DownloaderResult?> DownloadAsync(DownloaderRequest r, IDownloaderHost host, CancellationToken ct)
                {
                    return new DownloaderResult(LocalPath: "a.mp4", InlineVideoMetadata: new ScrapedVideoDto());
                }
            }
            """;
        const string targetTyped = """
            class D : CoveExtensionBase, IDownloaderProvider
            {
                public async Task<DownloaderResult?> DownloadAsync(DownloaderRequest r, IDownloaderHost host, CancellationToken ct)
                {
                    if (x) { return new(path, "n.mp4", InlineVideoMetadata: v); }
                    return null;
                }
                private Photos Inspect() { return new(title, urls); }
            }
            """;
        const string good = """
            class D : CoveExtensionBase, IDownloaderProvider
            {
                public async Task<DownloaderResult?> DownloadAsync(DownloaderRequest r, IDownloaderHost host, CancellationToken ct)
                {
                    if (gallery)
                    {
                        // media-spec: not video (gallery result, MediaFinalizer applies to video only)
                        return new DownloaderResult(LocalPath: "g.zip", InlineGalleryMetadata: g);
                    }
                    return await MediaFinalizer.CompleteVideoAsync(new DownloaderResult(
                        LocalPath: "a.mp4",
                        InlineVideoMetadata: new ScrapedVideoDto { Title = "x; y" }), host, ffmpeg, ct);
                }
            }
            """;
        const string markedVideo = """
            class D : CoveExtensionBase, IDownloaderProvider
            {
                public async Task<DownloaderResult?> DownloadAsync(DownloaderRequest r, IDownloaderHost host, CancellationToken ct)
                {
                    // media-spec: not video
                    return new DownloaderResult(LocalPath: "a.mp4", InlineVideoMetadata: v);
                }
            }
            """;

        Assert.Single(FindViolations(bare));
        Assert.Single(FindViolations(targetTyped));
        Assert.Empty(FindViolations(good));
        Assert.Single(FindViolations(markedVideo));
    }

    /// <summary>Returns one message per non-conforming DownloaderResult construction in a downloader source file.</summary>
    internal static List<string> FindViolations(string source)
    {
        source = source.Replace("\r\n", "\n");
        // Blank out comments and string/char literal contents (keeping offsets) so that braces, parentheses and
        // semicolons inside them never count as code.
        var masked = MaskCommentsAndStrings(source);

        var sites = ExplicitResult.Matches(masked).Select(m => m.Index).ToList();
        foreach (Match decl in DownloadAsyncDecl.Matches(masked))
        {
            var bodyStart = masked.IndexOf('{', decl.Index);
            if (bodyStart < 0)
                continue;
            var bodyEnd = MatchBrace(masked, bodyStart);
            foreach (Match ret in TargetTypedReturn.Matches(masked[..bodyEnd], bodyStart))
                sites.Add(ret.Index);
        }

        var violations = new List<string>();
        foreach (var site in sites.Distinct().Order())
        {
            var statementStart = masked.LastIndexOfAny([';', '{', '}'], site) + 1;
            var statement = masked[statementStart..site];
            if (statement.Contains("MediaFinalizer.CompleteVideoAsync(", StringComparison.Ordinal))
                continue;

            var open = masked.IndexOf('(', site);
            var close = MatchParen(masked, open);
            var arguments = masked[open..close];
            var marked = source[statementStart..site].Contains(OptOutMarker, StringComparison.Ordinal);
            if (marked && !arguments.Contains("InlineVideoMetadata", StringComparison.Ordinal))
                continue;

            var line = source[..site].Count(c => c == '\n') + 1;
            violations.Add(marked
                ? $"  line {line}: marked '{OptOutMarker}' but carries InlineVideoMetadata"
                : $"  line {line}: wrap it as `return await MediaFinalizer.CompleteVideoAsync(new DownloaderResult(...), host, ffmpegPath, ct);` "
                  + $"or, for a gallery/image/audio result, put `// {OptOutMarker} (...)` on the line above");
        }
        return violations;
    }

    private static int MatchBrace(string s, int open) => MatchPair(s, open, '{', '}');

    private static int MatchParen(string s, int open) => MatchPair(s, open, '(', ')');

    private static int MatchPair(string masked, int open, char opening, char closing)
    {
        var depth = 0;
        for (var i = open; i < masked.Length; i++)
        {
            if (masked[i] == opening)
                depth++;
            else if (masked[i] == closing && --depth == 0)
                return i;
        }
        return masked.Length - 1;
    }

    /// <summary>
    /// Replaces comment text and the contents of string/char literals with spaces. Handles // and /* */ comments,
    /// regular, verbatim (@"") and raw (""") strings, and interpolated forms of each (their holes are blanked too).
    /// </summary>
    internal static string MaskCommentsAndStrings(string source)
    {
        var chars = source.ToCharArray();
        var i = 0;
        void Blank(int from, int to)
        {
            for (var k = from; k < to && k < chars.Length; k++)
            {
                if (chars[k] != '\n')
                    chars[k] = ' ';
            }
        }

        while (i < chars.Length)
        {
            var c = source[i];
            if (c == '/' && i + 1 < chars.Length && source[i + 1] == '/')
            {
                var end = source.IndexOf('\n', i);
                end = end < 0 ? source.Length : end;
                Blank(i, end);
                i = end;
            }
            else if (c == '/' && i + 1 < chars.Length && source[i + 1] == '*')
            {
                var end = source.IndexOf("*/", i + 2, StringComparison.Ordinal);
                end = end < 0 ? source.Length : end + 2;
                Blank(i, end);
                i = end;
            }
            else if (c == '"' && string.CompareOrdinal(source, i, "\"\"\"", 0, 3) == 0)
            {
                var quotes = 3;
                while (i + quotes < source.Length && source[i + quotes] == '"')
                    quotes++;
                var fence = new string('"', quotes);
                var end = source.IndexOf(fence, i + quotes, StringComparison.Ordinal);
                end = end < 0 ? source.Length : end;
                Blank(i + quotes, end);
                i = end + quotes;
            }
            else if (c == '"')
            {
                var verbatim = i > 0 && (source[i - 1] == '@' || (i > 1 && source[i - 1] == '$' && source[i - 2] == '@'));
                var j = i + 1;
                while (j < source.Length)
                {
                    if (verbatim && source[j] == '"' && j + 1 < source.Length && source[j + 1] == '"')
                        j += 2;
                    else if (!verbatim && source[j] == '\\')
                        j += 2;
                    else if (source[j] == '"' || (!verbatim && source[j] == '\n'))
                        break;
                    else
                        j++;
                }
                Blank(i + 1, j);
                i = j + 1;
            }
            else if (c == '\'')
            {
                var j = i + 1;
                while (j < source.Length && source[j] != '\'' && source[j] != '\n')
                    j += source[j] == '\\' ? 2 : 1;
                Blank(i + 1, j);
                i = j + 1;
            }
            else
            {
                i++;
            }
        }
        return new string(chars);
    }

    private static IEnumerable<string> ProviderFiles()
    {
        var extensions = Path.Combine(RepoRoot(), "extensions");
        return Directory.EnumerateFiles(extensions, "*.cs", SearchOption.AllDirectories)
            .Where(f => !IsUnder(f, "bin") && !IsUnder(f, "obj") && !IsUnder(f, "Shared"))
            .Where(f => ProviderClass.IsMatch(File.ReadAllText(f)))
            .Order(StringComparer.Ordinal);
    }

    private static bool IsUnder(string file, string folder)
        => file.Replace('\\', '/').Contains("/" + folder + "/", StringComparison.OrdinalIgnoreCase);

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "extensions", "catalog.json")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Could not find the repository root (extensions/catalog.json).");
    }
}
