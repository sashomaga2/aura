using System.Net.Http;
using System.Text.Json;

namespace AuraMarket.Retrieval.Services;

/// <summary>
/// Classifies external AI provider failures that should fail closed cleanly without masking caller cancellation.
/// </summary>
internal static class ProviderOutageGuard
{
    public static bool IsProviderOutageException(Exception ex, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            return false;
        }

        return ex is HttpRequestException
            or TimeoutException
            or OperationCanceledException
            or JsonException
            or InvalidOperationException;
    }
}
