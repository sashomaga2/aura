using AuraMarket.Governance.Abstractions;
using AuraMarket.Retrieval.Abstractions;

namespace AuraMarket.Infrastructure.Time;

public sealed class SystemClock : IClock, IRetrievalClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}
