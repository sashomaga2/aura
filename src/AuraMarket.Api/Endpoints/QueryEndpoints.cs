using AuraMarket.Contracts;
using AuraMarket.Retrieval.Services;

namespace AuraMarket.Api.Endpoints;

/// <summary>
/// HTTP endpoints for executing policy-grounded RAG queries.
/// </summary>
public static class QueryEndpoints
{
    public static IEndpointRouteBuilder MapQueryEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/query", async (
                HttpContext httpContext,
                PolicyQueryRequest request,
                PolicyQueryService service,
                CancellationToken ct) =>
            {
                var actor = httpContext.RequireActorContext();
                var response = await service.QueryAsync(
                    request,
                    actor.ActorId,
                    actor.Role.ToString(),
                    ct);

                return Results.Ok(response);
            })
            .RequireRoles(ActorRole.SupportAgent, ActorRole.ComplianceOfficer);

        return app;
    }
}
