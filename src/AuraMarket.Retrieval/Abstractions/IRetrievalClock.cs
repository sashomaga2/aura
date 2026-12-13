namespace AuraMarket.Retrieval.Abstractions;

/// <summary>
/// Injectable UTC clock abstraction for Retrieval snapshot timestamps without coupling to Governance.
/// </summary>
public interface IRetrievalClock
{
    DateTimeOffset UtcNow { get; }
}
