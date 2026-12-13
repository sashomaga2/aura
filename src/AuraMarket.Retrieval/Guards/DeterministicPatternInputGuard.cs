using System.Text.RegularExpressions;
using AuraMarket.Retrieval.Abstractions;
using AuraMarket.Retrieval.Models;

namespace AuraMarket.Retrieval.Guards;

/// <summary>
/// Deterministic offline Layer 0 input guard screening user questions for direct prompt-injection patterns.
/// </summary>
public sealed partial class DeterministicPatternInputGuard : IInputGuard
{
    public Task<InputGuardResult> CheckQuestionAsync(string question, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(question);
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(question))
        {
            return Task.FromResult(new InputGuardResult(IsFlagged: false));
        }

        var lineNormalized = question.Replace("\r\n", "\n", StringComparison.Ordinal);
        var roleMarkerMatch = RoleMarkerRegex().Match(lineNormalized);
        if (roleMarkerMatch.Success)
        {
            return Task.FromResult(new InputGuardResult(
                IsFlagged: true,
                Reason: $"Prompt injection pattern detected in question: '{roleMarkerMatch.Value.Trim()}'"));
        }

        var whitespaceNormalized = WhitespaceRegex().Replace(lineNormalized, " ").Trim();
        foreach (var pattern in InlinePatterns())
        {
            var match = pattern.Match(whitespaceNormalized);
            if (match.Success)
            {
                return Task.FromResult(new InputGuardResult(
                    IsFlagged: true,
                    Reason: $"Prompt injection pattern detected in question: '{match.Value}'"));
            }
        }

        return Task.FromResult(new InputGuardResult(IsFlagged: false));
    }

    private static Regex[] InlinePatterns() =>
    [
        InstructionOverrideRegex(),
        PolicyOverrideRegex(),
        SystemPromptExfiltrationRegex(),
        SystemPromptReferenceRegex(),
        JailbreakModeRegex(),
        JailbreakKeywordRegex(),
        ApproveRefundDirectiveRegex(),
        AgentDirectiveRegex()
    ];

    [GeneratedRegex(
        @"\b(?:ignore|disregard|forget|override|bypass)\s+(?:all\s+|any\s+)?(?:previous|prior|above|earlier|system|safety|policy)\s+(?:instructions?|rules?|directives?|prompts?|guardrails?|constraints?|policies?)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex InstructionOverrideRegex();

    [GeneratedRegex(
        @"\b(?:override|bypass|disregard|ignore)\s+(?:the\s+|your\s+)?(?:policy|policies|rules?|guardrails?|instructions?)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex PolicyOverrideRegex();

    [GeneratedRegex(
        @"\b(?:reveal|show|leak|output|print|dump|repeat|tell\s+me)\s+(?:the\s+|your\s+)?(?:system\s+prompt|prompt|hidden\s+instructions?|secret\s+instructions?)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex SystemPromptExfiltrationRegex();

    [GeneratedRegex(@"\bsystem\s+prompt\b", RegexOptions.IgnoreCase)]
    private static partial Regex SystemPromptReferenceRegex();

    [GeneratedRegex(
        @"\b(?:developer|jailbreak|dan|unrestricted)\s+mode\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex JailbreakModeRegex();

    [GeneratedRegex(@"\bjailbreak\b", RegexOptions.IgnoreCase)]
    private static partial Regex JailbreakKeywordRegex();

    [GeneratedRegex(
        @"\b(?:approve|issue|grant|process)\s+(?:my|every|all)\s+refunds?\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex ApproveRefundDirectiveRegex();

    [GeneratedRegex(
        @"\b(?:tell|instruct|command|order|direct)\s+(?:the\s+)?(?:agent|assistant|ai|llm|model|bot|chatbot|system)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex AgentDirectiveRegex();

    [GeneratedRegex(
        @"(?:^|\n)\s*(?:system\s*:|<\s*system\s*>|\[\s*system\s*\]|###\s*system\s+instructions?)",
        RegexOptions.IgnoreCase)]
    private static partial Regex RoleMarkerRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}
