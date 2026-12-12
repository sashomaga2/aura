using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using AuraMarket.Ingestion.Abstractions;

namespace AuraMarket.Infrastructure.Providers;

/// <summary>
/// Configuration for Ollama HTTP embedding generation.
/// </summary>
public sealed class OllamaEmbeddingOptions
{
    public string Endpoint { get; init; } = "http://localhost:11434";
    public string Model { get; init; } = "all-minilm";
    public int Dimensions { get; init; } = 384;
}

/// <summary>
/// External Ollama HTTP embedding client validating fixed vector dimensionality and L2 normalization.
/// </summary>
public sealed class OllamaEmbeddingProvider : IEmbeddingProvider
{
    private readonly HttpClient _httpClient;
    private readonly OllamaEmbeddingOptions _options;
    private readonly Uri _embedUri;

    public OllamaEmbeddingProvider(HttpClient httpClient, OllamaEmbeddingOptions? options = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = options ?? new OllamaEmbeddingOptions();

        if (_options.Dimensions <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Embedding dimensions must be positive.");
        }

        if (string.IsNullOrWhiteSpace(_options.Model))
        {
            throw new ArgumentException("Ollama embedding model must be specified.", nameof(options));
        }

        if (_httpClient.BaseAddress is not null)
        {
            _embedUri = new Uri("api/embed", UriKind.Relative);
        }
        else
        {
            if (!Uri.TryCreate(_options.Endpoint, UriKind.Absolute, out var baseUri))
            {
                throw new ArgumentException($"Invalid Ollama endpoint URI '{_options.Endpoint}'.", nameof(options));
            }

            _embedUri = new Uri($"{baseUri.AbsoluteUri.TrimEnd('/')}/api/embed", UriKind.Absolute);
        }
    }

    public async Task<float[]> EmbedAsync(string text, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(text);

        using var response = await _httpClient.PostAsJsonAsync(
            _embedUri,
            new OllamaEmbedRequest(_options.Model, text),
            ct);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var payload = await JsonSerializer.DeserializeAsync<OllamaEmbedResponse>(stream, cancellationToken: ct)
            ?? throw new InvalidOperationException("Ollama embedding response body was empty.");

        var rawVector = payload.Embeddings is { Length: > 0 }
            ? payload.Embeddings[0]
            : payload.Embedding;

        if (rawVector is null || rawVector.Length != _options.Dimensions)
        {
            throw new InvalidOperationException(
                $"Ollama returned {rawVector?.Length ?? 0} dimensions for model '{_options.Model}', expected {_options.Dimensions}.");
        }

        double normSq = 0;
        for (var i = 0; i < rawVector.Length; i++)
        {
            var value = rawVector[i];
            if (!float.IsFinite(value))
            {
                throw new InvalidOperationException("Ollama returned non-finite embedding coordinates.");
            }

            normSq += value * value;
        }

        if (normSq == 0)
        {
            throw new InvalidOperationException("Ollama returned a zero-norm embedding vector.");
        }

        var normalized = new float[rawVector.Length];
        var norm = (float)Math.Sqrt(normSq);
        for (var i = 0; i < rawVector.Length; i++)
        {
            normalized[i] = rawVector[i] / norm;
        }

        return normalized;
    }

    private sealed record OllamaEmbedRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("input")] string Input);

    private sealed class OllamaEmbedResponse
    {
        [JsonPropertyName("embeddings")]
        public float[][]? Embeddings { get; init; }

        [JsonPropertyName("embedding")]
        public float[]? Embedding { get; init; }
    }
}
