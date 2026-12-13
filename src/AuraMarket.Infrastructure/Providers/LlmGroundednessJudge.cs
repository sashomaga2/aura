using System.Text;
using System.Text.RegularExpressions;
using AuraMarket.Retrieval.Abstractions;
using AuraMarket.Retrieval.Verification;

namespace AuraMarket.Infrastructure.Providers;

/// <summary>
/// Configuration for LLM-based sentence entailment verification.
/// </summary>
public sealed class LlmGroundednessJudgeOptions
{
    public string Endpoint { get; init; } = "http://localhost:11434";
    public string? ApiKey { get; init; }
    public string Model { get; init; } = "llama3.2";
}

/// <summary>
/// Groundedness judge combining deterministic exact number/duration checking with
/// an OpenAI-compatible / Ollama YES/NO entailment prompt failing closed on anything other than YES.
/// </summary>
public sealed partial class LlmGroundednessJudge : IGroundednessJudge
{
    private const string SystemPrompt =
        "You are a strict factual entailment judge. Answer ONLY YES or NO. " +
        "Reply YES only if every claim, condition, number, duration, and amount in the sentence " +
        "is directly entailed by the provided policy excerpts. Otherwise reply NO.";

    private readonly HttpClient _httpClient;
    private readonly LlmGroundednessJudgeOptions _options;
    private readonly Uri _requestUri;

    public LlmGroundednessJudge(HttpClient httpClient, LlmGroundednessJudgeOptions? options = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = options ?? new LlmGroundednessJudgeOptions();

        if (string.IsNullOrWhiteSpace(_options.Model))
        {
            throw new ArgumentException("LlmGroundednessJudge:Model must be specified.", nameof(options));
        }

        _requestUri = OpenAiCompatibleClientHelper.ResolveChatCompletionsUri(
            _httpClient,
            _options.Endpoint,
            "LlmGroundednessJudge");
    }

    public async Task<bool> IsEntailedAsync(
        string sentence,
        IReadOnlyList<string> citedChunkTexts,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sentence);
        ArgumentNullException.ThrowIfNull(citedChunkTexts);

        if (string.IsNullOrWhiteSpace(sentence) || citedChunkTexts.Count == 0)
        {
            return false;
        }

        if (!NumberDurationVerifier.AllNumbersAppearInChunks(sentence, citedChunkTexts))
        {
            return false;
        }

        var userPrompt = BuildUserPrompt(sentence, citedChunkTexts);
        var rawAnswer = await OpenAiCompatibleClientHelper.SendChatCompletionAsync(
            _httpClient,
            _requestUri,
            _options.ApiKey,
            _options.Model,
            temperature: 0.0,
            SystemPrompt,
            userPrompt,
            ct);

        if (string.IsNullOrWhiteSpace(rawAnswer))
        {
            return false;
        }

        return ExplicitYesRegex().IsMatch(rawAnswer.Trim());
    }

    private static string BuildUserPrompt(string sentence, IReadOnlyList<string> citedChunkTexts)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Policy excerpts:");
        for (var i = 0; i < citedChunkTexts.Count; i++)
        {
            sb.Append('[').Append(i + 1).Append("] ").AppendLine(citedChunkTexts[i]);
        }

        var cleanSentence = TextVerificationHelpers.StripCitationMarkers(sentence);

        sb.AppendLine();
        sb.Append("Sentence: ").AppendLine(cleanSentence);
        sb.Append("Answer (YES or NO):");
        return sb.ToString();
    }

    [GeneratedRegex(@"^yes[.!]?$", RegexOptions.IgnoreCase)]
    private static partial Regex ExplicitYesRegex();
}
