namespace AuraMarket.Retrieval.Models;

/// <summary>
/// Outcome of screening a user question at Layer 0 prior to retrieval and LLM generation.
/// </summary>
public sealed record InputGuardResult(bool IsFlagged, string? Reason = null);
