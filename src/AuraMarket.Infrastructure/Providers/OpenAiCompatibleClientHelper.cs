using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AuraMarket.Infrastructure.Providers;

internal static class OpenAiCompatibleClientHelper
{
    public static Uri ResolveChatCompletionsUri(HttpClient httpClient, string endpoint, string componentName)
    {
        if (httpClient.BaseAddress is not null)
        {
            var basePath = httpClient.BaseAddress.AbsolutePath.TrimEnd('/');
            if (basePath.EndsWith("/v1/chat/completions", StringComparison.OrdinalIgnoreCase) ||
                basePath.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            {
                return new Uri(string.Empty, UriKind.Relative);
            }

            return basePath.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
                ? new Uri("chat/completions", UriKind.Relative)
                : new Uri("v1/chat/completions", UriKind.Relative);
        }

        if (string.IsNullOrWhiteSpace(endpoint) ||
            !Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var baseUri))
        {
            throw new InvalidOperationException($"{componentName} Endpoint must be a valid absolute URI.");
        }

        var trimmed = baseUri.AbsoluteUri.TrimEnd('/');
        if (trimmed.EndsWith("/v1/chat/completions", StringComparison.OrdinalIgnoreCase) ||
            trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            return new Uri(trimmed, UriKind.Absolute);
        }

        var full = trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? $"{trimmed}/chat/completions"
            : $"{trimmed}/v1/chat/completions";
        return new Uri(full, UriKind.Absolute);
    }

    public static async Task<string?> SendChatCompletionAsync(
        HttpClient httpClient,
        Uri requestUri,
        string? apiKey,
        string model,
        double temperature,
        string systemPrompt,
        string userPrompt,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, requestUri);
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
        }

        var payload = new ChatCompletionRequest(
            model,
            temperature,
            [
                new ChatMessage("system", systemPrompt),
                new ChatMessage("user", userPrompt)
            ]);

        request.Content = JsonContent.Create(payload);

        using var response = await httpClient.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var completion = await JsonSerializer.DeserializeAsync<ChatCompletionResponse>(stream, cancellationToken: ct);
        return completion?.Choices?.FirstOrDefault()?.Message?.Content;
    }

    private sealed record ChatCompletionRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("temperature")] double Temperature,
        [property: JsonPropertyName("messages")] IReadOnlyList<ChatMessage> Messages);

    private sealed record ChatMessage(
        [property: JsonPropertyName("role")] string Role,
        [property: JsonPropertyName("content")] string Content);

    private sealed class ChatCompletionResponse
    {
        [JsonPropertyName("choices")]
        public List<ChatChoice>? Choices { get; init; }
    }

    private sealed class ChatChoice
    {
        [JsonPropertyName("message")]
        public ChatChoiceMessage? Message { get; init; }
    }

    private sealed class ChatChoiceMessage
    {
        [JsonPropertyName("content")]
        public string? Content { get; init; }
    }
}
