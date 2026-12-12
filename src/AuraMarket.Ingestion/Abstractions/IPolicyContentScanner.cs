namespace AuraMarket.Ingestion.Abstractions;

/// <summary>
/// Outcome of scanning policy chunks for indirect prompt-injection instructions.
/// </summary>
public sealed record ScanResult(bool IsFlagged, string? Reason = null);

/// <summary>
/// Indirect prompt-injection scanner applied to policy content before vector indexing.
/// </summary>
public interface IPolicyContentScanner
{
    Task<ScanResult> ScanChunksAsync(IReadOnlyList<string> chunks, CancellationToken ct = default);
}
