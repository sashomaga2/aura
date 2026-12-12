using AuraMarket.Contracts;
using AuraMarket.Governance.Entities;

namespace AuraMarket.Governance.Abstractions;

/// <summary>
/// Governance port used by Ingestion inside the shared DB transaction to validate activation,
/// supersession, and dead-letter failure transitions through <see cref="StateMachine.VersionStateMachine"/>.
/// </summary>
public interface IVersionActivationPort
{
    PolicyAuditEvent TransitionToSuperseded(
        Guid policyId,
        Guid activeVersionId,
        PolicyState currentState,
        Guid supersedingVersionId,
        string? reason = null);

    PolicyAuditEvent TransitionToActive(
        Guid policyId,
        Guid versionId,
        PolicyState currentState,
        string? reason = null);

    PolicyAuditEvent TransitionToIndexingFailed(
        Guid policyId,
        Guid versionId,
        PolicyState currentState,
        string reason);
}
