using AuraMarket.Contracts;
using AuraMarket.Governance.Abstractions;
using AuraMarket.Governance.Exceptions;
using AuraMarket.Governance.Services;
using AuraMarket.Governance.StateMachine;

namespace AuraMarket.Governance.Tests;

public sealed class VersionStateMachineTests
{
    public static IEnumerable<object[]> LegalTransitions()
    {
        yield return [PolicyState.Draft, PolicyState.InReview];
        yield return [PolicyState.Draft, PolicyState.Withdrawn];
        yield return [PolicyState.InReview, PolicyState.Withdrawn];
        yield return [PolicyState.InReview, PolicyState.ApprovedIndexing];
        yield return [PolicyState.InReview, PolicyState.Rejected];
        yield return [PolicyState.ApprovedIndexing, PolicyState.Active];
        yield return [PolicyState.ApprovedIndexing, PolicyState.IndexingFailed];
        yield return [PolicyState.Active, PolicyState.Superseded];
        yield return [PolicyState.Active, PolicyState.Revoked];
    }

    public static IEnumerable<object[]> IllegalTransitions()
    {
        var legal = new HashSet<(PolicyState From, PolicyState To)>
        {
            (PolicyState.Draft, PolicyState.InReview),
            (PolicyState.Draft, PolicyState.Withdrawn),
            (PolicyState.InReview, PolicyState.Withdrawn),
            (PolicyState.InReview, PolicyState.ApprovedIndexing),
            (PolicyState.InReview, PolicyState.Rejected),
            (PolicyState.ApprovedIndexing, PolicyState.Active),
            (PolicyState.ApprovedIndexing, PolicyState.IndexingFailed),
            (PolicyState.Active, PolicyState.Superseded),
            (PolicyState.Active, PolicyState.Revoked)
        };

        foreach (var from in Enum.GetValues<PolicyState>())
        {
            foreach (var to in Enum.GetValues<PolicyState>())
            {
                if (!legal.Contains((from, to)))
                {
                    yield return [from, to];
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(LegalTransitions))]
    public void CanTransition_And_EnsureTransition_AllowAllLegalTransitions(PolicyState from, PolicyState to)
    {
        Assert.True(VersionStateMachine.CanTransition(from, to));

        var ex = Record.Exception(() => VersionStateMachine.EnsureTransition(from, to));
        Assert.Null(ex);
    }

    [Theory]
    [MemberData(nameof(IllegalTransitions))]
    public void CanTransition_ReturnsFalse_And_EnsureTransition_ThrowsConflict_ForAllIllegalTransitions(
        PolicyState from,
        PolicyState to)
    {
        Assert.False(VersionStateMachine.CanTransition(from, to));

        var ex = Assert.Throws<ConflictException>(() => VersionStateMachine.EnsureTransition(from, to));
        Assert.Contains(from.ToString(), ex.Message, StringComparison.Ordinal);
        Assert.Contains(to.ToString(), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ActivationPort_TransitionToSuperseded_ValidatesActiveToSuperseded_AndBuildsAuditEvent()
    {
        var now = new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);
        IVersionActivationPort port = new VersionActivationPort(new FixedClock(now));
        var policyId = Guid.NewGuid();
        var oldVersionId = Guid.NewGuid();
        var newVersionId = Guid.NewGuid();

        var audit = port.TransitionToSuperseded(policyId, oldVersionId, PolicyState.Active, newVersionId);

        Assert.Equal(policyId, audit.PolicyId);
        Assert.Equal(oldVersionId, audit.VersionId);
        Assert.Equal("system.worker", audit.Actor);
        Assert.Equal("System", audit.ActorRole);
        Assert.Equal("Superseded", audit.Action);
        Assert.Equal(PolicyState.Active, audit.FromState);
        Assert.Equal(PolicyState.Superseded, audit.ToState);
        Assert.Contains(newVersionId.ToString(), audit.Reason, StringComparison.Ordinal);
        Assert.Equal(now, audit.CreatedAt);
    }

    [Fact]
    public void ActivationPort_TransitionToActive_ValidatesApprovedIndexingToActive_AndBuildsAuditEvent()
    {
        var now = new DateTimeOffset(2026, 12, 12, 10, 5, 0, TimeSpan.Zero);
        IVersionActivationPort port = new VersionActivationPort(new FixedClock(now));
        var policyId = Guid.NewGuid();
        var versionId = Guid.NewGuid();

        var audit = port.TransitionToActive(policyId, versionId, PolicyState.ApprovedIndexing);

        Assert.Equal(policyId, audit.PolicyId);
        Assert.Equal(versionId, audit.VersionId);
        Assert.Equal("system.worker", audit.Actor);
        Assert.Equal("System", audit.ActorRole);
        Assert.Equal("Activated", audit.Action);
        Assert.Equal(PolicyState.ApprovedIndexing, audit.FromState);
        Assert.Equal(PolicyState.Active, audit.ToState);
        Assert.Equal(now, audit.CreatedAt);
    }

    [Fact]
    public void ActivationPort_TransitionToIndexingFailed_ValidatesApprovedIndexingToFailed_AndRecordsReason()
    {
        var now = new DateTimeOffset(2026, 12, 12, 10, 10, 0, TimeSpan.Zero);
        IVersionActivationPort port = new VersionActivationPort(new FixedClock(now));
        var policyId = Guid.NewGuid();
        var versionId = Guid.NewGuid();

        var audit = port.TransitionToIndexingFailed(
            policyId,
            versionId,
            PolicyState.ApprovedIndexing,
            "Indirect prompt injection detected");

        Assert.Equal(policyId, audit.PolicyId);
        Assert.Equal(versionId, audit.VersionId);
        Assert.Equal("system.worker", audit.Actor);
        Assert.Equal("System", audit.ActorRole);
        Assert.Equal("IndexingFailed", audit.Action);
        Assert.Equal(PolicyState.ApprovedIndexing, audit.FromState);
        Assert.Equal(PolicyState.IndexingFailed, audit.ToState);
        Assert.Equal("Indirect prompt injection detected", audit.Reason);
        Assert.Equal(now, audit.CreatedAt);
    }

    [Theory]
    [InlineData(PolicyState.Draft)]
    [InlineData(PolicyState.InReview)]
    [InlineData(PolicyState.Rejected)]
    [InlineData(PolicyState.Active)]
    public void ActivationPort_RejectsInvalidSourceStates_WithConflict(PolicyState invalidState)
    {
        IVersionActivationPort port = new VersionActivationPort(new FixedClock(DateTimeOffset.UtcNow));
        var policyId = Guid.NewGuid();
        var versionId = Guid.NewGuid();

        Assert.Throws<ConflictException>(() => port.TransitionToActive(policyId, versionId, invalidState));
        Assert.Throws<ConflictException>(() => port.TransitionToIndexingFailed(policyId, versionId, invalidState, "err"));
        if (invalidState != PolicyState.Active)
        {
            Assert.Throws<ConflictException>(() => port.TransitionToSuperseded(policyId, versionId, invalidState, Guid.NewGuid()));
        }
    }

    private sealed class FixedClock(DateTimeOffset utcNow) : IClock
    {
        public DateTimeOffset UtcNow { get; } = utcNow;
    }
}
