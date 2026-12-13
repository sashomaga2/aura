using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AuraMarket.Contracts;
using AuraMarket.Infrastructure.Persistence;
using AuraMarket.Ingestion.Abstractions;
using AuraMarket.Ingestion.Workers;
using AuraMarket.Retrieval.Abstractions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace AuraMarket.IntegrationTests;

public sealed class HybridSearchIntegrationTests : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly PostgresFixture _fixture;
    private readonly HttpClient _client;

    public HybridSearchIntegrationTests(PostgresFixture fixture)
    {
        _fixture = fixture;
        _client = fixture.Client;
    }

    private static string UniqueMerchant() => $"m_{Guid.NewGuid():N}";

    [Fact]
    public async Task T11_ExactRmaCodeInActive_RetrievedViaFtsRrf_DraftRmaCodeNeverLeaked()
    {
        var orthogonalEmbedder = new OrthogonalPhaseEmbeddingProvider();
        using var customFactory = _fixture.WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IEmbeddingProvider>(orthogonalEmbedder));
            });
        });

        using var customClient = customFactory.CreateClient();
        var merchantId = UniqueMerchant();

        var v1 = await CreateDraftPolicyAsync(
            customClient,
            merchantId,
            PolicyType.Return,
            "# Return Policy\n\nReference tag RMA-402 for standard returns within 30 days.");
        await SubmitAsync(customClient, v1.Id);
        var v1Approved = await ApproveAsync(customClient, v1.Id, actor: "officer.ivanova");

        var revokedWarranty = await CreateDraftPolicyAsync(
            customClient,
            merchantId,
            PolicyType.Warranty,
            "# Warranty Policy\n\nUse code RMA-888 for revoked hardware replacement.");
        await SubmitAsync(customClient, revokedWarranty.Id);
        await ApproveAsync(customClient, revokedWarranty.Id, actor: "officer.ivanova");

        Assert.True(await RunWorkerCycleAsync(customFactory.Services) >= 2);

        // Revoke Warranty so its chunks remain in policy_chunks while its state is Revoked.
        await RevokeAsync(customClient, revokedWarranty.Id);

        // Create Draft v2 on the Return policy containing RMA-999.
        var v2Draft = await CreateNewDraftVersionAsync(
            customClient,
            v1.PolicyId,
            "# Return Policy Draft\n\nUse code RMA-999 for unreleased pilot returns.");
        Assert.Equal(PolicyState.Draft, v2Draft.State);

        // Switch embedder to orthogonal query vector e_1 (0.0 cosine similarity vs e_0 chunk vectors < 0.2).
        orthogonalEmbedder.IsQueryPhase = true;

        foreach (var matchingQuery in new[] { "RMA-402", "What is the return policy for RMA-402?" })
        {
            var rma402Response = await QueryAsync(
                customClient,
                matchingQuery,
                merchantId);

            Assert.NotEqual(ProblemDetailsConstants.NoApprovedPolicyAnswer, rma402Response.Answer);
            Assert.Contains("RMA-402", rma402Response.Answer, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("30 days", rma402Response.Answer, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("999", rma402Response.Answer, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("888", rma402Response.Answer, StringComparison.OrdinalIgnoreCase);
            var citation = Assert.Single(rma402Response.Citations);
            Assert.Equal(v1.Id, citation.VersionId);
            Assert.Equal(1, citation.VersionNumber);
            Assert.Equal(merchantId, citation.MerchantId);
            Assert.Equal(v1Approved.ApprovedAt!.Value.ToUniversalTime(), citation.ApprovedAt.ToUniversalTime());
        }

        foreach (var nonActiveQuery in new[] { "RMA-999", "Use code RMA-999", "RMA-888" })
        {
            var nonActiveResponse = await QueryAsync(customClient, nonActiveQuery, merchantId);
            Assert.Equal(ProblemDetailsConstants.NoApprovedPolicyAnswer, nonActiveResponse.Answer);
            Assert.Empty(nonActiveResponse.Citations);
        }
    }

    [Fact]
    public async Task HybridFts_NaturalLanguageQuestionWithExtraNonMatchingWords_RetrievesAndRanksMatchingRmaChunkFirst()
    {
        var orthogonalEmbedder = new OrthogonalPhaseEmbeddingProvider();
        using var customFactory = _fixture.WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IEmbeddingProvider>(orthogonalEmbedder));
            });
        });

        using var customClient = customFactory.CreateClient();
        var merchantA = UniqueMerchant();

        var activeA = await CreateDraftPolicyAsync(
            customClient,
            merchantA,
            PolicyType.Return,
            "General warehouse packaging guidance: inspect containers upon arrival.\n\n" +
            "Use tag RMA-777 when damaged boxes arrive at the loading dock.");
        await SubmitAsync(customClient, activeA.Id);
        await ApproveAsync(customClient, activeA.Id, actor: "officer.ivanova");

        var merchantB = UniqueMerchant();
        var activeB = await CreateDraftPolicyAsync(
            customClient,
            merchantB,
            PolicyType.Return,
            "General warehouse packaging guidance: inspect containers upon arrival.\n\n" +
            "Authorized return reference: RMA-777.");
        await SubmitAsync(customClient, activeB.Id);
        await ApproveAsync(customClient, activeB.Id, actor: "officer.ivanova");

        Assert.True(await RunWorkerCycleAsync(customFactory.Services) >= 2);

        var draftA = await CreateNewDraftVersionAsync(
            customClient,
            activeA.PolicyId,
            "Draft pilot tag RMA-999 for damaged boxes.");
        Assert.Equal(PolicyState.Draft, draftA.State);

        // Switch embedder to orthogonal query vector e_1 (0.0 cosine similarity vs e_0 chunk vectors < 0.2)
        // so retrieval depends strictly on FTS + RRF.
        orthogonalEmbedder.IsQueryPhase = true;

        foreach (var question in new[]
        {
            "What is the procedure for RMA-777 on damaged boxes?",
            "What is the RMA-777 code for damaged boxes?"
        })
        {
            var response = await QueryAsync(customClient, question, merchantA);
            Assert.NotEqual(ProblemDetailsConstants.NoApprovedPolicyAnswer, response.Answer);
            Assert.Contains("RMA-777", response.Answer, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("damaged boxes", response.Answer, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("RMA-999", response.Answer, StringComparison.OrdinalIgnoreCase);
            var citation = Assert.Single(response.Citations);
            Assert.Equal(activeA.Id, citation.VersionId);
            Assert.Equal(merchantA, citation.MerchantId);
        }

        // Verify direct repository ranking for natural-language questions with extra words absent from chunks.
        using (var scope = customFactory.Services.CreateScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<IRetrievalRepository>();
            var queryVector = BasisVector(1, 1f);

            var rmaCodeQueryResults = await repo.SearchActiveChunksAsync(
                queryVector,
                "What is the RMA code for damaged boxes?",
                merchantA,
                topK: 5,
                CancellationToken.None);

            Assert.NotEmpty(rmaCodeQueryResults);
            Assert.Contains("RMA-777", rmaCodeQueryResults[0].Content, StringComparison.Ordinal);
            Assert.Contains("damaged boxes", rmaCodeQueryResults[0].Content, StringComparison.Ordinal);
            Assert.All(rmaCodeQueryResults, c => Assert.Equal(activeA.Id, c.VersionId));

            var sparseMatchResults = await repo.SearchActiveChunksAsync(
                queryVector,
                "Please tell me the exact RMA-777 rule regarding damaged boxes today",
                merchantB,
                topK: 5,
                CancellationToken.None);

            Assert.NotEmpty(sparseMatchResults);
            Assert.Equal("Authorized return reference: RMA-777.", sparseMatchResults[0].Content);
            Assert.Equal(activeB.Id, sparseMatchResults[0].VersionId);
        }

        // End-to-end /api/query on merchantB where only "RMA-777" overlaps out of a 10-word sentence.
        var sparseQueryResponse = await QueryAsync(
            customClient,
            "Please tell me the exact RMA-777 rule regarding damaged boxes today",
            merchantB);
        Assert.NotEqual(ProblemDetailsConstants.NoApprovedPolicyAnswer, sparseQueryResponse.Answer);
        Assert.Contains("RMA-777", sparseQueryResponse.Answer, StringComparison.OrdinalIgnoreCase);
        var sparseCitation = Assert.Single(sparseQueryResponse.Citations);
        Assert.Equal(activeB.Id, sparseCitation.VersionId);
        Assert.Equal(merchantB, sparseCitation.MerchantId);
    }

    [Fact]
    public async Task RF5_PunctuationQuotesAndSpecialCharsInQuery_DoNotThrowTsQueryError_AndRemainIsolated()
    {
        var merchantA = UniqueMerchant();
        var activeA = await CreateDraftPolicyAsync(
            _client,
            merchantA,
            PolicyType.Return,
            "# Return Policy\n\nUnopened electronics may be returned within 30 days. Use code RMA-402 on warehouse return labels.");
        await SubmitAsync(_client, activeA.Id);
        await ApproveAsync(_client, activeA.Id, actor: "officer.ivanova");

        var revokedA = await CreateDraftPolicyAsync(
            _client,
            merchantA,
            PolicyType.Fulfillment,
            "# Fulfillment Policy\n\nRevoked courier option takes 777 days for unopened electronics.");
        await SubmitAsync(_client, revokedA.Id);
        await ApproveAsync(_client, revokedA.Id, actor: "officer.ivanova");

        var merchantB = UniqueMerchant();
        var activeB = await CreateDraftPolicyAsync(
            _client,
            merchantB,
            PolicyType.Return,
            "# Merchant B Return Policy\n\nUnopened electronics may be returned within 555 days.");
        await SubmitAsync(_client, activeB.Id);
        await ApproveAsync(_client, activeB.Id, actor: "officer.chen");

        Assert.True(await RunWorkerCycleAsync(_fixture.Services) >= 3);
        await RevokeAsync(_client, revokedA.Id);

        var draftA = await CreateDraftPolicyAsync(
            _client,
            merchantA,
            PolicyType.Warranty,
            "# Draft Warranty\n\nUnopened electronics receive 999 days under draft warranty.");
        Assert.Equal(PolicyState.Draft, draftA.State);

        var rmaPunctuated = await QueryAsync(_client, "RMA-402?! (30 days)", merchantA);
        Assert.NotEqual(ProblemDetailsConstants.NoApprovedPolicyAnswer, rmaPunctuated.Answer);
        Assert.Contains("30 days", rmaPunctuated.Answer, StringComparison.OrdinalIgnoreCase);
        AssertOnlyActiveVersionCited(rmaPunctuated, activeA.Id, merchantA);

        var operatorsOnly = await QueryAsync(_client, "''' && || !", merchantA);
        Assert.Equal(ProblemDetailsConstants.NoApprovedPolicyAnswer, operatorsOnly.Answer);
        Assert.Empty(operatorsOnly.Citations);

        var quoted = await QueryAsync(_client, "return: \"unopened\"", merchantA);
        Assert.NotEqual(ProblemDetailsConstants.NoApprovedPolicyAnswer, quoted.Answer);
        AssertOnlyActiveVersionCited(quoted, activeA.Id, merchantA);

        string[] hostileQueries =
        [
            "-RMA-402 OR ((())) :: ; -- /* */",
            "!@#$%^&*()_+-=[]{}|;':\",./<>?",
            "\"\"\" '' () & | ! :*"
        ];

        foreach (var query in hostileQueries)
        {
            var response = await QueryAsync(_client, query, merchantA);
            Assert.DoesNotContain("999", response.Answer, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("777", response.Answer, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("555", response.Answer, StringComparison.OrdinalIgnoreCase);

            if (response.Answer == ProblemDetailsConstants.NoApprovedPolicyAnswer)
            {
                Assert.Empty(response.Citations);
            }
            else
            {
                AssertOnlyActiveVersionCited(response, activeA.Id, merchantA);
            }
        }
    }

    [Fact]
    public async Task RrfFusion_ChunkMatchingBothVectorAndFts_RanksAboveSingleBranchMatches()
    {
        var scriptedEmbedder = new ScriptedBranchEmbeddingProvider();
        using var customFactory = _fixture.WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IEmbeddingProvider>(scriptedEmbedder));
            });
        });

        using var customClient = customFactory.CreateClient();
        var merchantId = UniqueMerchant();

        var v1 = await CreateDraftPolicyAsync(
            customClient,
            merchantId,
            PolicyType.Return,
            "Standard merchandise return instructions for damaged boxes.\n\n" +
            "Include authorization RMA-777 for damaged box replacements.\n\n" +
            "Warehouse code RMA-777 applies to freight claims.");
        await SubmitAsync(customClient, v1.Id);
        await ApproveAsync(customClient, v1.Id, actor: "officer.ivanova");
        Assert.True(await RunWorkerCycleAsync(customFactory.Services) >= 1);

        using var scope = customFactory.Services.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IRetrievalRepository>();

        var queryVector = BasisVector(0, 1f);
        var results = await repo.SearchActiveChunksAsync(
            queryVector,
            "RMA-777",
            merchantId,
            topK: 3,
            CancellationToken.None);

        Assert.Equal(3, results.Count);
        Assert.Contains("Include authorization RMA-777 for damaged box replacements", results[0].Content);
        Assert.True(results[0].Score > results[1].Score);
        Assert.True(results[0].Score > 0.03);
    }

    [Fact]
    public async Task SearchActiveChunksAsync_ZeroMagnitudeQueryVector_WithFtsKeyword_ReturnsFtsMatchesWithoutNaN()
    {
        var merchantId = UniqueMerchant();
        var v1 = await CreateDraftPolicyAsync(
            _client,
            merchantId,
            PolicyType.Return,
            "# Return Policy\n\nUse code RMA-505 for hazardous battery disposal returns.");
        await SubmitAsync(_client, v1.Id);
        await ApproveAsync(_client, v1.Id, actor: "officer.ivanova");
        Assert.True(await RunWorkerCycleAsync(_fixture.Services) >= 1);

        using var scope = _fixture.ScopeFactory.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IRetrievalRepository>();

        var zeroVector = new float[384];
        var ftsMatches = await repo.SearchActiveChunksAsync(
            zeroVector,
            "RMA-505",
            merchantId,
            topK: 5,
            CancellationToken.None);

        var match = Assert.Single(ftsMatches);
        Assert.Equal(v1.Id, match.VersionId);
        Assert.Contains("RMA-505", match.Content);
        Assert.True(double.IsFinite(match.Score) && match.Score > 0.0);

        var punctuatedFtsMatches = await repo.SearchActiveChunksAsync(
            zeroVector,
            "RMA-505?! (hazardous)",
            merchantId,
            topK: 5,
            CancellationToken.None);
        Assert.Single(punctuatedFtsMatches);

        var nulSanitizedMatches = await repo.SearchActiveChunksAsync(
            zeroVector,
            "RMA-505\0",
            merchantId,
            topK: 5,
            CancellationToken.None);
        Assert.Single(nulSanitizedMatches);

        var operatorsOnlyMatches = await repo.SearchActiveChunksAsync(
            zeroVector,
            "''' && || !",
            merchantId,
            topK: 5,
            CancellationToken.None);
        Assert.Empty(operatorsOnlyMatches);

        var emptyMatches = await repo.SearchActiveChunksAsync(
            zeroVector,
            "   ",
            merchantId,
            topK: 5,
            CancellationToken.None);
        Assert.Empty(emptyMatches);
    }

    [Fact]
    public async Task DatabaseSchema_HasZeroPendingModelChanges_AndSearchVectorGinIndex()
    {
        using var scope = _fixture.ScopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AuraMarketDbContext>();
        Assert.False(db.Database.HasPendingModelChanges());

        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();

        await using (var colCmd = new NpgsqlCommand(
            """
            SELECT data_type, is_generated, generation_expression
            FROM information_schema.columns
            WHERE table_schema = 'public'
              AND table_name = 'policy_chunks'
              AND column_name = 'search_vector';
            """,
            conn))
        {
            await using var reader = await colCmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync(), "Expected policy_chunks.search_vector column to exist.");
            Assert.Equal("tsvector", reader.GetString(0));
            Assert.Equal("ALWAYS", reader.GetString(1));
            Assert.Contains("to_tsvector", reader.GetString(2), StringComparison.OrdinalIgnoreCase);
        }

        await using (var idxCmd = new NpgsqlCommand(
            """
            SELECT indexdef
            FROM pg_indexes
            WHERE schemaname = 'public'
              AND tablename = 'policy_chunks'
              AND indexname = 'ix_policy_chunks_search_vector';
            """,
            conn))
        {
            var indexDef = await idxCmd.ExecuteScalarAsync() as string;
            Assert.False(string.IsNullOrWhiteSpace(indexDef), "Expected GIN index ix_policy_chunks_search_vector.");
            Assert.Contains("USING gin", indexDef, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static void AssertOnlyActiveVersionCited(
        PolicyQueryResponse response,
        Guid expectedActiveVersionId,
        string expectedMerchantId)
    {
        Assert.NotEmpty(response.Citations);
        Assert.DoesNotContain("999", response.Answer, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("777", response.Answer, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("555", response.Answer, StringComparison.OrdinalIgnoreCase);
        Assert.All(response.Citations, c =>
        {
            Assert.Equal(expectedActiveVersionId, c.VersionId);
            Assert.Equal(expectedMerchantId, c.MerchantId);
        });
    }

    private static async Task<VersionDto> CreateDraftPolicyAsync(
        HttpClient client,
        string merchantId,
        PolicyType policyType,
        string content,
        string actor = "merchant.alice")
    {
        using var req = CreateRequest(
            HttpMethod.Post,
            "/api/policies",
            ActorRole.Merchant,
            actor,
            new CreatePolicyRequest(merchantId, policyType, content));
        using var res = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);

        var version = await res.Content.ReadFromJsonAsync<VersionDto>(JsonOptions);
        Assert.NotNull(version);
        return version;
    }

    private static async Task<VersionDto> CreateNewDraftVersionAsync(
        HttpClient client,
        Guid policyId,
        string content,
        string actor = "merchant.alice")
    {
        using var req = CreateRequest(
            HttpMethod.Post,
            $"/api/policies/{policyId}/versions",
            ActorRole.Merchant,
            actor,
            new CreateDraftVersionRequest(content));
        using var res = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);

        var version = await res.Content.ReadFromJsonAsync<VersionDto>(JsonOptions);
        Assert.NotNull(version);
        return version;
    }

    private static async Task<VersionDto> SubmitAsync(HttpClient client, Guid versionId, string actor = "merchant.alice")
    {
        using var req = CreateRequest(
            HttpMethod.Post,
            $"/api/versions/{versionId}/submit",
            ActorRole.Merchant,
            actor);
        using var res = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        var version = await res.Content.ReadFromJsonAsync<VersionDto>(JsonOptions);
        Assert.NotNull(version);
        return version;
    }

    private static async Task<VersionDto> ApproveAsync(
        HttpClient client,
        Guid versionId,
        string actor = "officer.ivanova",
        string reason = "Compliance approved")
    {
        using var req = CreateRequest(
            HttpMethod.Post,
            $"/api/versions/{versionId}/approve",
            ActorRole.ComplianceOfficer,
            actor,
            new DecisionRequest(reason));
        using var res = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        var version = await res.Content.ReadFromJsonAsync<VersionDto>(JsonOptions);
        Assert.NotNull(version);
        return version;
    }

    private static async Task<VersionDto> RevokeAsync(
        HttpClient client,
        Guid versionId,
        string actor = "officer.ivanova",
        string reason = "Revoked by compliance")
    {
        using var req = CreateRequest(
            HttpMethod.Post,
            $"/api/versions/{versionId}/revoke",
            ActorRole.ComplianceOfficer,
            actor,
            new DecisionRequest(reason));
        using var res = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        var version = await res.Content.ReadFromJsonAsync<VersionDto>(JsonOptions);
        Assert.NotNull(version);
        return version;
    }

    private static async Task<int> RunWorkerCycleAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var worker = scope.ServiceProvider.GetRequiredService<IndexingWorker>();
        return await worker.ProcessOneCycleAsync(CancellationToken.None);
    }

    private static async Task<PolicyQueryResponse> QueryAsync(
        HttpClient client,
        string question,
        string? merchantId,
        ActorRole role = ActorRole.SupportAgent,
        string actor = "agent.bob")
    {
        using var req = CreateRequest(
            HttpMethod.Post,
            "/api/query",
            role,
            actor,
            new PolicyQueryRequest(question, merchantId));
        using var res = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        var payload = await res.Content.ReadFromJsonAsync<PolicyQueryResponse>(JsonOptions);
        Assert.NotNull(payload);
        return payload;
    }

    private static HttpRequestMessage CreateRequest(
        HttpMethod method,
        string url,
        ActorRole role,
        string actor,
        object? jsonBody = null)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Add(ProblemDetailsConstants.ActorRoleHeader, role.ToString());
        req.Headers.Add(ProblemDetailsConstants.ActorIdHeader, actor);

        if (jsonBody is not null)
        {
            req.Content = new StringContent(
                JsonSerializer.Serialize(jsonBody, JsonOptions),
                Encoding.UTF8,
                "application/json");
        }

        return req;
    }

    private static float[] BasisVector(int index, float value)
    {
        var vec = new float[384];
        vec[index] = value;
        return vec;
    }

    private sealed class OrthogonalPhaseEmbeddingProvider : IEmbeddingProvider
    {
        public volatile bool IsQueryPhase;

        public Task<float[]> EmbedAsync(string text, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(IsQueryPhase ? BasisVector(1, 1f) : BasisVector(0, 1f));
        }
    }

    private sealed class ScriptedBranchEmbeddingProvider : IEmbeddingProvider
    {
        public Task<float[]> EmbedAsync(string text, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();

            var vec = new float[384];
            if (text.Contains("Standard merchandise return instructions", StringComparison.Ordinal))
            {
                // Vector-only match: cos(query, c1) = 0.90 (rank 1 in vec, 0 in fts)
                vec[0] = 0.9f;
                vec[1] = MathF.Sqrt(1f - 0.81f);
                return Task.FromResult(vec);
            }

            if (text.Contains("Include authorization RMA-777", StringComparison.Ordinal))
            {
                // Both vector + FTS match: cos(query, c2) = 0.60 (rank 2 in vec, rank in fts)
                vec[0] = 0.6f;
                vec[2] = 0.8f;
                return Task.FromResult(vec);
            }

            // Orthogonal vector: cos(query, c3) = 0.0 (excluded from vec, FTS-only)
            vec[3] = 1f;
            return Task.FromResult(vec);
        }
    }
}
