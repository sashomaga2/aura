using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace AuraMarket.Infrastructure.Persistence;

public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<AuraMarketDbContext>
{
    public AuraMarketDbContext CreateDbContext(string[] args)
    {
        var optionsBuilder = new DbContextOptionsBuilder<AuraMarketDbContext>();
        optionsBuilder.UseNpgsql(
            "Host=localhost;Port=5432;Database=auramarket;Username=auramarket;Password=auramarket",
            npgsql => npgsql.UseVector());

        return new AuraMarketDbContext(optionsBuilder.Options);
    }
}
