using AuraMarket.Governance.Abstractions;
using AuraMarket.Infrastructure.Persistence;
using AuraMarket.Infrastructure.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AuraMarket.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddAuraMarketInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("ConnectionStrings:DefaultConnection is not configured.");

        services.AddDbContext<AuraMarketDbContext>(options =>
            options.UseNpgsql(connectionString, npgsql => npgsql.UseVector()));

        services.AddSingleton<IClock, SystemClock>();

        return services;
    }
}
