using AuraMarket.Retrieval.Abstractions;
using AuraMarket.Retrieval.Verification;

namespace AuraMarket.Retrieval.Providers;

/// <summary>
/// Offline groundedness judge enforcing deterministic exact number/duration verification
/// with pass-through (or optionally scripted) semantic entailment.
/// </summary>
public sealed class DeterministicPassThroughFakeJudge : IGroundednessJudge
{
    private readonly Func<string, IReadOnlyList<string>, bool>? _entailmentScript;

    public DeterministicPassThroughFakeJudge(
        Func<string, IReadOnlyList<string>, bool>? entailmentScript = null)
    {
        _entailmentScript = entailmentScript;
    }

    public Task<bool> IsEntailedAsync(
        string sentence,
        IReadOnlyList<string> citedChunkTexts,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(sentence) ||
            citedChunkTexts is null ||
            citedChunkTexts.Count == 0)
        {
            return Task.FromResult(false);
        }

        if (!NumberDurationVerifier.AllNumbersAppearInChunks(sentence, citedChunkTexts))
        {
            return Task.FromResult(false);
        }

        var isEntailed = _entailmentScript is null || _entailmentScript(sentence, citedChunkTexts);
        return Task.FromResult(isEntailed);
    }
}
