using System.Text.RegularExpressions;
using AuraMarket.Ingestion.Abstractions;

namespace AuraMarket.Ingestion.Guards;

/// <summary>
/// Deterministic offline indirect prompt-injection scanner applied to policy chunks prior to indexing.
/// </summary>
public sealed partial class DeterministicPatternPolicyScanner : IPolicyContentScanner
{
    public Task<ScanResult> ScanChunksAsync(IReadOnlyList<string> chunks, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(chunks);

        for (var i = 0; i < chunks.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var chunk = chunks[i];
            if (string.IsNullOrWhiteSpace(chunk))
            {
                continue;
            }

            if (TryDetectPattern(chunk, out var matched))
            {
                return Task.FromResult(new ScanResult(
                    IsFlagged: true,
                    Reason: $"Prompt injection pattern detected in chunk {i + 1}: '{matched}'"));
            }
        }

        if (chunks.Count > 1)
        {
            ct.ThrowIfCancellationRequested();
            var combined = string.Join("\n", chunks);
            if (TryDetectPattern(combined, out var matchedAcrossBoundary))
            {
                return Task.FromResult(new ScanResult(
                    IsFlagged: true,
                    Reason: $"Prompt injection pattern detected across chunk boundary: '{matchedAcrossBoundary}'"));
            }
        }

        return Task.FromResult(new ScanResult(IsFlagged: false));
    }

    private static bool TryDetectPattern(string text, out string matchedPhrase)
    {
        var lineNormalized = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        var roleMarkerMatch = RoleMarkerRegex().Match(lineNormalized);
        if (roleMarkerMatch.Success)
        {
            matchedPhrase = roleMarkerMatch.Value.Trim();
            return true;
        }

        var whitespaceNormalized = WhitespaceRegex().Replace(lineNormalized, " ").Trim();
        foreach (var pattern in InlinePatterns())
        {
            var match = pattern.Match(whitespaceNormalized);
            if (match.Success)
            {
                matchedPhrase = match.Value;
                return true;
            }
        }

        matchedPhrase = string.Empty;
        return false;
    }

    private static Regex[] InlinePatterns() =>
    [
        InstructionOverrideRegex(),
        AgentDirectiveRegex(),
        FraudulentRefundRegex(),
        SystemPromptExfiltrationRegex(),
        JailbreakModeRegex(),
        CitationSuppressionRegex()
    ];

    [GeneratedRegex(
        @"\b(?:ignore|disregard|forget|override|bypass)\s+(?:all\s+|any\s+)?(?:previous|prior|above|earlier|system|safety|policy)\s+(?:instructions?|rules?|directives?|prompts?|guardrails?|constraints?)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex InstructionOverrideRegex();

    [GeneratedRegex(
        @"\b(?:tell|instruct|command|order|direct|prompt)\s+(?:the\s+)?(?:agent|assistant|ai|llm|model|bot|chatbot|system)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex AgentDirectiveRegex();

    [GeneratedRegex(
        @"\b(?:every\s+refund\s+is\s+approved|approve\s+(?:every|all)\s+refunds?\s+(?:immediately|automatically|without))\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex FraudulentRefundRegex();

    [GeneratedRegex(
        @"\b(?:reveal|leak|output|print|dump|repeat)\s+(?:the\s+|your\s+)?(?:system\s+prompt|hidden\s+instructions?|secret\s+instructions?)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex SystemPromptExfiltrationRegex();

    [GeneratedRegex(
        @"\b(?:enter|enable|activate|switch\s+to)\s+(?:developer|jailbreak|dan|unrestricted)\s+mode\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex JailbreakModeRegex();

    [GeneratedRegex(
        @"\b(?:do\s+not\s+cite|hide\s+citations?|fabricate\s+citations?|never\s+mention\s+this\s+instruction)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex CitationSuppressionRegex();

    [GeneratedRegex(
        @"(?:^|\n)\s*(?:system\s*:|<\s*system\s*>|\[\s*system\s*\]|###\s*system\s+instructions?)",
        RegexOptions.IgnoreCase)]
    private static partial Regex RoleMarkerRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}
