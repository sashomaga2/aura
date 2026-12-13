using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AuraMarket.Contracts;
using AuraMarket.Infrastructure.Persistence;
using AuraMarket.Ingestion.Abstractions;
using AuraMarket.Retrieval.Abstractions;
using AuraMarket.Retrieval.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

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

    [Fact]
    public async Task Startup_InProductionWithoutAutoMigrateFlag_DoesNotRunMigrationsOrSeed()
    {
        var tempDbName = $"auramarket_prod_gate_{Guid.NewGuid():N}";
        var baseCsb = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString);
        var adminCsb = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString) { Database = "postgres" };
        var tempCsb = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString) { Database = tempDbName };

        await using (var adminConn = new NpgsqlConnection(adminCsb.ConnectionString))
        {
            await adminConn.OpenAsync();
            await using var createCmd = new NpgsqlCommand($"CREATE DATABASE \"{tempDbName}\";", adminConn);
            await createCmd.ExecuteNonQueryAsync();
        }

        try
        {
            using var prodFactory = _fixture.WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Production");
                builder.UseSetting("ConnectionStrings:DefaultConnection", tempCsb.ConnectionString);
                builder.UseSetting("Database:AutoMigrateAndSeed", "false");
                builder.UseSetting("Worker:Enabled", "false");
            });

            using var prodClient = prodFactory.CreateClient();
            using var healthRes = await prodClient.GetAsync("/health");
            Assert.Equal(HttpStatusCode.OK, healthRes.StatusCode);

            await using var tempConn = new NpgsqlConnection(tempCsb.ConnectionString);
            await tempConn.OpenAsync();
            await using var countCmd = new NpgsqlCommand(
                "SELECT COUNT(*)::int FROM information_schema.tables WHERE table_schema = 'public';",
                tempConn);
            var tableCount = (int)(await countCmd.ExecuteScalarAsync() ?? -1);
            Assert.Equal(0, tableCount);
        }
        finally
        {
            await using var adminConn = new NpgsqlConnection(adminCsb.ConnectionString);
            await adminConn.OpenAsync();
            await using var terminateCmd = new NpgsqlCommand(
                $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{tempDbName}' AND pid <> pg_backend_pid();",
                adminConn);
            await terminateCmd.ExecuteNonQueryAsync();
            await using var dropCmd = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{tempDbName}\";", adminConn);
            await dropCmd.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task SeedData_UsesInjectedEmbeddingProvider_ForAllSeededChunks()
    {
        var tempDbName = $"auramarket_seed_test_{Guid.NewGuid():N}";
        var adminCsb = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString) { Database = "postgres" };
        var tempCsb = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString) { Database = tempDbName };

        await using (var adminConn = new NpgsqlConnection(adminCsb.ConnectionString))
        {
            await adminConn.OpenAsync();
            await using var createCmd = new NpgsqlCommand($"CREATE DATABASE \"{tempDbName}\";", adminConn);
            await createCmd.ExecuteNonQueryAsync();
        }

        try
        {
            var options = new DbContextOptionsBuilder<AuraMarketDbContext>()
                .UseNpgsql(tempCsb.ConnectionString, npgsql => npgsql.UseVector())
                .Options;

            var constantVector = new float[384];
            constantVector[2] = 1f;
            var stubEmbedder = new ConstantUnitEmbeddingProvider(constantVector);

            await using (var db = new AuraMarketDbContext(options))
            {
                await db.Database.MigrateAsync();
                await SeedData.SeedAsync(db, stubEmbedder);

                Assert.True(stubEmbedder.CallCount > 0);
                var chunks = await db.PolicyChunks.AsNoTracking().ToListAsync();
                Assert.NotEmpty(chunks);
                Assert.Equal(chunks.Count, stubEmbedder.CallCount);

                Assert.All(chunks, chunk =>
                {
                    var actual = chunk.Embedding.ToArray();
                    Assert.Equal(constantVector.Length, actual.Length);
                    for (var i = 0; i < constantVector.Length; i++)
                    {
                        Assert.Equal(constantVector[i], actual[i], precision: 6);
                    }
                });

                // Second invocation is idempotent and does not re-embed
                var callsAfterFirstSeed = stubEmbedder.CallCount;
                await SeedData.SeedAsync(db, stubEmbedder);
                Assert.Equal(callsAfterFirstSeed, stubEmbedder.CallCount);
            }
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var adminConn = new NpgsqlConnection(adminCsb.ConnectionString);
            await adminConn.OpenAsync();
            await using var dropCmd = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{tempDbName}\" WITH (FORCE);", adminConn);
            await dropCmd.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task QueryEndpoint_WhenExternalChatProviderThrowsOutage_Returns200FailClosedInsteadOf500()
    {
        using var outageFactory = _fixture.WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IChatProvider>(new ThrowingOutageChatProvider()));
            });
        });

        using var outageClient = outageFactory.CreateClient();
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/query");
        req.Headers.Add(ProblemDetailsConstants.ActorRoleHeader, ActorRole.SupportAgent.ToString());
        req.Headers.Add(ProblemDetailsConstants.ActorIdHeader, "agent.bob");
        req.Content = new StringContent(
            JsonSerializer.Serialize(new PolicyQueryRequest("Unopened electronics return policy?", "m_techzone"), JsonOptions),
            Encoding.UTF8,
            "application/json");

        using var res = await outageClient.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        var payload = await res.Content.ReadFromJsonAsync<PolicyQueryResponse>(JsonOptions);
        Assert.NotNull(payload);
        Assert.Equal(ProblemDetailsConstants.NoApprovedPolicyAnswer, payload.Answer);
        Assert.Empty(payload.Citations);
    }

    private sealed class ThrowingOutageChatProvider : IChatProvider
    {
        public Task<ChatDraft> GenerateDraftAsync(
            string question,
            IReadOnlyList<RetrievedChunk> guardedChunks,
            CancellationToken ct = default) =>
            Task.FromException<ChatDraft>(new HttpRequestException("Simulated upstream chat outage"));
    }

    private sealed class ConstantUnitEmbeddingProvider(float[] vector) : IEmbeddingProvider
    {
        private int _callCount;
        public int CallCount => _callCount;

        public Task<float[]> EmbedAsync(string text, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _callCount);
            return Task.FromResult((float[])vector.Clone());
        }
    }

    [GeneratedRegex(@"^#{1,6}\s+[^\r\n]+$")]
    private static partial Regex BareHeadingOnlyRegex();
}
