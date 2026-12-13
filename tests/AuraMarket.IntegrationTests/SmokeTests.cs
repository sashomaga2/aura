using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AuraMarket.Contracts;
using AuraMarket.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AuraMarket.IntegrationTests;

public sealed partial class SmokeTests : IClassFixture<PostgresFixture>
{
    private static readonly string[] SeededMerchants = ["m_techzone", "m_homestyle", "m_urbanwear"];
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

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

    [Fact]
    public async Task SeededPolicies_DoNotProduceStandaloneHeadingChunks()
    {
        using var scope = _fixture.ScopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AuraMarketDbContext>();
        var seededChunks = await db.PolicyChunks
            .AsNoTracking()
            .Where(c => db.PolicyVersions.Any(v =>
                v.Id == c.VersionId &&
                db.Policies.Any(p => p.Id == v.PolicyId && SeededMerchants.Contains(p.MerchantId))))
            .Select(c => c.Content)
            .ToListAsync();

        Assert.NotEmpty(seededChunks);
        Assert.All(seededChunks, content =>
        {
            var trimmed = content.Trim();
            Assert.False(
                BareHeadingOnlyRegex().IsMatch(trimmed),
                $"Seeded chunk must not be a standalone heading: '{trimmed}'");
        });
    }

    [Fact]
    public async Task SeededReturnPolicyQueries_ReturnActualPolicyTerms_NotBareHeading()
    {
        var cases = new (string MerchantId, string Question, string ExpectedTerm)[]
        {
            ("m_urbanwear", "What is UrbanWear's return policy?", "30 days"),
            ("m_techzone", "Unopened electronics return policy and delivery?", "30 days"),
            ("m_homestyle", "Unused furniture return policy and delivery?", "45 days")
        };

        foreach (var (merchantId, question, expectedTerm) in cases)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/query");
            req.Headers.Add(ProblemDetailsConstants.ActorRoleHeader, ActorRole.SupportAgent.ToString());
            req.Headers.Add(ProblemDetailsConstants.ActorIdHeader, "agent.bob");
            req.Content = new StringContent(
                JsonSerializer.Serialize(new PolicyQueryRequest(question, merchantId), JsonOptions),
                Encoding.UTF8,
                "application/json");

            using var res = await _client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);

            var payload = await res.Content.ReadFromJsonAsync<PolicyQueryResponse>(JsonOptions);
            Assert.NotNull(payload);
            Assert.NotEqual(ProblemDetailsConstants.NoApprovedPolicyAnswer, payload.Answer);
            Assert.Contains(expectedTerm, payload.Answer, StringComparison.OrdinalIgnoreCase);
            Assert.NotEmpty(payload.Citations);
            Assert.All(payload.Citations, c => Assert.Equal(merchantId, c.MerchantId));
        }
    }

    [GeneratedRegex(@"^#{1,6}\s+[^\r\n]+$")]
    private static partial Regex BareHeadingOnlyRegex();
}
