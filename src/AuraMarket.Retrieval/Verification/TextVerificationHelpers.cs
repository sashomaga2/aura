using System.Text.RegularExpressions;

namespace AuraMarket.Retrieval.Verification;

public static partial class TextVerificationHelpers
{
    private static readonly HashSet<string> KnownAbbreviations = new(StringComparer.OrdinalIgnoreCase)
    {
        "e.g",
        "i.e",
        "u.s",
        "u.k",
        "a.m",
        "p.m",
        "etc",
        "vs",
        "dr",
        "mr",
        "mrs",
        "ms",
        "prof",
        "inc",
        "ltd",
        "llc",
        "no",
        "dept",
        "approx",
        "est",
        "fig",
        "max",
        "min",
        "ref"
    };

    public static string NormalizeWhitespace(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        return WhitespaceRegex().Replace(text, " ").Trim();
    }

    public static string StripCitationMarkers(string text, IReadOnlySet<int>? refsToKeep = null)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var stripped = refsToKeep is null
            ? CitationMarkerOnlyRegex().Replace(text, string.Empty)
            : CitationMarkerRefRegex().Replace(text, match =>
                int.TryParse(match.Groups["ref"].Value, out var refNum) && refsToKeep.Contains(refNum)
                    ? match.Value
                    : string.Empty);

        var collapsed = NormalizeWhitespace(stripped);
        return SpaceBeforePunctuationRegex().Replace(collapsed, "$1");
    }

    public static IReadOnlyList<string> SplitSentences(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        var segments = new List<string>();
        var segmentStart = 0;
        var i = 0;

        while (i < normalized.Length)
        {
            var ch = normalized[i];
            if (ch is not '.' and not '!' and not '?')
            {
                i++;
                continue;
            }

            if (ch == '.')
            {
                if ((i > 0 && normalized[i - 1] == '.') ||
                    (i + 1 < normalized.Length && normalized[i + 1] == '.'))
                {
                    i++;
                    continue;
                }

                if (i > 0 &&
                    char.IsDigit(normalized[i - 1]) &&
                    i + 1 < normalized.Length &&
                    char.IsDigit(normalized[i + 1]))
                {
                    i++;
                    continue;
                }
            }

            var j = AdvancePastClosingAndInlineMarkers(normalized, i + 1);
            if (j < normalized.Length && !char.IsWhiteSpace(normalized[j]))
            {
                i++;
                continue;
            }

            if (ch == '.' && IsNonTerminatingPeriod(normalized, i, j))
            {
                i++;
                continue;
            }

            var segment = normalized[segmentStart..j].Trim();
            AddOrMergeSegment(segments, segment);

            while (j < normalized.Length && char.IsWhiteSpace(normalized[j]))
            {
                j++;
            }

            segmentStart = j;
            i = j;
        }

        if (segmentStart < normalized.Length)
        {
            var trailing = normalized[segmentStart..].Trim();
            AddOrMergeSegment(segments, trailing);
        }

        return segments;
    }

    private static int AdvancePastClosingAndInlineMarkers(string text, int index)
    {
        var j = index;
        while (j < text.Length)
        {
            if (text[j] is '"' or '\'' or ')' or '”' or '’')
            {
                j++;
                continue;
            }

            if (text[j] == '[')
            {
                var closeIdx = j + 1;
                while (closeIdx < text.Length && char.IsDigit(text[closeIdx]))
                {
                    closeIdx++;
                }

                if (closeIdx > j + 1 && closeIdx < text.Length && text[closeIdx] == ']')
                {
                    j = closeIdx + 1;
                    continue;
                }
            }

            break;
        }

        return j;
    }

    private static bool IsNonTerminatingPeriod(string text, int dotIndex, int boundaryEnd)
    {
        var tokenStart = dotIndex - 1;
        while (tokenStart >= 0 && (char.IsLetterOrDigit(text[tokenStart]) || text[tokenStart] == '.'))
        {
            tokenStart--;
        }

        tokenStart++;
        if (tokenStart >= dotIndex)
        {
            return false;
        }

        var token = text[tokenStart..dotIndex];
        if (KnownAbbreviations.Contains(token) && boundaryEnd < text.Length)
        {
            return true;
        }

        if (token.All(char.IsDigit))
        {
            var linePrefixStart = tokenStart - 1;
            while (linePrefixStart >= 0 && text[linePrefixStart] != '\n')
            {
                if (!char.IsWhiteSpace(text[linePrefixStart]))
                {
                    return false;
                }

                linePrefixStart--;
            }

            return true;
        }

        return false;
    }

    private static void AddOrMergeSegment(List<string> segments, string segment)
    {
        if (string.IsNullOrWhiteSpace(segment))
        {
            return;
        }

        var withoutMarkers = CitationMarkerOnlyRegex().Replace(segment, string.Empty).Trim();
        if (withoutMarkers.Length == 0)
        {
            if (segments.Count > 0)
            {
                segments[^1] = $"{segments[^1]} {segment}";
            }

            return;
        }

        segments.Add(segment);
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"\[\d+\]")]
    private static partial Regex CitationMarkerOnlyRegex();

    [GeneratedRegex(@"\[(?<ref>\d+)\]")]
    private static partial Regex CitationMarkerRefRegex();

    [GeneratedRegex(@"\s+([.,;!?)])")]
    private static partial Regex SpaceBeforePunctuationRegex();
}
