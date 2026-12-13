using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using AuraMarket.Retrieval.Abstractions;
using AuraMarket.Retrieval.Models;

namespace AuraMarket.Infrastructure.Providers;

/// <summary>
/// Azure AI Content Safety Prompt Shields user-prompt mode Layer 0 input guard.
/// </summary>
public sealed class PromptShieldsInputGuard : IInputGuard
{
    private readonly HttpClient _httpClient;
    private readonly PromptShieldsOptions _options;
    private readonly Uri _requestUri;

    public PromptShieldsInputGuard(HttpClient httpClient, PromptShieldsOptions options)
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

    public async Task<InputGuardResult> CheckQuestionAsync(string question, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(question);

        if (string.IsNullOrWhiteSpace(question))
        {
            return new InputGuardResult(IsFlagged: false);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, _requestUri);
        request.Headers.Add("Ocp-Apim-Subscription-Key", _options.ApiKey);
        request.Content = JsonContent.Create(new PromptShieldUserRequest(question, []));

        using var response = await _httpClient.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var payload = await JsonSerializer.DeserializeAsync<PromptShieldUserResponse>(stream, cancellationToken: ct)
            ?? throw new InvalidOperationException("Prompt Shields returned an empty response body.");

        if (payload.UserPromptAnalysis?.AttackDetected == true)
        {
            return new InputGuardResult(
                IsFlagged: true,
                Reason: "Prompt Shields detected direct prompt injection in user question.");
        }

        return new InputGuardResult(IsFlagged: false);
    }

    private sealed record PromptShieldUserRequest(
        [property: JsonPropertyName("userPrompt")] string UserPrompt,
        [property: JsonPropertyName("documents")] IReadOnlyList<string> Documents);

    private sealed class PromptShieldUserResponse
    {
        [JsonPropertyName("userPromptAnalysis")]
        public ShieldAnalysis? UserPromptAnalysis { get; init; }
    }

    private sealed class ShieldAnalysis
    {
        [JsonPropertyName("attackDetected")]
        public bool AttackDetected { get; init; }
    }
}
