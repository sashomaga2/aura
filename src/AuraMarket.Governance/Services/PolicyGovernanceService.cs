using System.Text.Json;
using AuraMarket.Contracts;
using AuraMarket.Governance.Abstractions;
using AuraMarket.Governance.Entities;
using AuraMarket.Governance.Exceptions;
using AuraMarket.Governance.StateMachine;

namespace AuraMarket.Governance.Services;

/// <summary>
/// Application service enforcing policy versioning, immutability, four-eyes approval,
/// append-only auditing, and transactional outbox publication for approved versions.
/// </summary>
public sealed class PolicyGovernanceService(IGovernanceRepository repository, IClock clock)
{
    public const int MaxContentLength = 50_000;
    public const int MaxActorLength = 128;
    public const int MaxMerchantIdLength = 128;
    public const string VersionApprovedEventType = OutboxEventTypes.VersionApproved;
    public const string FourEyesViolationMessage = "Four-eyes violation: author cannot approve own version";

    private readonly IGovernanceRepository _repository = repository ?? throw new ArgumentNullException(nameof(repository));
    private readonly IClock _clock = clock ?? throw new ArgumentNullException(nameof(clock));

    public async Task<PolicyVersion> CreatePolicyAsync(
        string merchantId,
        PolicyType type,
        string content,
        string actor,
        CancellationToken ct = default)
    {
        ValidateInputs(
            errors =>
            {
                ValidateIdentifier(errors, "merchantId", "Merchant ID", merchantId, MaxMerchantIdLength);
                if (!Enum.IsDefined(type))
                {
                    errors["policyType"] = [$"Unsupported policy type '{type}'. Allowed values: Return, Warranty, Fulfillment."];
                }
                ValidateContent(errors, content);
                ValidateIdentifier(errors, "actor", "Actor", actor, MaxActorLength);
            });

        var normalizedMerchantId = merchantId.Trim();
        var normalizedActor = actor.Trim();

        if (await _repository.PolicyExistsAsync(normalizedMerchantId, type, ct))
        {
            throw new ConflictException($"A '{type}' policy already exists for merchant '{normalizedMerchantId}'.");
        }

        var now = _clock.UtcNow;
        var policy = new Policy
        {
            Id = Guid.NewGuid(),
            MerchantId = normalizedMerchantId,
            PolicyType = type,
            CreatedAt = now
        };

        var version = CreateDraftEntity(policy.Id, policy, versionNumber: 1, content, normalizedActor, now);
        var audit = CreateAuditEvent(
            policy.Id,
            version.Id,
            normalizedActor,
            ActorRole.Merchant,
            action: "Created",
            fromState: null,
            toState: PolicyState.Draft,
            reason: null,
            now);

        await _repository.AddPolicyAsync(policy, ct);
        await _repository.AddVersionAsync(version, ct);
        await _repository.AddAuditEventAsync(audit, ct);
        await _repository.SaveChangesAsync(ct);

        return version;
    }

    public async Task<PolicyVersion> CreateDraftVersionAsync(
        Guid policyId,
        string content,
        string actor,
        CancellationToken ct = default)
    {
        ValidateInputs(
            errors =>
            {
                ValidateRequiredGuid(errors, "policyId", "Policy ID", policyId);
                ValidateContent(errors, content);
                ValidateIdentifier(errors, "actor", "Actor", actor, MaxActorLength);
            });

        var policy = await _repository.GetPolicyWithVersionsAsync(policyId, ct)
            ?? throw new NotFoundException($"Policy '{policyId}' was not found.");

        var inProgress = policy.Versions.FirstOrDefault(v =>
            v.State is PolicyState.Draft or PolicyState.InReview or PolicyState.ApprovedIndexing);
        if (inProgress is not null)
        {
            throw new ConflictException(
                $"Policy '{policyId}' already has an in-progress version (v{inProgress.VersionNumber} in state '{inProgress.State}'). Withdraw or complete it before creating a new draft.");
        }

        var nextVersionNumber = policy.Versions.Count == 0
            ? 1
            : policy.Versions.Max(v => v.VersionNumber) + 1;

        var now = _clock.UtcNow;
        var normalizedActor = actor.Trim();
        var version = CreateDraftEntity(policy.Id, policy, nextVersionNumber, content, normalizedActor, now);
        var audit = CreateAuditEvent(
            policy.Id,
            version.Id,
            normalizedActor,
            ActorRole.Merchant,
            action: "Created",
            fromState: null,
            toState: PolicyState.Draft,
            reason: null,
            now);

        await _repository.AddVersionAsync(version, ct);
        await _repository.AddAuditEventAsync(audit, ct);
        await _repository.SaveChangesAsync(ct);

        return version;
    }

    public async Task<PolicyVersion> UpdateDraftContentAsync(
        Guid versionId,
        string content,
        string actor,
        CancellationToken ct = default)
    {
        ValidateInputs(
            errors =>
            {
                ValidateRequiredGuid(errors, "versionId", "Version ID", versionId);
                ValidateContent(errors, content);
                ValidateIdentifier(errors, "actor", "Actor", actor, MaxActorLength);
            });

        var version = await LoadVersionOrThrowAsync(versionId, ct);
        if (version.State != PolicyState.Draft)
        {
            throw new ConflictException(
                $"Cannot edit version {version.VersionNumber} because it is in state '{version.State}'. Only 'Draft' versions are editable.");
        }

        version.Content = content;
        version.LastEditedBy = actor.Trim();
        await _repository.SaveChangesAsync(ct);

        return version;
    }

    public Task<PolicyVersion> WithdrawAsync(
        Guid versionId,
        string actor,
        string? reason,
        CancellationToken ct = default) =>
        TransitionVersionAsync(
            versionId,
            PolicyState.Withdrawn,
            ActorRole.Merchant,
            action: "Withdrawn",
            actor,
            reason,
            ct);

    public Task<PolicyVersion> SubmitForReviewAsync(
        Guid versionId,
        string actor,
        string? reason,
        CancellationToken ct = default) =>
        TransitionVersionAsync(
            versionId,
            PolicyState.InReview,
            ActorRole.Merchant,
            action: "Submitted",
            actor,
            reason,
            ct);

    public async Task<PolicyVersion> ApproveAsync(
        Guid versionId,
        string actor,
        string? reason,
        CancellationToken ct = default)
    {
        ValidateInputs(
            errors =>
            {
                ValidateRequiredGuid(errors, "versionId", "Version ID", versionId);
                ValidateIdentifier(errors, "actor", "Actor", actor, MaxActorLength);
            });

        var version = await LoadVersionOrThrowAsync(versionId, ct);
        var fromState = version.State;
        VersionStateMachine.EnsureTransition(fromState, PolicyState.ApprovedIndexing);

        var normalizedActor = actor.Trim();
        var now = _clock.UtcNow;

        if (IsFourEyesRestrictedActor(version, normalizedActor))
        {
            var deniedAudit = CreateAuditEvent(
                version.PolicyId,
                version.Id,
                normalizedActor,
                ActorRole.ComplianceOfficer,
                action: "ApprovalDenied",
                fromState: PolicyState.InReview,
                toState: PolicyState.InReview,
                reason: FourEyesViolationMessage,
                now);

            await _repository.AddAuditEventAsync(deniedAudit, ct);
            await _repository.SaveChangesAsync(ct);

            throw new ForbiddenException(FourEyesViolationMessage);
        }

        version.State = PolicyState.ApprovedIndexing;
        version.ApprovedBy = normalizedActor;
        version.ApprovedAt = now;

        var audit = CreateAuditEvent(
            version.PolicyId,
            version.Id,
            normalizedActor,
            ActorRole.ComplianceOfficer,
            action: "Approved",
            fromState: fromState,
            toState: PolicyState.ApprovedIndexing,
            reason: NormalizeReason(reason),
            now);

        var payloadJson = JsonSerializer.Serialize(new
        {
            policyId = version.PolicyId,
            versionId = version.Id,
            versionNumber = version.VersionNumber,
            approvedBy = version.ApprovedBy,
            approvedAt = version.ApprovedAt
        });

        await _repository.AddAuditEventAsync(audit, ct);
        await _repository.EnqueueOutboxEventAsync(VersionApprovedEventType, version.Id, payloadJson, ct);
        await _repository.SaveChangesAsync(ct);

        return version;
    }

    public Task<PolicyVersion> RejectAsync(
        Guid versionId,
        string actor,
        string? reason,
        CancellationToken ct = default) =>
        TransitionVersionAsync(
            versionId,
            PolicyState.Rejected,
            ActorRole.ComplianceOfficer,
            action: "Rejected",
            actor,
            reason,
            ct);

    public Task<PolicyVersion> RevokeAsync(
        Guid versionId,
        string actor,
        string? reason,
        CancellationToken ct = default) =>
        TransitionVersionAsync(
            versionId,
            PolicyState.Revoked,
            ActorRole.ComplianceOfficer,
            action: "Revoked",
            actor,
            reason,
            ct);

    private async Task<PolicyVersion> TransitionVersionAsync(
        Guid versionId,
        PolicyState targetState,
        ActorRole role,
        string action,
        string actor,
        string? reason,
        CancellationToken ct)
    {
        ValidateInputs(
            errors =>
            {
                ValidateRequiredGuid(errors, "versionId", "Version ID", versionId);
                ValidateIdentifier(errors, "actor", "Actor", actor, MaxActorLength);
            });

        var version = await LoadVersionOrThrowAsync(versionId, ct);
        var fromState = version.State;
        VersionStateMachine.EnsureTransition(fromState, targetState);

        var normalizedActor = actor.Trim();
        version.State = targetState;
        if (targetState == PolicyState.InReview)
        {
            version.SubmittedBy = normalizedActor;
        }

        var audit = CreateAuditEvent(
            version.PolicyId,
            version.Id,
            normalizedActor,
            role,
            action,
            fromState,
            targetState,
            NormalizeReason(reason),
            _clock.UtcNow);

        await _repository.AddAuditEventAsync(audit, ct);
        await _repository.SaveChangesAsync(ct);

        return version;
    }

    private async Task<PolicyVersion> LoadVersionOrThrowAsync(Guid versionId, CancellationToken ct) =>
        await _repository.GetVersionByIdAsync(versionId, ct)
            ?? throw new NotFoundException($"Policy version '{versionId}' was not found.");

    private static PolicyVersion CreateDraftEntity(
        Guid policyId,
        Policy policy,
        int versionNumber,
        string content,
        string author,
        DateTimeOffset now) =>
        new()
        {
            Id = Guid.NewGuid(),
            PolicyId = policyId,
            Policy = policy,
            VersionNumber = versionNumber,
            State = PolicyState.Draft,
            Content = content,
            Author = author,
            ApprovedBy = null,
            CreatedAt = now,
            ApprovedAt = null,
            ActivatedAt = null
        };

    private static PolicyAuditEvent CreateAuditEvent(
        Guid policyId,
        Guid versionId,
        string actor,
        ActorRole role,
        string action,
        PolicyState? fromState,
        PolicyState? toState,
        string? reason,
        DateTimeOffset createdAt) =>
        new()
        {
            Id = Guid.NewGuid(),
            PolicyId = policyId,
            VersionId = versionId,
            Actor = actor,
            ActorRole = role.ToString(),
            Action = action,
            FromState = fromState,
            ToState = toState,
            Reason = reason,
            CreatedAt = createdAt
        };

    private static bool IsFourEyesRestrictedActor(PolicyVersion version, string normalizedActor)
    {
        string?[] participants = [version.Author, version.LastEditedBy, version.SubmittedBy];
        return participants.Any(participant =>
            !string.IsNullOrWhiteSpace(participant) &&
            string.Equals(participant.Trim(), normalizedActor, StringComparison.OrdinalIgnoreCase));
    }

    private static string? NormalizeReason(string? reason) =>
        string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();

    private static void ValidateInputs(Action<Dictionary<string, string[]>> collect)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        collect(errors);
        if (errors.Count > 0)
        {
            var summary = string.Join(" ", errors.Values.SelectMany(v => v));
            throw new ValidationException(summary, errors);
        }
    }

    private static void ValidateRequiredGuid(
        Dictionary<string, string[]> errors,
        string field,
        string label,
        Guid value)
    {
        if (value == Guid.Empty)
        {
            errors[field] = [$"{label} must not be empty."];
        }
    }

    private static void ValidateIdentifier(
        Dictionary<string, string[]> errors,
        string field,
        string label,
        string? value,
        int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            errors[field] = [$"{label} is required."];
            return;
        }

        if (value.Trim().Length > maxLength)
        {
            errors[field] = [$"{label} must not exceed {maxLength} characters."];
        }
    }

    private static void ValidateContent(Dictionary<string, string[]> errors, string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            errors["content"] = ["Policy content must not be empty."];
            return;
        }

        if (content.Length > MaxContentLength)
        {
            errors["content"] = [$"Policy content must not exceed {MaxContentLength:N0} characters."];
        }
    }
}
