using AuraMarket.Api.Middleware;
using AuraMarket.Contracts;
using AuraMarket.Governance.Exceptions;

namespace AuraMarket.Api.Endpoints;

internal static class EndpointAuthExtensions
{
    public static ActorContext RequireActorContext(this HttpContext httpContext) =>
        httpContext.GetActorContext()
            ?? throw new InvalidOperationException("ActorContextMiddleware must run before API endpoints.");

    public static RouteHandlerBuilder RequireRoles(
        this RouteHandlerBuilder builder,
        params ActorRole[] allowedRoles)
    {
        return builder.AddEndpointFilter(async (context, next) =>
        {
            var actor = context.HttpContext.GetActorContext();
            if (actor is null)
            {
                return Results.Problem(
                    title: "Unauthorized",
                    detail: "Missing actor authentication context.",
                    statusCode: StatusCodes.Status401Unauthorized,
                    type: ProblemDetailsConstants.UnauthorizedErrorType);
            }

            if (!allowedRoles.Contains(actor.Role))
            {
                var allowed = string.Join(", ", allowedRoles.Select(r => r.ToString()));
                throw new ForbiddenException(
                    $"Role '{actor.Role}' is not authorized to perform this action. Required role: {allowed}.");
            }

            return await next(context);
        });
    }
}
