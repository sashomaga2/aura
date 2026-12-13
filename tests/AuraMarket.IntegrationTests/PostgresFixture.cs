using AuraMarket.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;

namespace AuraMarket.IntegrationTests;

/// <summary>
/// Shared Testcontainers PostgreSQL + pgvector fixture hosting AuraMarket.Api with Worker:Enabled = false.
/// </summary>
public sealed class PostgresFixture : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder()
        .WithImage("pgvector/pgvector:pg16")
        .WithDatabase("auramarket_test")
        .WithUsername("auramarket")
        .WithPassword("auramarket")
        .Build();

    public HttpClient Client { get; private set; } = default!;

    public IServiceScopeFactory ScopeFactory => Services.GetRequiredService<IServiceScopeFactory>();

    public string ConnectionString => _postgres.GetConnectionString();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // UseSetting populates host configuration before Program.cs calls AddAuraMarketInfrastructure(builder.Configuration);
        // ConfigureAppConfiguration runs too late (during builder.Build()).
        builder.UseSetting("ConnectionStrings:DefaultConnection", _postgres.GetConnectionString());
        builder.UseSetting("Worker:Enabled", "false");
        builder.UseSetting("Database:AutoMigrateAndSeed", "true");
    }

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        Client = CreateClient();

        // Ensure DbContext is reachable and initialized through startup.
        using var scope = ScopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AuraMarketDbContext>();
        _ = db.Model;
    }

    public new async Task DisposeAsync()
    {
        Client?.Dispose();
        await base.DisposeAsync();
        await _postgres.DisposeAsync();
    }

    public async Task<int> CountPoliciesForMerchantsAsync(string[] merchantIds)
    {
        await using var conn = new NpgsqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT COUNT(*)::int FROM policies WHERE merchant_id = ANY(@merchants);",
            conn);
        cmd.Parameters.AddWithValue("merchants", merchantIds);
        return (int)(await cmd.ExecuteScalarAsync() ?? 0);
    }

    public async Task<int> CountVersionsByStateForMerchantsAsync(string[] merchantIds, string state)
    {
        await using var conn = new NpgsqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            """
            SELECT COUNT(*)::int
            FROM policy_versions v
            JOIN policies p ON p.id = v.policy_id
            WHERE p.merchant_id = ANY(@merchants)
              AND v.state = @state;
            """,
            conn);
        cmd.Parameters.AddWithValue("merchants", merchantIds);
        cmd.Parameters.AddWithValue("state", state);
        return (int)(await cmd.ExecuteScalarAsync() ?? 0);
    }
}
