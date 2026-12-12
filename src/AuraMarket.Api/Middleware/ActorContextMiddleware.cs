using AuraMarket.Contracts;
using Microsoft.Extensions.Primitives;

namespace AuraMarket.Api.Middleware;

/// <summary>
/// Authenticated actor identity resolved from <c>X-Aura-Role</c> and <c>X-Aura-Actor</c> headers.
/// </summary>
public sealed record ActorContext(ActorRole Role, string ActorId);

/// <summary>
/// Enforces presence and validity of simulated <c>X-Aura-Role</c> and <c>X-Aura-Actor</c> headers
/// on all <c>/api/*</c> requests, failing closed with HTTP 401 RFC 7807 ProblemDetails.
/// </summary>
public sealed class ActorContextMiddleware(RequestDelegate next)
{
    private readonly RequestDelegate _next = next ?? throw new ArgumentNullException(nameof(next));

    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
        {
            await _next(context);
            return;
        }

        if (!TryExtractSingleHeader(context.Request.Headers, ProblemDetailsConstants.ActorRoleHeader, out var rawRole) ||
            !TryParseActorRole(rawRole, out var role))
        {
            await WriteUnauthorizedAsync(
                context,
                $"Missing or invalid '{ProblemDetailsConstants.ActorRoleHeader}' header. Allowed values: Merchant, ComplianceOfficer, SupportAgent.");
            return;
        }

        if (!TryExtractSingleHeader(context.Request.Headers, ProblemDetailsConstants.ActorIdHeader, out var rawActor))
        {
            await WriteUnauthorizedAsync(
                context,
                $"Missing or invalid '{ProblemDetailsConstants.ActorIdHeader}' header.");
            return;
        }

        context.Items[typeof(ActorContext)] = new ActorContext(role, rawActor.Trim());
        await _next(context);
    }

    private static bool TryExtractSingleHeader(IHeaderDictionary headers, string name, out string value)
    {
        value = string.Empty;
        if (!headers.TryGetValue(name, out StringValues values) || values.Count != 1)
        {
            return false;
        }

        var candidate = values[0];
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        value = candidate;
        return true;
    }

    private static bool TryParseActorRole(string rawRole, out ActorRole role)
    {
        role = default;
        var trimmed = rawRole.Trim();
        if (trimmed.Length == 0 || char.IsDigit(trimmed[0]) || trimmed[0] is '+' or '-')
        {
            return false;
        }

        return Enum.TryParse(trimmed, ignoreCase: true, out role) && Enum.IsDefined(role);
    }

    private static Task WriteUnauthorizedAsync(HttpContext context, string detail) =>
        Results.Problem(
                title: "Unauthorized",
                detail: detail,
                statusCode: StatusCodes.Status401Unauthorized,
                type: ProblemDetailsConstants.UnauthorizedErrorType)
            .ExecuteAsync(context);
}

public static class ActorContextHttpExtensions
{
    public static ActorContext? GetActorContext(this HttpContext context) =>
        context.Items.TryGetValue(typeof(ActorContext), out var value)
            ? value as ActorContext
            : null;
}
