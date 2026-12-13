using AuraMarket.Retrieval.Models;

namespace AuraMarket.Retrieval.Abstractions;

/// <summary>
/// Layer 0 direct prompt-injection guard executed before vector/FTS retrieval and LLM calls.
/// </summary>
public interface IInputGuard
{
    Task<InputGuardResult> CheckQuestionAsync(string question, CancellationToken ct = default);
}
