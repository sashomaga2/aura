using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AuraMarket.Retrieval.Abstractions;
using AuraMarket.Retrieval.Models;

namespace AuraMarket.Infrastructure.Providers;

/// <summary>
/// Configuration for OpenAI-compatible or Ollama /v1/chat/completions providers.
/// </summary>
public sealed class OpenAiCompatibleChatOptions
{
    public string Endpoint { get; init; } = "http://localhost:11434";
    public string? ApiKey { get; init; }
    public string Model { get; init; } = "llama3.2";
    public double Temperature { get; init; } = 0.0;
}

/// <summary>
/// OpenAI-compatible / Ollama HTTP chat client generating cited JSON drafts with fail-closed JSON parsing.
/// </summary>
public sealed class OpenAiCompatibleChatProvider : IChatProvider
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private const string SystemPrompt =
        """
        You are a policy support assistant. Answer the user's question using ONLY the numbered policy chunks [1]..[N] provided below.
        Rules:
        1. Every sentence in "answer" must contain at least one inline citation marker [n] matching a provided chunk.
        2. Every citation in "citations" must include the 1-based "ref" and an exact verbatim "excerpt" copied from chunk [ref].
        3. Return strictly valid JSON with no surrounding prose:
           {"answer":"...","citations":[{"ref":1,"excerpt":"..."}]}
        4. If the provided chunks do not support an answer, return {"answer":"","citations":[]}.
        """;

    private readonly HttpClient _httpClient;
    private readonly OpenAiCompatibleChatOptions _options;
    private readonly Uri _requestUri;

    public OpenAiCompatibleChatProvider(HttpClient httpClient, OpenAiCompatibleChatOptions? options = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = options ?? new OpenAiCompatibleChatOptions();

        if (string.IsNullOrWhiteSpace(_options.Model))
        {
            throw new ArgumentException("OpenAiCompatibleChat:Model must be specified.", nameof(options));
        }

        _requestUri = OpenAiCompatibleClientHelper.ResolveChatCompletionsUri(
            _httpClient,
            _options.Endpoint,
            "OpenAiCompatibleChat");
    }

    public async Task<ChatDraft> GenerateDraftAsync(
        string question,
        IReadOnlyList<RetrievedChunk> guardedChunks,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(question);
        ArgumentNullException.ThrowIfNull(guardedChunks);

        if (guardedChunks.Count == 0 || string.IsNullOrWhiteSpace(question))
        {
            return new ChatDraft(string.Empty, []);
        }

        var userPrompt = BuildUserPrompt(question, guardedChunks);
        var rawContent = await OpenAiCompatibleClientHelper.SendChatCompletionAsync(
            _httpClient,
            _requestUri,
            _options.ApiKey,
            _options.Model,
            _options.Temperature,
            SystemPrompt,
            userPrompt,
            ct);

        return ParseDraftOrFailClosed(rawContent);
    }

    private static string BuildUserPrompt(string question, IReadOnlyList<RetrievedChunk> chunks)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Approved policy chunks:");
        for (var i = 0; i < chunks.Count; i++)
        {
            var chunk = chunks[i];
            sb.Append('[')
              .Append(i + 1)
              .Append("] (merchant=")
              .Append(chunk.MerchantId)
              .Append(", policyType=")
              .Append(chunk.PolicyType)
              .Append(", version=")
              .Append(chunk.VersionNumber)
              .AppendLine("):");
            sb.AppendLine(chunk.Content);
            sb.AppendLine();
        }

        sb.Append("Question: ").AppendLine(question);
        return sb.ToString();
    }

    private static ChatDraft ParseDraftOrFailClosed(string? rawContent)
    {
        if (string.IsNullOrWhiteSpace(rawContent))
        {
            return new ChatDraft(string.Empty, []);
        }

        var json = StripMarkdownCodeFences(rawContent);
        try
        {
            var payload = JsonSerializer.Deserialize<ChatDraftJson>(json, JsonOptions);
            if (payload is null || string.IsNullOrWhiteSpace(payload.Answer) || payload.Citations is null)
            {
                return new ChatDraft(string.Empty, []);
            }

            var citations = payload.Citations
                .Where(c => c is not null && !string.IsNullOrWhiteSpace(c.Excerpt))
                .Select(c => new DraftCitation(c.Ref, c.Excerpt!))
                .ToList();

            return new ChatDraft(payload.Answer.Trim(), citations);
        }
        catch (JsonException)
        {
            return new ChatDraft(string.Empty, []);
        }
    }

    private static string StripMarkdownCodeFences(string text)
    {
        var trimmed = text.Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            return trimmed;
        }

        var firstNewline = trimmed.IndexOf('\n');
        if (firstNewline < 0)
        {
            return trimmed;
        }

        var inner = trimmed[(firstNewline + 1)..];
        var lastFence = inner.LastIndexOf("```", StringComparison.Ordinal);
        if (lastFence >= 0)
        {
            inner = inner[..lastFence];
        }

        return inner.Trim();
    }

    private sealed class ChatDraftJson
    {
        [JsonPropertyName("answer")]
        public string? Answer { get; init; }

        [JsonPropertyName("citations")]
        public List<DraftCitationJson>? Citations { get; init; }
    }

    private sealed class DraftCitationJson
    {
        [JsonPropertyName("ref")]
        public int Ref { get; init; }

        [JsonPropertyName("excerpt")]
        public string? Excerpt { get; init; }
    }
}
