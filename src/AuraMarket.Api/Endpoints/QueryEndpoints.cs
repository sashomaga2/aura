using AuraMarket.Contracts;
using AuraMarket.Retrieval.Abstractions;
using AuraMarket.Retrieval.Services;

namespace AuraMarket.Api.Endpoints;

/// <summary>
/// HTTP endpoints for executing policy-grounded RAG queries and listing active merchants.
/// </summary>
public static class QueryEndpoints
{
    public static IEndpointRouteBuilder MapQueryEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/merchants", async (
                IRetrievalRepository repository,
                CancellationToken ct) =>
            {
                var merchants = await repository.GetActiveMerchantsAsync(ct);
                return Results.Ok(merchants);
            })
            .RequireRoles(ActorRole.SupportAgent, ActorRole.ComplianceOfficer, ActorRole.Merchant);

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
