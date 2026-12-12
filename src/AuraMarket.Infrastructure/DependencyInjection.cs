using AuraMarket.Governance.Abstractions;
using AuraMarket.Governance.Services;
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
        services.AddDbContext<AuraMarketDbContext>((sp, options) =>
        {
            var resolvedConfiguration = sp.GetService<IConfiguration>() ?? configuration;
            var connectionString = resolvedConfiguration.GetConnectionString("DefaultConnection");
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new InvalidOperationException("ConnectionStrings:DefaultConnection is not configured.");
            }

            options.UseNpgsql(connectionString, npgsql => npgsql.UseVector());
        });

        services.AddSingleton<IClock, SystemClock>();
        services.AddScoped<GovernanceRepository>();
        services.AddScoped<IGovernanceRepository>(sp => sp.GetRequiredService<GovernanceRepository>());
        services.AddScoped<PolicyGovernanceService>();
        services.AddSingleton<PolicyDiffService>();
        services.AddSingleton<IVersionActivationPort, VersionActivationPort>();

        return services;
    }
}
