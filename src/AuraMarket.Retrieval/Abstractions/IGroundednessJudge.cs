namespace AuraMarket.Retrieval.Abstractions;

/// <summary>
/// Evaluates whether a single cited sentence is entailed by the text of its cited chunks.
/// </summary>
public interface IGroundednessJudge
{
    Task<bool> IsEntailedAsync(
        string sentence,
        IReadOnlyList<string> citedChunkTexts,
        CancellationToken ct = default);
}
