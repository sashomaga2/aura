using AuraMarket.Governance.Abstractions;

namespace AuraMarket.Infrastructure.Time;

public sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}
