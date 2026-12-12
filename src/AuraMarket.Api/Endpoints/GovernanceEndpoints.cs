using System.Text.Json;
using AuraMarket.Api.Middleware;
using AuraMarket.Contracts;
using AuraMarket.Governance.Entities;
using AuraMarket.Governance.Exceptions;
using AuraMarket.Governance.Services;
using AuraMarket.Infrastructure.Persistence;

namespace AuraMarket.Api.Endpoints;

/// <summary>
/// HTTP endpoints for policy creation, draft versioning, compliance review lifecycle, diffing, and audit inspection.
/// </summary>
public static class GovernanceEndpoints
{
    public static IEndpointRouteBuilder MapGovernanceEndpoints(this IEndpointRouteBuilder app)
    {
        var policies = app.MapGroup("/api/policies");
        var versions = app.MapGroup("/api/versions");

        policies.MapGet("/", async (
                string? merchantId,
                GovernanceRepository repository,
                CancellationToken ct) =>
            {
                var result = await repository.ListPoliciesAsync(merchantId, ct);
                return Results.Ok(result);
            })
            .RequireRoles(ActorRole.Merchant, ActorRole.ComplianceOfficer, ActorRole.SupportAgent);

        policies.MapGet("/{policyId}", async (
                Guid policyId,
                GovernanceRepository repository,
                CancellationToken ct) =>
            {
                var policy = await repository.GetPolicyDetailAsync(policyId, ct)
                    ?? throw new NotFoundException($"Policy '{policyId}' was not found.");
                return Results.Ok(policy);
            })
            .RequireRoles(ActorRole.Merchant, ActorRole.ComplianceOfficer, ActorRole.SupportAgent);

        policies.MapGet("/{policyId}/versions/{versionId}/diff", async (
                Guid policyId,
                Guid versionId,
                GovernanceRepository repository,
                PolicyDiffService diffService,
                CancellationToken ct) =>
            {
                var policy = await repository.GetPolicyWithVersionsReadOnlyAsync(policyId, ct)
                    ?? throw new NotFoundException($"Policy '{policyId}' was not found.");

                var candidate = policy.Versions.FirstOrDefault(v => v.Id == versionId)
                    ?? throw new NotFoundException($"Policy version '{versionId}' was not found on policy '{policyId}'.");

                var active = policy.Versions.FirstOrDefault(v => v.State == PolicyState.Active);
                var lines = diffService.ComputeUnifiedDiff(active?.Content, candidate.Content);

                return Results.Ok(new DiffDto(
                    policy.Id,
                    candidate.Id,
                    candidate.VersionNumber,
                    active?.Id,
                    active?.VersionNumber,
                    lines));
            })
            .RequireRoles(ActorRole.Merchant, ActorRole.ComplianceOfficer, ActorRole.SupportAgent);

        policies.MapPost("/", async (
                HttpContext httpContext,
                CreatePolicyRequest request,
                PolicyGovernanceService service,
                CancellationToken ct) =>
            {
                var actor = httpContext.RequireActorContext();
                var version = await service.CreatePolicyAsync(
                    request.MerchantId,
                    request.PolicyType,
                    request.Content,
                    actor.ActorId,
                    ct);

                var dto = GovernanceRepository.ToVersionDto(version);
                return Results.Created($"/api/policies/{version.PolicyId}", dto);
            })
            .RequireRoles(ActorRole.Merchant);

        policies.MapPost("/{policyId}/versions", async (
                HttpContext httpContext,
                Guid policyId,
                CreateDraftVersionRequest request,
                PolicyGovernanceService service,
                CancellationToken ct) =>
            {
                var actor = httpContext.RequireActorContext();
                var version = await service.CreateDraftVersionAsync(
                    policyId,
                    request.Content,
                    actor.ActorId,
                    ct);

                var dto = GovernanceRepository.ToVersionDto(version);
                return Results.Created($"/api/policies/{version.PolicyId}", dto);
            })
            .RequireRoles(ActorRole.Merchant);

        versions.MapPut("/{versionId}", async (
                HttpContext httpContext,
                Guid versionId,
                UpdateDraftRequest request,
                PolicyGovernanceService service,
                CancellationToken ct) =>
            {
                var actor = httpContext.RequireActorContext();
                var version = await service.UpdateDraftContentAsync(
                    versionId,
                    request.Content,
                    actor.ActorId,
                    ct);

                return Results.Ok(GovernanceRepository.ToVersionDto(version));
            })
            .RequireRoles(ActorRole.Merchant);

        MapVersionTransition(
            versions,
            "submit",
            ActorRole.Merchant,
            static (service, id, actorId, reason, ct) => service.SubmitForReviewAsync(id, actorId, reason, ct));

        MapVersionTransition(
            versions,
            "withdraw",
            ActorRole.Merchant,
            static (service, id, actorId, reason, ct) => service.WithdrawAsync(id, actorId, reason, ct));

        MapVersionTransition(
            versions,
            "approve",
            ActorRole.ComplianceOfficer,
            static (service, id, actorId, reason, ct) => service.ApproveAsync(id, actorId, reason, ct));

        MapVersionTransition(
            versions,
            "reject",
            ActorRole.ComplianceOfficer,
            static (service, id, actorId, reason, ct) => service.RejectAsync(id, actorId, reason, ct));

        MapVersionTransition(
            versions,
            "revoke",
            ActorRole.ComplianceOfficer,
            static (service, id, actorId, reason, ct) => service.RevokeAsync(id, actorId, reason, ct));

        return app;
    }

    private static RouteHandlerBuilder MapVersionTransition(
        RouteGroupBuilder versions,
        string actionRoute,
        ActorRole requiredRole,
        Func<PolicyGovernanceService, Guid, string, string?, CancellationToken, Task<PolicyVersion>> transition) =>
        versions.MapPost($"/{{versionId}}/{actionRoute}", (
                HttpContext httpContext,
                Guid versionId,
                PolicyGovernanceService service,
                CancellationToken ct) =>
                HandleTransitionAsync(
                    httpContext,
                    versionId,
                    (id, actorId, reason, token) => transition(service, id, actorId, reason, token),
                    ct))
            .Accepts<DecisionRequest>(isOptional: true, "application/json")
            .RequireRoles(requiredRole);

    private static async Task<IResult> HandleTransitionAsync(
        HttpContext httpContext,
        Guid versionId,
        Func<Guid, string, string?, CancellationToken, Task<PolicyVersion>> transition,
        CancellationToken ct)
    {
        var actor = httpContext.RequireActorContext();
        var decision = await ReadOptionalDecisionAsync(httpContext.Request, ct);
        var version = await transition(versionId, actor.ActorId, decision.Reason, ct);
        return Results.Ok(GovernanceRepository.ToVersionDto(version));
    }

    private static async Task<DecisionRequest> ReadOptionalDecisionAsync(
        HttpRequest request,
        CancellationToken ct)
    {
        if (request.ContentLength == 0)
        {
            return new DecisionRequest();
        }

        if (!request.HasJsonContentType())
        {
            if (request.ContentLength is > 0)
            {
                throw new BadHttpRequestException(
                    "Unsupported content type. Expected application/json.",
                    StatusCodes.Status400BadRequest);
            }

            return new DecisionRequest();
        }

        try
        {
            var parsed = await request.ReadFromJsonAsync<DecisionRequest>(ct);
            return parsed ?? new DecisionRequest();
        }
        catch (JsonException ex)
        {
            throw new BadHttpRequestException("Invalid JSON request body.", StatusCodes.Status400BadRequest, ex);
        }
    }

    private static ActorContext RequireActorContext(this HttpContext httpContext) =>
        httpContext.GetActorContext()
            ?? throw new InvalidOperationException("ActorContextMiddleware must run before governance endpoints.");

    private static RouteHandlerBuilder RequireRoles(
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
