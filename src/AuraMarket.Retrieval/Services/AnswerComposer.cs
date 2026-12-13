using AuraMarket.Contracts;
using AuraMarket.Retrieval.Abstractions;
using AuraMarket.Retrieval.Models;
using AuraMarket.Retrieval.Verification;

namespace AuraMarket.Retrieval.Services;

/// <summary>
/// Defense-in-depth answer composer executing Layer 3a (citation ref + verbatim excerpt),
/// Layer 3b (sentence citation coverage), Layer 3c (number/duration check + groundedness judge),
/// orphan citation pruning, and fail-closed fallback on unverified content or provider outages.
/// </summary>
public sealed class AnswerComposer(
    IChatProvider chatProvider,
    CitationVerifier citationVerifier,
    IGroundednessJudge groundednessJudge,
    Action<string, Exception>? onProviderOutage = null)
{
    private readonly IChatProvider _chatProvider = chatProvider ?? throw new ArgumentNullException(nameof(chatProvider));
    private readonly CitationVerifier _citationVerifier = citationVerifier ?? throw new ArgumentNullException(nameof(citationVerifier));
    private readonly IGroundednessJudge _groundednessJudge = groundednessJudge ?? throw new ArgumentNullException(nameof(groundednessJudge));
    private readonly Action<string, Exception>? _onProviderOutage = onProviderOutage;

    public async Task<PolicyQueryResponse> ComposeAsync(
        string question,
        IReadOnlyList<RetrievedChunk> guardedChunks,
        DateTimeOffset snapshotAt,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(question);
        ArgumentNullException.ThrowIfNull(guardedChunks);

        if (guardedChunks.Count == 0)
        {
            return FailClosed(snapshotAt);
        }

        ChatDraft draft;
        try
        {
            draft = await _chatProvider.GenerateDraftAsync(question, guardedChunks, ct);
        }
        catch (Exception ex) when (ProviderOutageGuard.IsProviderOutageException(ex, ct))
        {
            _onProviderOutage?.Invoke("ChatProvider", ex);
            return FailClosed(snapshotAt);
        }

        var verified = _citationVerifier.VerifyAndFilter(draft, guardedChunks);
        if (verified.Sentences.Count == 0 || verified.Citations.Count == 0)
        {
            return FailClosed(snapshotAt);
        }

        var survivingSentences = new List<VerifiedSentence>(verified.Sentences.Count);
        var survivingRefs = new HashSet<int>();

        foreach (var sentence in verified.Sentences)
        {
            var citedChunkTexts = sentence.CitationRefs
                .Select(r => guardedChunks[r - 1].Content)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            if (citedChunkTexts.Length == 0)
            {
                continue;
            }

            if (!NumberDurationVerifier.AllNumbersAppearInChunks(sentence.Text, citedChunkTexts))
            {
                continue;
            }

            bool isEntailed;
            try
            {
                isEntailed = await _groundednessJudge.IsEntailedAsync(sentence.Text, citedChunkTexts, ct);
            }
            catch (Exception ex) when (ProviderOutageGuard.IsProviderOutageException(ex, ct))
            {
                _onProviderOutage?.Invoke("GroundednessJudge", ex);
                return FailClosed(snapshotAt);
            }

            if (isEntailed)
            {
                survivingSentences.Add(sentence);
                foreach (var r in sentence.CitationRefs)
                {
                    survivingRefs.Add(r);
                }
            }
        }

        if (survivingSentences.Count == 0 || survivingRefs.Count == 0)
        {
            return FailClosed(snapshotAt);
        }

        var finalCitations = verified.Citations
            .Where(c => survivingRefs.Contains(c.Ref))
            .Select(c => new CitationDto(
                c.Ref,
                c.Chunk.DocumentId,
                c.Chunk.MerchantId,
                c.Chunk.PolicyType,
                c.Chunk.VersionId,
                c.Chunk.VersionNumber,
                c.Chunk.ApprovedAt,
                c.Chunk.ApprovedBy,
                c.Excerpt))
            .ToList();

        if (finalCitations.Count == 0)
        {
            return FailClosed(snapshotAt);
        }

        var finalAnswer = string.Join(" ", survivingSentences.Select(s => s.Text));
        return new PolicyQueryResponse(finalAnswer, finalCitations, snapshotAt);
    }

    private static PolicyQueryResponse FailClosed(DateTimeOffset snapshotAt) =>
        new(ProblemDetailsConstants.NoApprovedPolicyAnswer, [], snapshotAt);
}
