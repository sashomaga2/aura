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

        using var request = new HttpRequestMessage(HttpMethod.Post, _requestUri);
        request.Headers.Add("Ocp-Apim-Subscription-Key", _options.ApiKey);
        request.Content = JsonContent.Create(new PromptShieldRequest(string.Empty, chunks));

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
                    return new ScanResult(
                        IsFlagged: true,
                        Reason: $"Prompt Shields detected indirect prompt injection in chunk {i + 1}.");
                }
            }
        }

        if (payload.UserPromptAnalysis?.AttackDetected == true)
        {
            return new ScanResult(
                IsFlagged: true,
                Reason: "Prompt Shields detected prompt injection in policy content.");
        }

        return new ScanResult(IsFlagged: false);
    }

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
