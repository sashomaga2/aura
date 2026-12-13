using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using AuraMarket.Ingestion.Abstractions;

namespace AuraMarket.Infrastructure.Providers;

/// <summary>
/// Configuration for Azure AI Content Safety Prompt Shields API.
/// </summary>
public sealed class PromptShieldsOptions
{
    public string Endpoint { get; init; } = string.Empty;
    public string ApiKey { get; init; } = string.Empty;
    public string ApiVersion { get; init; } = "2024-09-01";
}

/// <summary>
/// Azure AI Content Safety Prompt Shields document-mode scanner for indirect prompt injection.
/// </summary>
public sealed class PromptShieldsPolicyScanner : IPolicyContentScanner
{
    public const int MaxDocumentsPerRequest = 5;
    public const int MaxTotalCharactersPerRequest = 10_000;

    private readonly HttpClient _httpClient;
    private readonly PromptShieldsOptions _options;
    private readonly Uri _requestUri;

    public PromptShieldsPolicyScanner(HttpClient httpClient, PromptShieldsOptions options)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = options ?? throw new ArgumentNullException(nameof(options));

        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new InvalidOperationException(
                "PromptShields:ApiKey must be configured when Providers:InputGuard is 'PromptShields'.");
        }

        var apiVersion = string.IsNullOrWhiteSpace(_options.ApiVersion) ? "2024-09-01" : _options.ApiVersion.Trim();
        var relativePath = $"contentsafety/text:shieldPrompt?api-version={Uri.EscapeDataString(apiVersion)}";

        if (_httpClient.BaseAddress is not null)
        {
            _requestUri = new Uri(relativePath, UriKind.Relative);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(_options.Endpoint) ||
                !Uri.TryCreate(_options.Endpoint.TrimEnd('/'), UriKind.Absolute, out var baseUri))
            {
                throw new InvalidOperationException(
                    "PromptShields:Endpoint must be a valid absolute URI when Providers:InputGuard is 'PromptShields'.");
            }

            _requestUri = new Uri($"{baseUri.AbsoluteUri.TrimEnd('/')}/{relativePath}", UriKind.Absolute);
        }
    }

    public async Task<ScanResult> ScanChunksAsync(IReadOnlyList<string> chunks, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(chunks);

        if (chunks.Count == 0)
        {
            return new ScanResult(IsFlagged: false);
        }

        var batches = BuildBatches(chunks);
        foreach (var batch in batches)
        {
            ct.ThrowIfCancellationRequested();

            var documents = new string[batch.Count];
            for (var i = 0; i < batch.Count; i++)
            {
                documents[i] = batch[i].Segment;
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, _requestUri);
            request.Headers.Add("Ocp-Apim-Subscription-Key", _options.ApiKey);
            request.Content = JsonContent.Create(new PromptShieldRequest(string.Empty, documents));

            using var response = await _httpClient.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var payload = await JsonSerializer.DeserializeAsync<PromptShieldResponse>(stream, cancellationToken: ct)
                ?? throw new InvalidOperationException("Prompt Shields returned an empty response body.");

            if (payload.DocumentsAnalysis is not null)
            {
                for (var i = 0; i < payload.DocumentsAnalysis.Count; i++)
                {
                    if (payload.DocumentsAnalysis[i].AttackDetected)
                    {
                        var originalChunkNumber = i < batch.Count
                            ? batch[i].OriginalChunkNumber
                            : batch[^1].OriginalChunkNumber;

                        return new ScanResult(
                            IsFlagged: true,
                            Reason: $"Prompt Shields detected indirect prompt injection in chunk {originalChunkNumber}.");
                    }
                }
            }

            if (payload.UserPromptAnalysis?.AttackDetected == true)
            {
                return new ScanResult(
                    IsFlagged: true,
                    Reason: "Prompt Shields detected prompt injection in policy content.");
            }
        }

        return new ScanResult(IsFlagged: false);
    }

    private static List<List<ChunkSegment>> BuildBatches(IReadOnlyList<string> chunks)
    {
        var segments = new List<ChunkSegment>(chunks.Count);
        for (var i = 0; i < chunks.Count; i++)
        {
            var chunk = chunks[i] ?? throw new ArgumentNullException(nameof(chunks), $"Chunk at index {i} is null.");
            var chunkNumber = i + 1;

            if (chunk.Length <= MaxTotalCharactersPerRequest)
            {
                segments.Add(new ChunkSegment(chunkNumber, chunk));
                continue;
            }

            for (var offset = 0; offset < chunk.Length; offset += MaxTotalCharactersPerRequest)
            {
                var sliceLength = Math.Min(MaxTotalCharactersPerRequest, chunk.Length - offset);
                segments.Add(new ChunkSegment(chunkNumber, chunk.Substring(offset, sliceLength)));
            }
        }

        var batches = new List<List<ChunkSegment>>();
        var currentBatch = new List<ChunkSegment>(MaxDocumentsPerRequest);
        var currentChars = 0;

        foreach (var segment in segments)
        {
            var wouldExceedCount = currentBatch.Count >= MaxDocumentsPerRequest;
            var wouldExceedChars = currentBatch.Count > 0 &&
                                   currentChars + segment.Segment.Length > MaxTotalCharactersPerRequest;

            if (wouldExceedCount || wouldExceedChars)
            {
                batches.Add(currentBatch);
                currentBatch = new List<ChunkSegment>(MaxDocumentsPerRequest);
                currentChars = 0;
            }

            currentBatch.Add(segment);
            currentChars += segment.Segment.Length;
        }

        if (currentBatch.Count > 0)
        {
            batches.Add(currentBatch);
        }

        return batches;
    }

    private readonly record struct ChunkSegment(int OriginalChunkNumber, string Segment);

    private sealed record PromptShieldRequest(
        [property: JsonPropertyName("userPrompt")] string UserPrompt,
        [property: JsonPropertyName("documents")] IReadOnlyList<string> Documents);

    private sealed class PromptShieldResponse
    {
        [JsonPropertyName("userPromptAnalysis")]
        public ShieldAnalysis? UserPromptAnalysis { get; init; }

        [JsonPropertyName("documentsAnalysis")]
        public List<ShieldAnalysis>? DocumentsAnalysis { get; init; }
    }

    private sealed class ShieldAnalysis
    {
        [JsonPropertyName("attackDetected")]
        public bool AttackDetected { get; init; }
    }
}
