using System.Text.RegularExpressions;
using AuraMarket.Retrieval.Abstractions;
using AuraMarket.Retrieval.Models;
using AuraMarket.Retrieval.Verification;

namespace AuraMarket.Retrieval.Providers;

/// <summary>
/// Deterministic offline chat provider that composes verbatim extractive sentences with [n] citations.
/// </summary>
public sealed partial class ExtractiveMockChatProvider : IChatProvider
{
    private const int DefaultMaxChunks = 3;

    private readonly int _maxChunks;

    public ExtractiveMockChatProvider(int maxChunks = DefaultMaxChunks)
    {
        if (maxChunks <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxChunks), "Max chunks must be positive.");
        }

        _maxChunks = maxChunks;
    }

    public Task<ChatDraft> GenerateDraftAsync(
        string question,
        IReadOnlyList<RetrievedChunk> guardedChunks,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(question);
        ArgumentNullException.ThrowIfNull(guardedChunks);
        ct.ThrowIfCancellationRequested();

        if (guardedChunks.Count == 0)
        {
            return Task.FromResult(new ChatDraft(string.Empty, []));
        }

        var queryTerms = ExtractTerms(question);
        var candidates = new List<(int Index, string Excerpt, int Overlap)>(guardedChunks.Count);

        for (var i = 0; i < guardedChunks.Count; i++)
        {
            var (excerpt, overlap) = SelectBestVerbatimSentence(guardedChunks[i].Content, queryTerms);
            if (!string.IsNullOrWhiteSpace(excerpt))
            {
                candidates.Add((i, excerpt, overlap));
            }
        }

        if (candidates.Count == 0)
        {
            return Task.FromResult(new ChatDraft(string.Empty, []));
        }

        var hasOverlap = candidates.Any(c => c.Overlap > 0);
        var selected = (hasOverlap
                ? candidates
                    .Where(c => c.Overlap > 0)
                    .OrderByDescending(c => c.Overlap)
                    .ThenBy(c => c.Index)
                    .Take(_maxChunks)
                    .OrderBy(c => c.Index)
                : candidates.Take(1))
            .ToList();

        var answerSentences = new List<string>(selected.Count);
        var citations = new List<DraftCitation>(selected.Count);

        foreach (var item in selected)
        {
            var refNum = item.Index + 1;
            var sentenceBody = item.Excerpt.TrimEnd('.', '!', '?');
            var terminalPunctuation = item.Excerpt.EndsWith('!') ? "!" : item.Excerpt.EndsWith('?') ? "?" : ".";

            answerSentences.Add($"{sentenceBody} [{refNum}]{terminalPunctuation}");
            citations.Add(new DraftCitation(refNum, item.Excerpt));
        }

        return Task.FromResult(new ChatDraft(string.Join(" ", answerSentences), citations));
    }

    private static (string Excerpt, int Overlap) SelectBestVerbatimSentence(string content, HashSet<string> queryTerms)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return (string.Empty, 0);
        }

        var normalizedLines = content
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => !HeadingLineRegex().IsMatch(line))
            .ToArray();

        var body = normalizedLines.Length > 0
            ? string.Join(" ", normalizedLines)
            : HeadingPrefixRegex().Replace(TextVerificationHelpers.NormalizeWhitespace(content), string.Empty);

        var sentences = TextVerificationHelpers.SplitSentences(body);
        if (sentences.Count == 0)
        {
            var fallback = TextVerificationHelpers.NormalizeWhitespace(body);
            return (fallback, ScoreOverlap(fallback, queryTerms));
        }

        var bestSentence = sentences[0];
        var bestScore = ScoreOverlap(bestSentence, queryTerms);

        for (var i = 1; i < sentences.Count; i++)
        {
            var score = ScoreOverlap(sentences[i], queryTerms);
            if (score > bestScore)
            {
                bestScore = score;
                bestSentence = sentences[i];
            }
        }

        return (bestSentence, bestScore);
    }

    private static int ScoreOverlap(string text, HashSet<string> queryTerms)
    {
        if (queryTerms.Count == 0)
        {
            return 0;
        }

        var textTerms = ExtractTerms(text);
        var overlap = 0;
        foreach (var term in queryTerms)
        {
            if (textTerms.Contains(term))
            {
                overlap++;
            }
        }

        return overlap;
    }

    private static HashSet<string> ExtractTerms(string text)
    {
        var terms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in TermRegex().Matches(text))
        {
            if (match.Value.Length >= 2)
            {
                terms.Add(match.Value);
            }
        }

        return terms;
    }

    [GeneratedRegex(@"^#{1,6}\s+")]
    private static partial Regex HeadingLineRegex();

    [GeneratedRegex(@"^#{1,6}\s+")]
    private static partial Regex HeadingPrefixRegex();

    [GeneratedRegex(@"[a-z0-9\-]+", RegexOptions.IgnoreCase)]
    private static partial Regex TermRegex();
}
