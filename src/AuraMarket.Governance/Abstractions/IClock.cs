namespace AuraMarket.Governance.Abstractions;

/// <summary>
/// Injectable clock abstraction for deterministic governance timestamps in tests.
/// </summary>
public interface IClock
{
    DateTimeOffset UtcNow { get; }
}
