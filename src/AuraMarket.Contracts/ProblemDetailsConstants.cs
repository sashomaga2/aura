namespace AuraMarket.Contracts;

/// <summary>
/// Shared ProblemDetails error type URIs, header names, and fail-closed response constants.
/// </summary>
public static class ProblemDetailsConstants
{
    public const string NoApprovedPolicyAnswer = "No approved policy found";

    public const string ActorRoleHeader = "X-Aura-Role";
    public const string ActorIdHeader = "X-Aura-Actor";

    public const string ValidationErrorType = "https://auramarket.dev/errors/validation";
    public const string UnauthorizedErrorType = "https://auramarket.dev/errors/unauthorized";
    public const string ForbiddenErrorType = "https://auramarket.dev/errors/forbidden";
    public const string NotFoundErrorType = "https://auramarket.dev/errors/not-found";
    public const string ConflictErrorType = "https://auramarket.dev/errors/conflict";
}
