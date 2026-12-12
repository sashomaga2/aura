using System.Collections.Frozen;
using AuraMarket.Contracts;
using AuraMarket.Governance.Exceptions;

namespace AuraMarket.Governance.StateMachine;

/// <summary>
/// Pure lifecycle transition validator enforcing the unified policy version state machine.
/// </summary>
public static class VersionStateMachine
{
    private static readonly FrozenDictionary<PolicyState, FrozenSet<PolicyState>> AllowedTransitions =
        new Dictionary<PolicyState, FrozenSet<PolicyState>>
        {
            [PolicyState.Draft] = FrozenSet.ToFrozenSet([PolicyState.InReview, PolicyState.Withdrawn]),
            [PolicyState.InReview] = FrozenSet.ToFrozenSet([PolicyState.Withdrawn, PolicyState.ApprovedIndexing, PolicyState.Rejected]),
            [PolicyState.ApprovedIndexing] = FrozenSet.ToFrozenSet([PolicyState.Active, PolicyState.IndexingFailed]),
            [PolicyState.Active] = FrozenSet.ToFrozenSet([PolicyState.Superseded, PolicyState.Revoked]),
            [PolicyState.Rejected] = FrozenSet<PolicyState>.Empty,
            [PolicyState.Superseded] = FrozenSet<PolicyState>.Empty,
            [PolicyState.Revoked] = FrozenSet<PolicyState>.Empty,
            [PolicyState.Withdrawn] = FrozenSet<PolicyState>.Empty,
            [PolicyState.IndexingFailed] = FrozenSet<PolicyState>.Empty
        }.ToFrozenDictionary();

    public static bool CanTransition(PolicyState from, PolicyState to) =>
        AllowedTransitions.TryGetValue(from, out var targets) && targets.Contains(to);

    public static IReadOnlySet<PolicyState> GetAllowedTransitions(PolicyState from) =>
        AllowedTransitions.TryGetValue(from, out var targets)
            ? targets
            : FrozenSet<PolicyState>.Empty;

    public static void EnsureTransition(PolicyState from, PolicyState to)
    {
        if (CanTransition(from, to))
        {
            return;
        }

        var allowed = GetAllowedTransitions(from);
        if (allowed.Count == 0)
        {
            throw new ConflictException(
                $"Illegal state transition from terminal state '{from}' to '{to}'. No transitions are allowed from '{from}'.");
        }

        var allowedList = string.Join(", ", allowed.OrderBy(s => s).Select(s => $"'{s}'"));
        throw new ConflictException(
            $"Illegal state transition from '{from}' to '{to}'. Allowed transitions from '{from}': {allowedList}.");
    }
}
