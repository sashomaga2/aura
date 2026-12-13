using System.Text.RegularExpressions;
using AuraMarket.Retrieval.Models;

namespace AuraMarket.Retrieval.Verification;

/// <summary>
/// Deterministic citation verification (AC4, AC4a) and sentence-level citation coverage enforcement (AC4b).
/// </summary>
public sealed partial class CitationVerifier
{
    public VerifiedDraft VerifyAndFilter(ChatDraft draft, IReadOnlyList<RetrievedChunk> guardedChunks)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(guardedChunks);

        if (string.IsNullOrWhiteSpace(draft.Answer) ||
            guardedChunks.Count == 0 ||
            draft.Citations is null ||
            draft.Citations.Count == 0)
        {
            return new VerifiedDraft([], []);
        }

        var normalizedChunks = new string[guardedChunks.Count];
        for (var i = 0; i < guardedChunks.Count; i++)
        {
            normalizedChunks[i] = TextVerificationHelpers.NormalizeWhitespace(guardedChunks[i].Content);
        }

        var verifiedCitations = new List<VerifiedCitation>();
        var seenCitationKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var candidate in draft.Citations)
        {
            if (candidate.Ref < 1 || candidate.Ref > guardedChunks.Count)
            {
                continue;
            }

            var normalizedExcerpt = TextVerificationHelpers.NormalizeWhitespace(candidate.Excerpt);
            if (string.IsNullOrWhiteSpace(normalizedExcerpt))
            {
                continue;
            }

            var normalizedChunk = normalizedChunks[candidate.Ref - 1];
            if (!normalizedChunk.Contains(normalizedExcerpt, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var dedupKey = $"{candidate.Ref}:{normalizedExcerpt}";
            if (!seenCitationKeys.Add(dedupKey))
            {
                continue;
            }

            verifiedCitations.Add(new VerifiedCitation(
                candidate.Ref,
                guardedChunks[candidate.Ref - 1],
                candidate.Excerpt.Trim()));
        }

        if (verifiedCitations.Count == 0)
        {
            return new VerifiedDraft([], []);
        }

        var validRefSet = verifiedCitations
            .Select(c => c.Ref)
            .ToHashSet();

        var sentences = TextVerificationHelpers.SplitSentences(draft.Answer);
        var survivingSentences = new List<VerifiedSentence>();
        var referencedRefs = new HashSet<int>();

        foreach (var rawSentence in sentences)
        {
            var matches = CitationMarkerRegex().Matches(rawSentence);
            if (matches.Count == 0)
            {
                continue;
            }

            var sentenceValidRefs = new List<int>();
            var hasInvalidMarker = false;

            foreach (Match match in matches)
            {
                if (int.TryParse(match.Groups["ref"].Value, out var refNum) && validRefSet.Contains(refNum))
                {
                    if (!sentenceValidRefs.Contains(refNum))
                    {
                        sentenceValidRefs.Add(refNum);
                    }
                }
                else
                {
                    hasInvalidMarker = true;
                }
            }

            if (sentenceValidRefs.Count == 0)
            {
                continue;
            }

            var cleanedText = hasInvalidMarker
                ? StripInvalidMarkers(rawSentence, validRefSet)
                : rawSentence.Trim();

            if (string.IsNullOrWhiteSpace(cleanedText))
            {
                continue;
            }

            survivingSentences.Add(new VerifiedSentence(cleanedText, sentenceValidRefs));
            foreach (var validRef in sentenceValidRefs)
            {
                referencedRefs.Add(validRef);
            }
        }

        if (survivingSentences.Count == 0)
        {
            return new VerifiedDraft([], []);
        }

        var survivingCitations = verifiedCitations
            .Where(c => referencedRefs.Contains(c.Ref))
            .ToList();

        return new VerifiedDraft(survivingSentences, survivingCitations);
    }

    private static string StripInvalidMarkers(string sentence, HashSet<int> validRefs)
    {
        var stripped = CitationMarkerRegex().Replace(sentence, match =>
        {
            if (int.TryParse(match.Groups["ref"].Value, out var refNum) && validRefs.Contains(refNum))
            {
                return match.Value;
            }

            return string.Empty;
        });

        var collapsed = TextVerificationHelpers.NormalizeWhitespace(stripped);
        return SpaceBeforePunctuationRegex().Replace(collapsed, "$1");
    }

    [GeneratedRegex(@"\[(?<ref>\d+)\]")]
    private static partial Regex CitationMarkerRegex();

    [GeneratedRegex(@"\s+([.,;!?])")]
    private static partial Regex SpaceBeforePunctuationRegex();
}
