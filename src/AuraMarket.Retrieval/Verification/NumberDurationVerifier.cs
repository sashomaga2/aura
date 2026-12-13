using System.Text.RegularExpressions;

namespace AuraMarket.Retrieval.Verification;

/// <summary>
/// Deterministic exact-boundary verifier for numbers, decimals, currency amounts, percentages, and durations (RF1).
/// </summary>
public static partial class NumberDurationVerifier
{
    private const string NumberPrefixBoundary = @"(?<!\d\.)(?<!\d)";
    private const string NumberSuffixBoundary = @"(?!(?:\.\d|\d))";

    public static bool AllNumbersAppearInChunks(string sentence, IReadOnlyList<string> citedChunkTexts)
    {
        ArgumentNullException.ThrowIfNull(sentence);
        ArgumentNullException.ThrowIfNull(citedChunkTexts);

        var withoutMarkers = CitationMarkerRegex().Replace(sentence, " ");
        var normalizedSentence = NormalizeNumberFormatting(withoutMarkers);

        var matches = TokenExtractionRegex().Matches(normalizedSentence);
        if (matches.Count == 0)
        {
            return true;
        }

        var normalizedChunks = citedChunkTexts
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(NormalizeNumberFormatting)
            .ToList();

        if (normalizedChunks.Count == 0)
        {
            return false;
        }

        foreach (Match match in matches)
        {
            if (!MatchAppearsInAnyChunk(match, normalizedChunks))
            {
                return false;
            }
        }

        return true;
    }

    private static bool MatchAppearsInAnyChunk(Match match, List<string> normalizedChunks)
    {
        string pattern;

        if (match.Groups["currency"].Success)
        {
            var symbol = Regex.Escape(match.Groups["currency"].Value);
            var number = Regex.Escape(match.Groups["currNum"].Value);
            pattern = $"{NumberPrefixBoundary}{symbol}\\s*{number}{NumberSuffixBoundary}";
        }
        else if (match.Groups["pctNum"].Success)
        {
            var number = Regex.Escape(match.Groups["pctNum"].Value);
            pattern = $"{NumberPrefixBoundary}{number}\\s*%";
        }
        else if (match.Groups["durNum"].Success)
        {
            var number = Regex.Escape(match.Groups["durNum"].Value);
            var modifier = match.Groups["durMod"].Success
                ? $"{Regex.Escape(match.Groups["durMod"].Value)}[-\\s]+"
                : @"(?:(?:business|calendar|working)[-\s]+)?";
            var unitStem = Regex.Escape(SingularizeUnit(match.Groups["durUnit"].Value));
            pattern = $"{NumberPrefixBoundary}{number}[-\\s]+{modifier}{unitStem}s?\\b";
        }
        else
        {
            var number = Regex.Escape(match.Groups["num"].Value);
            pattern = $"{NumberPrefixBoundary}{number}{NumberSuffixBoundary}";
        }

        var regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return normalizedChunks.Any(chunk => regex.IsMatch(chunk));
    }

    private static string NormalizeNumberFormatting(string input)
    {
        var whitespaceCollapsed = TextVerificationHelpers.NormalizeWhitespace(input);
        return ThousandsCommaRegex().Replace(whitespaceCollapsed, string.Empty);
    }

    private static string SingularizeUnit(string unit)
    {
        return unit.EndsWith('s') && unit.Length > 1
            ? unit[..^1]
            : unit;
    }

    [GeneratedRegex(@"\[\d+\]")]
    private static partial Regex CitationMarkerRegex();

    [GeneratedRegex(@"(?<=\d),(?=\d{3}(?!\d))")]
    private static partial Regex ThousandsCommaRegex();

    [GeneratedRegex(
        @"(?<![\d.])(?:(?<currency>[$€£])\s*(?<currNum>\d+(?:\.\d+)?)(?!(?:\.\d|\d))|(?<pctNum>\d+(?:\.\d+)?)\s*%|(?<durNum>\d+(?:\.\d+)?)[-\s]+(?:(?<durMod>business|calendar|working)[-\s]+)?(?<durUnit>days?|weeks?|months?|years?|hours?|minutes?)\b|(?<num>\d+(?:\.\d+)?)(?!(?:\.\d|\d)))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TokenExtractionRegex();
}
