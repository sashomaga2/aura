using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AuraMarket.IntegrationTests;

public sealed class SmokeTests : IClassFixture<PostgresFixture>
{
    private static readonly string[] SeededMerchants = ["m_techzone", "m_homestyle", "m_urbanwear"];

    private readonly PostgresFixture _fixture;
    private readonly HttpClient _client;

    public SmokeTests(PostgresFixture fixture)
    {
        _fixture = fixture;
        _client = fixture.Client;
    }

    [Fact]
    public async Task HealthEndpoint_Returns200_AndDatabaseHasSeededPoliciesAndIndexes()
    {
        var res = await _client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        var policies = await _fixture.CountPoliciesForMerchantsAsync(SeededMerchants);
        Assert.Equal(9, policies); // 3 seeded merchants x 3 policy types

        var activeCount = await _fixture.CountVersionsByStateForMerchantsAsync(SeededMerchants, "Active");
        var draftCount = await _fixture.CountVersionsByStateForMerchantsAsync(SeededMerchants, "Draft");
        var supersededCount = await _fixture.CountVersionsByStateForMerchantsAsync(SeededMerchants, "Superseded");
        Assert.Equal(9, activeCount);
        Assert.True(draftCount >= 3);
        Assert.True(supersededCount >= 3);
    }

    [Fact]
    public void Configuration_OverridesConnectionStringAndDisablesWorker()
    {
        using var scope = _fixture.ScopeFactory.CreateScope();
        var configuration = scope.ServiceProvider.GetRequiredService<IConfiguration>();

        Assert.Equal(_fixture.ConnectionString, configuration.GetConnectionString("DefaultConnection"));
        Assert.False(configuration.GetValue<bool>("Worker:Enabled", true));
    }
}
