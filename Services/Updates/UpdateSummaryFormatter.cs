using System.Text;
using System.Text.RegularExpressions;

namespace KoAkademyDesktop.Services.Updates;

public sealed record ConciseUpdateSummary(
    string Headline,
    IReadOnlyList<string> Highlights,
    bool HasMoreDetails);

public static partial class UpdateSummaryFormatter
{
    public const string DefaultFallbackSummary = "Includes stability, security, and performance improvements.";

    private static readonly string[] BoilerplateSectionKeywords =
    [
        "deployment",
        "checksum",
        "checksums",
        "sha256",
        "sha-256",
        "verification",
        "installer verification",
        "full changelog",
        "build artifacts",
        "artifacts",
        "hashes",
    ];

    private static readonly HashSet<string> GenericSectionTitles = new(StringComparer.OrdinalIgnoreCase)
    {
        "what's new",
        "whats new",
        "release notes",
        "highlights",
        "changes",
        "changelog",
        "new features",
        "features",
        "improvements",
        "bug fixes",
        "fixes",
        "updates",
        "summary",
        "overview",
        "notes",
    };

    public static ConciseUpdateSummary Format(
        string? rawReleaseNotes,
        int maxHighlights = 3,
        int maxHighlightChars = 110,
        int maxTotalChars = 240)
    {
        if (string.IsNullOrWhiteSpace(rawReleaseNotes))
        {
            return new ConciseUpdateSummary(
                DefaultFallbackSummary,
                new[] { DefaultFallbackSummary },
                HasMoreDetails: false);
        }

        var safeMaxHighlights = Math.Max(1, maxHighlights);
        var safeMaxItemChars = Math.Max(16, maxHighlightChars);
        var safeMaxTotalChars = Math.Max(safeMaxItemChars, maxTotalChars);

        var normalizedLineEndings = rawReleaseNotes.Replace("\r\n", "\n").Replace('\r', '\n');
        var preprocessed = HtmlCommentRegex().Replace(normalizedLineEndings, "\n");
        var hadCodeBlock = false;
        if (LineFencedCodeBlockRegex().IsMatch(preprocessed))
        {
            hadCodeBlock = true;
            preprocessed = LineFencedCodeBlockRegex().Replace(preprocessed, "\n");
        }

        if (FencedCodeBlockRegex().IsMatch(preprocessed))
        {
            hadCodeBlock = true;
            preprocessed = FencedCodeBlockRegex().Replace(preprocessed, "\n");
        }

        // Also strip any unclosed trailing fenced code block (``` or ~~~).
        var unclosedBacktickIdx = preprocessed.IndexOf("```", StringComparison.Ordinal);
        var unclosedTildeIdx = preprocessed.IndexOf("~~~", StringComparison.Ordinal);
        var unclosedFenceIdx = (unclosedBacktickIdx, unclosedTildeIdx) switch
        {
            (>= 0, >= 0) => Math.Min(unclosedBacktickIdx, unclosedTildeIdx),
            (>= 0, < 0) => unclosedBacktickIdx,
            (< 0, >= 0) => unclosedTildeIdx,
            _ => -1,
        };
        if (unclosedFenceIdx >= 0)
        {
            hadCodeBlock = true;
            preprocessed = preprocessed[..unclosedFenceIdx];
        }

        // Strip Markdown images and links before splitting lines so multi-line link labels stay intact.
        preprocessed = StripMarkdownLinks(preprocessed);

        var candidates = new List<string>();
        var fallbackHeadings = new List<string>();
        var skippedBoilerplateOrExtra = hadCodeBlock;
        int? skippedSectionHeadingLevel = null;

        var lines = preprocessed.Split('\n');
        foreach (var rawLine in lines)
        {
            var trimmed = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                continue;
            }

            if (HorizontalRuleRegex().IsMatch(trimmed))
            {
                continue;
            }

            var headingMatch = HeadingRegex().Match(trimmed);
            if (headingMatch.Success)
            {
                var level = headingMatch.Groups[1].Value.Length;
                var headingText = CleanInlineMarkdown(headingMatch.Groups[2].Value);

                if (skippedSectionHeadingLevel is int activeSkipLevel && level <= activeSkipLevel)
                {
                    skippedSectionHeadingLevel = null;
                }

                if (IsBoilerplateHeading(headingText))
                {
                    skippedSectionHeadingLevel = level;
                    skippedBoilerplateOrExtra = true;
                    continue;
                }

                if (skippedSectionHeadingLevel is not null)
                {
                    skippedBoilerplateOrExtra = true;
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(headingText)
                    && !GenericSectionTitles.Contains(headingText)
                    && !VersionOnlyRegex().IsMatch(headingText))
                {
                    fallbackHeadings.Add(headingText);
                }

                continue;
            }

            if (skippedSectionHeadingLevel is not null)
            {
                skippedBoilerplateOrExtra = true;
                continue;
            }

            if (Sha256HashLineRegex().IsMatch(trimmed) || IsBoilerplateLine(trimmed))
            {
                skippedBoilerplateOrExtra = true;
                continue;
            }

            var isBulletOrQuote = ListPrefixRegex().IsMatch(trimmed) || trimmed.StartsWith('>');
            var cleaned = StripPrefixesAndMarkdown(trimmed);
            if (string.IsNullOrWhiteSpace(cleaned))
            {
                continue;
            }

            if (!isBulletOrQuote && cleaned.Length > safeMaxItemChars)
            {
                var sentences = SentenceSplitRegex().Split(cleaned);
                if (sentences.Length > 1)
                {
                    foreach (var sentence in sentences)
                    {
                        var cleanSentence = TrimTrailingPunctuation(sentence);
                        if (!string.IsNullOrWhiteSpace(cleanSentence))
                        {
                            candidates.Add(cleanSentence);
                        }
                    }

                    continue;
                }
            }

            candidates.Add(cleaned);
        }

        if (candidates.Count == 0 && fallbackHeadings.Count > 0)
        {
            candidates.AddRange(fallbackHeadings.Select(TrimTrailingPunctuation).Where(s => !string.IsNullOrWhiteSpace(s)));
        }

        if (candidates.Count == 0)
        {
            return new ConciseUpdateSummary(
                DefaultFallbackSummary,
                new[] { DefaultFallbackSummary },
                HasMoreDetails: skippedBoilerplateOrExtra);
        }

        var highlights = new List<string>(safeMaxHighlights);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var totalChars = 0;
        var hasMoreDetails = skippedBoilerplateOrExtra;

        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = TrimTrailingPunctuation(candidates[i]);
            if (string.IsNullOrWhiteSpace(candidate) || !seen.Add(candidate))
            {
                continue;
            }

            if (highlights.Count >= safeMaxHighlights)
            {
                hasMoreDetails = true;
                break;
            }

            var itemLimit = Math.Min(safeMaxItemChars, safeMaxTotalChars - totalChars);
            if (itemLimit <= 0)
            {
                hasMoreDetails = true;
                break;
            }

            string finalItem;
            if (candidate.Length > itemLimit)
            {
                if (highlights.Count > 0 && candidate.Length > safeMaxTotalChars - totalChars)
                {
                    hasMoreDetails = true;
                    break;
                }

                finalItem = TruncateAtWordBoundary(candidate, itemLimit);
                hasMoreDetails = true;
            }
            else
            {
                finalItem = candidate;
            }

            if (string.IsNullOrWhiteSpace(finalItem))
            {
                continue;
            }

            highlights.Add(finalItem);
            totalChars += finalItem.Length;

            if (totalChars >= safeMaxTotalChars && i < candidates.Count - 1)
            {
                hasMoreDetails = true;
                break;
            }
        }

        if (highlights.Count == 0)
        {
            return new ConciseUpdateSummary(
                DefaultFallbackSummary,
                new[] { DefaultFallbackSummary },
                HasMoreDetails: hasMoreDetails);
        }

        return new ConciseUpdateSummary(
            Headline: highlights[0],
            Highlights: highlights,
            HasMoreDetails: hasMoreDetails);
    }

    public static string FormatPlainText(
        string? rawReleaseNotes,
        int maxHighlights = 3,
        int maxTotalChars = 240)
    {
        var safeMaxTotalChars = Math.Max(16, maxTotalChars);
        var summary = Format(
            rawReleaseNotes,
            maxHighlights: maxHighlights,
            maxHighlightChars: Math.Min(110, safeMaxTotalChars),
            maxTotalChars: safeMaxTotalChars);

        if (summary.Highlights.Count == 0)
        {
            return TruncateAtWordBoundary(summary.Headline, safeMaxTotalChars);
        }

        const string separator = " • ";
        var sb = new StringBuilder();
        foreach (var item in summary.Highlights)
        {
            var needed = sb.Length == 0 ? item.Length : separator.Length + item.Length;
            if (sb.Length + needed > safeMaxTotalChars)
            {
                if (sb.Length == 0)
                {
                    sb.Append(TruncateAtWordBoundary(item, safeMaxTotalChars));
                }

                break;
            }

            if (sb.Length > 0)
            {
                sb.Append(separator);
            }

            sb.Append(item);
        }

        return sb.Length > 0 ? sb.ToString() : DefaultFallbackSummary;
    }

    private static bool IsBoilerplateHeading(string headingText)
    {
        if (string.IsNullOrWhiteSpace(headingText))
        {
            return false;
        }

        foreach (var keyword in BoilerplateSectionKeywords)
        {
            if (headingText.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsBoilerplateLine(string rawLine)
    {
        var cleaned = CleanInlineMarkdown(rawLine);
        if (cleaned.StartsWith("Full Changelog:", StringComparison.OrdinalIgnoreCase)
            || cleaned.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase)
            || cleaned.StartsWith("SHA-256:", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Skip generic repo/packaging descriptions that sometimes appear at the top of GitHub releases.
        return cleaned.Contains("self-contained .NET", StringComparison.OrdinalIgnoreCase)
            || (cleaned.Contains("Native WinUI 3", StringComparison.OrdinalIgnoreCase)
                && cleaned.Contains("administrative workspace", StringComparison.OrdinalIgnoreCase))
            || cleaned.StartsWith("Install via ", StringComparison.OrdinalIgnoreCase)
            || cleaned.StartsWith("Download the ", StringComparison.OrdinalIgnoreCase);
    }

    private static string StripPrefixesAndMarkdown(string rawLine)
    {
        var line = rawLine.Trim();
        line = BlockquoteRegex().Replace(line, string.Empty);
        line = ListPrefixRegex().Replace(line, string.Empty);
        line = TaskCheckboxRegex().Replace(line, string.Empty);
        line = HeadingPrefixRegex().Replace(line, string.Empty);
        return CleanInlineMarkdown(line);
    }

    private static string StripMarkdownLinks(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        var cleaned = MarkdownImageRegex().Replace(text, m => CollapseWhitespace(m.Groups[1].Value));
        cleaned = MarkdownLinkRegex().Replace(cleaned, m => CollapseWhitespace(m.Groups[1].Value));
        cleaned = ReferenceLinkRegex().Replace(cleaned, m => CollapseWhitespace(m.Groups[1].Value));
        return cleaned;
    }

    private static string CollapseWhitespace(string value) =>
        string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : WhitespaceRegex().Replace(value, " ").Trim();

    private static string CleanInlineMarkdown(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var cleaned = StripMarkdownLinks(text);
        cleaned = InlineCodeRegex().Replace(cleaned, "$1");
        cleaned = BoldDoubleAsteriskRegex().Replace(cleaned, "$1");
        cleaned = BoldDoubleUnderscoreRegex().Replace(cleaned, "$1");
        cleaned = StrikethroughRegex().Replace(cleaned, "$1");
        cleaned = ItalicAsteriskRegex().Replace(cleaned, "$1");
        cleaned = ItalicUnderscoreRegex().Replace(cleaned, "$1");
        cleaned = HtmlTagRegex().Replace(cleaned, string.Empty);

        // Remove any stray unmatched markdown wrapper characters.
        cleaned = cleaned.Replace("**", string.Empty, StringComparison.Ordinal)
            .Replace("__", string.Empty, StringComparison.Ordinal)
            .Replace("`", string.Empty, StringComparison.Ordinal);

        cleaned = WhitespaceRegex().Replace(cleaned, " ").Trim();
        return TrimTrailingPunctuation(cleaned);
    }

    private static string TrimTrailingPunctuation(string text)
    {
        var trimmed = text.Trim();
        return trimmed.TrimEnd('.', ',', ';', ':', '-', ' ');
    }

    private static string TruncateAtWordBoundary(string text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length <= maxLength)
        {
            return text;
        }

        if (maxLength <= 1)
        {
            return "…";
        }

        var sliceLength = AdjustSliceLengthForSurrogates(text, maxLength - 1);
        if (sliceLength <= 0)
        {
            return "…";
        }

        var candidate = text[..sliceLength];
        var lastSpace = candidate.LastIndexOf(' ');
        if (lastSpace >= sliceLength / 2)
        {
            var wordEnd = AdjustSliceLengthForSurrogates(candidate, lastSpace);
            candidate = candidate[..wordEnd];
        }

        candidate = TrimTrailingPunctuation(candidate);
        if (!string.IsNullOrEmpty(candidate))
        {
            var safeCandidateLen = AdjustSliceLengthForSurrogates(candidate, candidate.Length);
            return candidate[..safeCandidateLen] + "…";
        }

        var fallback = text[..sliceLength].TrimEnd();
        var safeFallbackLen = AdjustSliceLengthForSurrogates(fallback, fallback.Length);
        return fallback[..safeFallbackLen] + "…";
    }

    private static int AdjustSliceLengthForSurrogates(string text, int length)
    {
        if (length <= 0)
        {
            return 0;
        }

        var clamped = Math.Min(length, text.Length);
        if (clamped > 0 && char.IsHighSurrogate(text[clamped - 1]))
        {
            clamped--;
        }

        return clamped;
    }

    [GeneratedRegex(@"<!--[\s\S]*?-->")]
    private static partial Regex HtmlCommentRegex();

    [GeneratedRegex(@"(?m)^[ \t]*(?<fence>`{3,}|~{3,})[^\n]*\n[\s\S]*?(?:^[ \t]*\k<fence>[ \t]*$|\z)")]
    private static partial Regex LineFencedCodeBlockRegex();

    [GeneratedRegex(@"(?<fence>`{3,}|~{3,})[\s\S]*?\k<fence>")]
    private static partial Regex FencedCodeBlockRegex();

    [GeneratedRegex(@"^\s*([-*_])(?:\s*\1){2,}\s*$")]
    private static partial Regex HorizontalRuleRegex();

    [GeneratedRegex(@"^\s{0,3}(#{1,6})\s+(.+?)\s*#*\s*$")]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"^\s{0,3}#{1,6}\s+")]
    private static partial Regex HeadingPrefixRegex();

    [GeneratedRegex(@"^(?:\s*>\s*)+")]
    private static partial Regex BlockquoteRegex();

    [GeneratedRegex(@"^\s*(?:[-*+•]|(?:\d+[.)]))\s+")]
    private static partial Regex ListPrefixRegex();

    [GeneratedRegex(@"^\[[ xX]\]\s+")]
    private static partial Regex TaskCheckboxRegex();

    [GeneratedRegex(@"^v?\d+\.\d+(?:\.\d+)?(?:[-+][0-9A-Za-z.-]+)?$", RegexOptions.IgnoreCase)]
    private static partial Regex VersionOnlyRegex();

    [GeneratedRegex(@"^[0-9a-fA-F]{64}\s+\*?[^\s]+$")]
    private static partial Regex Sha256HashLineRegex();

    [GeneratedRegex(@"!\[([^\]]*)\]\(\s*(?:(?:[^()\s]|\([^()\s]*\))+|<[^>\n]+>)(?:\s+""[^""]*"")?\s*\)")]
    private static partial Regex MarkdownImageRegex();

    [GeneratedRegex(@"\[([^\]]+)\]\(\s*(?:(?:[^()\s]|\([^()\s]*\))+|<[^>\n]+>)(?:\s+""[^""]*"")?\s*\)")]
    private static partial Regex MarkdownLinkRegex();

    [GeneratedRegex(@"\[([^\]]+)\]\[[^\]]*\]")]
    private static partial Regex ReferenceLinkRegex();

    [GeneratedRegex(@"`([^`]+)`")]
    private static partial Regex InlineCodeRegex();

    [GeneratedRegex(@"\*\*(.+?)\*\*")]
    private static partial Regex BoldDoubleAsteriskRegex();

    [GeneratedRegex(@"__(.+?)__")]
    private static partial Regex BoldDoubleUnderscoreRegex();

    [GeneratedRegex(@"~~(.+?)~~")]
    private static partial Regex StrikethroughRegex();

    [GeneratedRegex(@"\*(.+?)\*")]
    private static partial Regex ItalicAsteriskRegex();

    [GeneratedRegex(@"(?<!\w)_(.+?)_(?!\w)")]
    private static partial Regex ItalicUnderscoreRegex();

    [GeneratedRegex(@"</?[a-zA-Z][a-zA-Z0-9-]*(?:\s[^<>]*)?/?>")]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"(?<=[.!?])\s+")]
    private static partial Regex SentenceSplitRegex();
}
