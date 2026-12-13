using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AuraMarket.Contracts;
using AuraMarket.Infrastructure.Persistence;
using AuraMarket.Ingestion.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AuraMarket.IntegrationTests;

public sealed class GovernanceApiTests : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly PostgresFixture _fixture;
    private readonly HttpClient _client;

    public GovernanceApiTests(PostgresFixture fixture)
    {
        _fixture = fixture;
        _client = fixture.Client;
    }

    private static string UniqueMerchant() => $"m_{Guid.NewGuid():N}";

    private async Task<VersionDto> CreatePolicyViaApiAsync(
        string merchantId,
        PolicyType policyType = PolicyType.Return,
        string content = "Returns accepted within 30 days in original packaging.",
        string actor = "merchant.alice")
    {
        using var req = CreateRequest(
            HttpMethod.Post,
            "/api/policies",
            ActorRole.Merchant,
            actor,
            new CreatePolicyRequest(merchantId, policyType, content));

        using var res = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);

        var version = await res.Content.ReadFromJsonAsync<VersionDto>(JsonOptions);
        Assert.NotNull(version);
        return version;
    }

    private async Task<VersionDto> SubmitVersionViaApiAsync(
        Guid versionId,
        string actor = "merchant.alice",
        string? reason = null)
    {
        using var req = CreateRequest(
            HttpMethod.Post,
            $"/api/versions/{versionId}/submit",
            ActorRole.Merchant,
            actor,
            reason is null ? null : new DecisionRequest(reason));

        using var res = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        var version = await res.Content.ReadFromJsonAsync<VersionDto>(JsonOptions);
        Assert.NotNull(version);
        return version;
    }

    private async Task ForceVersionStateInDbAsync(Guid versionId, PolicyState state)
    {
        using var scope = _fixture.ScopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AuraMarketDbContext>();
        var version = await db.PolicyVersions.FirstAsync(v => v.Id == versionId);
        version.State = state;
        if (state == PolicyState.Active)
        {
            version.ApprovedBy ??= "officer.ivanova";
            version.ApprovedAt ??= DateTimeOffset.UtcNow.AddMinutes(-2);
            version.ActivatedAt ??= DateTimeOffset.UtcNow.AddMinutes(-1);
        }
        await db.SaveChangesAsync();
    }

    private static HttpRequestMessage CreateRequest(
        HttpMethod method,
        string url,
        ActorRole? role,
        string? actor,
        object? jsonBody = null)
    {
        var req = new HttpRequestMessage(method, url);
        if (role.HasValue)
        {
            req.Headers.Add(ProblemDetailsConstants.ActorRoleHeader, role.Value.ToString());
        }
        if (actor is not null)
        {
            req.Headers.Add(ProblemDetailsConstants.ActorIdHeader, actor);
        }
        if (jsonBody is not null)
        {
            req.Content = new StringContent(
                JsonSerializer.Serialize(jsonBody, JsonOptions),
                Encoding.UTF8,
                "application/json");
        }
        return req;
    }

    private static async Task<JsonDocument> AssertProblemDetailsAsync(
        HttpResponseMessage response,
        HttpStatusCode expectedStatus,
        string expectedType)
    {
        Assert.Equal(expectedStatus, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        var json = await response.Content.ReadAsStringAsync();
        var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal((int)expectedStatus, root.GetProperty("status").GetInt32());
        Assert.Equal(expectedType, root.GetProperty("type").GetString());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("title").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("detail").GetString()));
        return doc;
    }

    [Fact]
    public async Task CreateDraft_WhenDraftAlreadyExists_Returns409ProblemDetails()
    {
        var merchantId = UniqueMerchant();
        var v1 = await CreatePolicyViaApiAsync(merchantId);

        using var duplicatePolicyReq = CreateRequest(
            HttpMethod.Post,
            "/api/policies",
            ActorRole.Merchant,
            "merchant.alice",
            new CreatePolicyRequest(merchantId, PolicyType.Return, "Duplicate policy"));
        using var duplicatePolicyRes = await _client.SendAsync(duplicatePolicyReq);
        using (await AssertProblemDetailsAsync(
                   duplicatePolicyRes,
                   HttpStatusCode.Conflict,
                   ProblemDetailsConstants.ConflictErrorType))
        {
        }

        using var duplicateDraftReq = CreateRequest(
            HttpMethod.Post,
            $"/api/policies/{v1.PolicyId}/versions",
            ActorRole.Merchant,
            "merchant.alice",
            new CreateDraftVersionRequest("Competing draft v2"));
        using var duplicateDraftRes = await _client.SendAsync(duplicateDraftReq);
        using var doc = await AssertProblemDetailsAsync(
            duplicateDraftRes,
            HttpStatusCode.Conflict,
            ProblemDetailsConstants.ConflictErrorType);

        Assert.Contains("in-progress", doc.RootElement.GetProperty("detail").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WithdrawDraftOrInReview_FreesSlot_AllowingNewDraft()
    {
        var merchantId = UniqueMerchant();
        var v1 = await CreatePolicyViaApiAsync(merchantId, content: "Initial draft v1");

        // Withdraw Draft -> Withdrawn
        using var withdrawV1Req = CreateRequest(
            HttpMethod.Post,
            $"/api/versions/{v1.Id}/withdraw",
            ActorRole.Merchant,
            "merchant.alice",
            new DecisionRequest("Superseded before review"));
        using var withdrawV1Res = await _client.SendAsync(withdrawV1Req);
        Assert.Equal(HttpStatusCode.OK, withdrawV1Res.StatusCode);
        var v1Withdrawn = await withdrawV1Res.Content.ReadFromJsonAsync<VersionDto>(JsonOptions);
        Assert.NotNull(v1Withdrawn);
        Assert.Equal(PolicyState.Withdrawn, v1Withdrawn.State);

        // Slot is free: create v2 Draft, submit to InReview, then withdraw InReview -> Withdrawn
        using var createV2Req = CreateRequest(
            HttpMethod.Post,
            $"/api/policies/{v1.PolicyId}/versions",
            ActorRole.Merchant,
            "merchant.alice",
            new CreateDraftVersionRequest("Second draft v2"));
        using var createV2Res = await _client.SendAsync(createV2Req);
        Assert.Equal(HttpStatusCode.Created, createV2Res.StatusCode);
        var v2 = await createV2Res.Content.ReadFromJsonAsync<VersionDto>(JsonOptions);
        Assert.NotNull(v2);
        Assert.Equal(2, v2.VersionNumber);

        await SubmitVersionViaApiAsync(v2.Id);

        using var withdrawV2Req = CreateRequest(
            HttpMethod.Post,
            $"/api/versions/{v2.Id}/withdraw",
            ActorRole.Merchant,
            "merchant.alice");
        using var withdrawV2Res = await _client.SendAsync(withdrawV2Req);
        Assert.Equal(HttpStatusCode.OK, withdrawV2Res.StatusCode);
        var v2Withdrawn = await withdrawV2Res.Content.ReadFromJsonAsync<VersionDto>(JsonOptions);
        Assert.NotNull(v2Withdrawn);
        Assert.Equal(PolicyState.Withdrawn, v2Withdrawn.State);

        // Slot is free again: create v3 Draft
        using var createV3Req = CreateRequest(
            HttpMethod.Post,
            $"/api/policies/{v1.PolicyId}/versions",
            ActorRole.Merchant,
            "merchant.alice",
            new CreateDraftVersionRequest("Third draft v3"));
        using var createV3Res = await _client.SendAsync(createV3Req);
        Assert.Equal(HttpStatusCode.Created, createV3Res.StatusCode);
        var v3 = await createV3Res.Content.ReadFromJsonAsync<VersionDto>(JsonOptions);
        Assert.NotNull(v3);
        Assert.Equal(3, v3.VersionNumber);
        Assert.Equal(PolicyState.Draft, v3.State);
    }

    [Fact]
    public async Task EditNonDraftVersion_Returns409ProblemDetails()
    {
        var merchantId = UniqueMerchant();
        var v1 = await CreatePolicyViaApiAsync(merchantId, content: "Immutable policy text");

        // Editing Draft works
        using var validEditReq = CreateRequest(
            HttpMethod.Put,
            $"/api/versions/{v1.Id}",
            ActorRole.Merchant,
            "merchant.alice",
            new UpdateDraftRequest("Updated immutable policy text"));
        using var validEditRes = await _client.SendAsync(validEditReq);
        Assert.Equal(HttpStatusCode.OK, validEditRes.StatusCode);

        // Submit -> InReview; editing must return 409 and preserve content
        await SubmitVersionViaApiAsync(v1.Id);

        using var invalidEditReq = CreateRequest(
            HttpMethod.Put,
            $"/api/versions/{v1.Id}",
            ActorRole.Merchant,
            "merchant.alice",
            new UpdateDraftRequest("Tampered text"));
        using var invalidEditRes = await _client.SendAsync(invalidEditReq);
        using var doc = await AssertProblemDetailsAsync(
            invalidEditRes,
            HttpStatusCode.Conflict,
            ProblemDetailsConstants.ConflictErrorType);

        Assert.Contains("InReview", doc.RootElement.GetProperty("detail").GetString(), StringComparison.Ordinal);

        using var detailReq = CreateRequest(
            HttpMethod.Get,
            $"/api/policies/{v1.PolicyId}",
            ActorRole.Merchant,
            "merchant.alice");
        using var detailRes = await _client.SendAsync(detailReq);
        Assert.Equal(HttpStatusCode.OK, detailRes.StatusCode);
        var policyDto = await detailRes.Content.ReadFromJsonAsync<PolicyDto>(JsonOptions);
        Assert.NotNull(policyDto);
        Assert.Equal("Updated immutable policy text", Assert.Single(policyDto.Versions).Content);
    }

    [Fact]
    public async Task IllegalTransition_Returns409WithProblemDetailsExplanation()
    {
        var merchantId = UniqueMerchant();
        var v1 = await CreatePolicyViaApiAsync(merchantId);

        // Cannot approve a Draft directly (must be InReview)
        using var approveDraftReq = CreateRequest(
            HttpMethod.Post,
            $"/api/versions/{v1.Id}/approve",
            ActorRole.ComplianceOfficer,
            "officer.ivanova",
            new DecisionRequest("Try premature approve"));
        using var approveDraftRes = await _client.SendAsync(approveDraftReq);
        using (var doc = await AssertProblemDetailsAsync(
                   approveDraftRes,
                   HttpStatusCode.Conflict,
                   ProblemDetailsConstants.ConflictErrorType))
        {
            var detail = doc.RootElement.GetProperty("detail").GetString()!;
            Assert.Contains("Draft", detail, StringComparison.Ordinal);
            Assert.Contains("ApprovedIndexing", detail, StringComparison.Ordinal);
        }

        // Submit and Reject -> terminal Rejected; cannot approve Rejected
        await SubmitVersionViaApiAsync(v1.Id);

        using var rejectReq = CreateRequest(
            HttpMethod.Post,
            $"/api/versions/{v1.Id}/reject",
            ActorRole.ComplianceOfficer,
            "officer.ivanova",
            new DecisionRequest("Incomplete terms"));
        using var rejectRes = await _client.SendAsync(rejectReq);
        Assert.Equal(HttpStatusCode.OK, rejectRes.StatusCode);

        using var approveRejectedReq = CreateRequest(
            HttpMethod.Post,
            $"/api/versions/{v1.Id}/approve",
            ActorRole.ComplianceOfficer,
            "officer.ivanova");
        using var approveRejectedRes = await _client.SendAsync(approveRejectedReq);
        using var rejectedDoc = await AssertProblemDetailsAsync(
            approveRejectedRes,
            HttpStatusCode.Conflict,
            ProblemDetailsConstants.ConflictErrorType);

        Assert.Contains("terminal", rejectedDoc.RootElement.GetProperty("detail").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ApproveOwnVersion_Returns403_AndLogsDeniedAudit()
    {
        var merchantId = UniqueMerchant();
        var v1 = await CreatePolicyViaApiAsync(merchantId, actor: "merchant.alice");
        await SubmitVersionViaApiAsync(v1.Id, actor: "merchant.alice");

        using var selfApproveReq = CreateRequest(
            HttpMethod.Post,
            $"/api/versions/{v1.Id}/approve",
            ActorRole.ComplianceOfficer,
            "MERCHANT.ALICE",
            new DecisionRequest("Self approve attempt"));
        using var selfApproveRes = await _client.SendAsync(selfApproveReq);

        using (var doc = await AssertProblemDetailsAsync(
                   selfApproveRes,
                   HttpStatusCode.Forbidden,
                   ProblemDetailsConstants.ForbiddenErrorType))
        {
            Assert.Contains("Four-eyes", doc.RootElement.GetProperty("detail").GetString(), StringComparison.OrdinalIgnoreCase);
        }

        using var detailReq = CreateRequest(
            HttpMethod.Get,
            $"/api/policies/{v1.PolicyId}",
            ActorRole.ComplianceOfficer,
            "officer.ivanova");
        using var detailRes = await _client.SendAsync(detailReq);
        Assert.Equal(HttpStatusCode.OK, detailRes.StatusCode);
        var policy = await detailRes.Content.ReadFromJsonAsync<PolicyDto>(JsonOptions);
        Assert.NotNull(policy);

        var version = Assert.Single(policy.Versions);
        Assert.Equal(PolicyState.InReview, version.State);
        Assert.Null(version.ApprovedBy);
        Assert.Null(version.ApprovedAt);

        var deniedAudit = policy.AuditEvents.Last();
        Assert.Equal("ApprovalDenied", deniedAudit.Action);
        Assert.Equal("MERCHANT.ALICE", deniedAudit.Actor);
        Assert.Equal("ComplianceOfficer", deniedAudit.ActorRole);
        Assert.Equal(PolicyState.InReview, deniedAudit.FromState);
        Assert.Equal(PolicyState.InReview, deniedAudit.ToState);
        Assert.Contains("Four-eyes", deniedAudit.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task T7a_ConcurrentOrSecondInProgressVersion_Returns409FromUniqueIndex()
    {
        var merchantId = UniqueMerchant();
        var v1 = await CreatePolicyViaApiAsync(merchantId, content: "Active v1 policy");
        await SubmitVersionViaApiAsync(v1.Id);

        using var approveV1Req = CreateRequest(
            HttpMethod.Post,
            $"/api/versions/{v1.Id}/approve",
            ActorRole.ComplianceOfficer,
            "officer.ivanova");
        using var approveV1Res = await _client.SendAsync(approveV1Req);
        Assert.Equal(HttpStatusCode.OK, approveV1Res.StatusCode);

        // Cannot create a draft while v1 is ApprovedIndexing (ux_policy_versions_one_in_progress)
        using var whileIndexingReq = CreateRequest(
            HttpMethod.Post,
            $"/api/policies/{v1.PolicyId}/versions",
            ActorRole.Merchant,
            "merchant.alice",
            new CreateDraftVersionRequest("Competing v2 while indexing"));
        using var whileIndexingRes = await _client.SendAsync(whileIndexingReq);
        using (await AssertProblemDetailsAsync(
                   whileIndexingRes,
                   HttpStatusCode.Conflict,
                   ProblemDetailsConstants.ConflictErrorType))
        {
        }

        // Simulate v1 activated -> now slot is free; fire two concurrent draft creations for v2
        await ForceVersionStateInDbAsync(v1.Id, PolicyState.Active);

        using var concurrentDraft1 = CreateRequest(
            HttpMethod.Post,
            $"/api/policies/{v1.PolicyId}/versions",
            ActorRole.Merchant,
            "merchant.alice",
            new CreateDraftVersionRequest("Concurrent v2 A"));
        using var concurrentDraft2 = CreateRequest(
            HttpMethod.Post,
            $"/api/policies/{v1.PolicyId}/versions",
            ActorRole.Merchant,
            "merchant.bob",
            new CreateDraftVersionRequest("Concurrent v2 B"));

        var responses = await Task.WhenAll(
            _client.SendAsync(concurrentDraft1),
            _client.SendAsync(concurrentDraft2));

        try
        {
            var created = responses.Where(r => r.StatusCode == HttpStatusCode.Created).ToList();
            var conflicts = responses.Where(r => r.StatusCode == HttpStatusCode.Conflict).ToList();

            Assert.Single(created);
            Assert.Single(conflicts);
            using (await AssertProblemDetailsAsync(
                       conflicts[0],
                       HttpStatusCode.Conflict,
                       ProblemDetailsConstants.ConflictErrorType))
            {
            }

            // Submit winning v2 to InReview; creating v3 must fail with 409
            var v2 = await created[0].Content.ReadFromJsonAsync<VersionDto>(JsonOptions);
            Assert.NotNull(v2);
            await SubmitVersionViaApiAsync(v2.Id);

            using var v3Req = CreateRequest(
                HttpMethod.Post,
                $"/api/policies/{v1.PolicyId}/versions",
                ActorRole.Merchant,
                "merchant.alice",
                new CreateDraftVersionRequest("V3 while v2 InReview"));
            using var v3Res = await _client.SendAsync(v3Req);
            using (await AssertProblemDetailsAsync(
                       v3Res,
                       HttpStatusCode.Conflict,
                       ProblemDetailsConstants.ConflictErrorType))
            {
            }
        }
        finally
        {
            foreach (var r in responses)
            {
                r.Dispose();
            }
        }
    }

    [Fact]
    public async Task T7b_ConcurrentApprovals_OnSameVersion_ExactlyOne200_AndOne409FromXmin()
    {
        var merchantId = UniqueMerchant();
        var v1 = await CreatePolicyViaApiAsync(merchantId, content: "Active v1 policy");
        await ForceVersionStateInDbAsync(v1.Id, PolicyState.Active);

        using var createV2Req = CreateRequest(
            HttpMethod.Post,
            $"/api/policies/{v1.PolicyId}/versions",
            ActorRole.Merchant,
            "merchant.alice",
            new CreateDraftVersionRequest("Candidate v2 policy"));
        using var createV2Res = await _client.SendAsync(createV2Req);
        Assert.Equal(HttpStatusCode.Created, createV2Res.StatusCode);
        var v2 = await createV2Res.Content.ReadFromJsonAsync<VersionDto>(JsonOptions);
        Assert.NotNull(v2);
        await SubmitVersionViaApiAsync(v2.Id);

        using var approve1 = CreateRequest(
            HttpMethod.Post,
            $"/api/versions/{v2.Id}/approve",
            ActorRole.ComplianceOfficer,
            "officer.ivanova",
            new DecisionRequest("Officer 1 approves"));
        using var approve2 = CreateRequest(
            HttpMethod.Post,
            $"/api/versions/{v2.Id}/approve",
            ActorRole.ComplianceOfficer,
            "officer.chen",
            new DecisionRequest("Officer 2 approves"));

        var responses = await Task.WhenAll(
            _client.SendAsync(approve1),
            _client.SendAsync(approve2));

        try
        {
            var successes = responses.Where(r => r.StatusCode == HttpStatusCode.OK).ToList();
            var conflicts = responses.Where(r => r.StatusCode == HttpStatusCode.Conflict).ToList();

            Assert.Single(successes);
            Assert.Single(conflicts);

            using (await AssertProblemDetailsAsync(
                       conflicts[0],
                       HttpStatusCode.Conflict,
                       ProblemDetailsConstants.ConflictErrorType))
            {
            }

            var approved = await successes[0].Content.ReadFromJsonAsync<VersionDto>(JsonOptions);
            Assert.NotNull(approved);
            Assert.Equal(PolicyState.ApprovedIndexing, approved.State);
            Assert.NotNull(approved.ApprovedAt);
            Assert.Null(approved.ActivatedAt);
        }
        finally
        {
            foreach (var r in responses)
            {
                r.Dispose();
            }
        }

        // Also explicitly verify xmin concurrency rejection at repository layer when two scopes load same version
        var merchant2 = UniqueMerchant();
        var secondV1 = await CreatePolicyViaApiAsync(merchant2, content: "Concurrent xmin test v1");
        await SubmitVersionViaApiAsync(secondV1.Id);

        using var scopeA = _fixture.ScopeFactory.CreateScope();
        using var scopeB = _fixture.ScopeFactory.CreateScope();
        var repoA = scopeA.ServiceProvider.GetRequiredService<AuraMarket.Governance.Abstractions.IGovernanceRepository>();
        var repoB = scopeB.ServiceProvider.GetRequiredService<AuraMarket.Governance.Abstractions.IGovernanceRepository>();

        var loadedA = await repoA.GetVersionByIdAsync(secondV1.Id);
        var loadedB = await repoB.GetVersionByIdAsync(secondV1.Id);
        Assert.NotNull(loadedA);
        Assert.NotNull(loadedB);

        loadedA.State = PolicyState.ApprovedIndexing;
        loadedA.ApprovedBy = "officer.ivanova";
        await repoA.SaveChangesAsync();

        loadedB.State = PolicyState.ApprovedIndexing;
        loadedB.ApprovedBy = "officer.chen";
        var conflictEx = await Assert.ThrowsAsync<AuraMarket.Governance.Exceptions.ConflictException>(
            () => repoB.SaveChangesAsync());
        Assert.IsType<DbUpdateConcurrencyException>(conflictEx.InnerException);

        // Verify DB holds exactly 1 ApprovedIndexing row and 1 outbox message for v2
        using var verifyScope = _fixture.ScopeFactory.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AuraMarketDbContext>();
        var v2Rows = await verifyDb.PolicyVersions
            .Where(v => v.PolicyId == v1.PolicyId && (v.State == PolicyState.ApprovedIndexing || v.State == PolicyState.Active))
            .ToListAsync();
        Assert.Equal(2, v2Rows.Count); // v1 Active + v2 ApprovedIndexing
        Assert.Single(v2Rows, v => v.Id == v2.Id && v.State == PolicyState.ApprovedIndexing);
        Assert.Equal(1, await verifyDb.OutboxMessages.CountAsync(o => o.VersionId == v2.Id));
    }

    [Fact]
    public async Task InvalidInput_Returns400WithFieldErrors()
    {
        var merchantId = UniqueMerchant();

        // Empty content
        using var emptyReq = CreateRequest(
            HttpMethod.Post,
            "/api/policies",
            ActorRole.Merchant,
            "merchant.alice",
            new CreatePolicyRequest(merchantId, PolicyType.Return, "   "));
        using var emptyRes = await _client.SendAsync(emptyReq);
        using (var doc = await AssertProblemDetailsAsync(
                   emptyRes,
                   HttpStatusCode.BadRequest,
                   ProblemDetailsConstants.ValidationErrorType))
        {
            Assert.True(doc.RootElement.GetProperty("errors").TryGetProperty("content", out _));
        }

        // Content > 50,000 chars
        using var oversizedReq = CreateRequest(
            HttpMethod.Post,
            "/api/policies",
            ActorRole.Merchant,
            "merchant.alice",
            new CreatePolicyRequest(merchantId, PolicyType.Return, new string('x', 50_001)));
        using var oversizedRes = await _client.SendAsync(oversizedReq);
        using (var doc = await AssertProblemDetailsAsync(
                   oversizedRes,
                   HttpStatusCode.BadRequest,
                   ProblemDetailsConstants.ValidationErrorType))
        {
            Assert.True(doc.RootElement.GetProperty("errors").TryGetProperty("content", out _));
        }

        // Unknown policyType string in JSON
        using var unknownTypeReq = new HttpRequestMessage(HttpMethod.Post, "/api/policies");
        unknownTypeReq.Headers.Add(ProblemDetailsConstants.ActorRoleHeader, nameof(ActorRole.Merchant));
        unknownTypeReq.Headers.Add(ProblemDetailsConstants.ActorIdHeader, "merchant.alice");
        unknownTypeReq.Content = new StringContent(
            $$"""{"merchantId":"{{merchantId}}","policyType":"UnknownPolicyType","content":"Valid policy text"}""",
            Encoding.UTF8,
            "application/json");
        using var unknownTypeRes = await _client.SendAsync(unknownTypeReq);
        using (var doc = await AssertProblemDetailsAsync(
                   unknownTypeRes,
                   HttpStatusCode.BadRequest,
                   ProblemDetailsConstants.ValidationErrorType))
        {
            Assert.True(doc.RootElement.GetProperty("errors").TryGetProperty("policyType", out _));
        }
    }

    [Fact]
    public async Task MissingOrWrongRoleHeaders_Returns401Or403ProblemDetails()
    {
        var merchantId = UniqueMerchant();
        var v1 = await CreatePolicyViaApiAsync(merchantId);
        await SubmitVersionViaApiAsync(v1.Id);

        // Missing X-Aura-Role -> 401
        using var noRoleReq = CreateRequest(HttpMethod.Get, "/api/policies", role: null, actor: "merchant.alice");
        using var noRoleRes = await _client.SendAsync(noRoleReq);
        using (await AssertProblemDetailsAsync(
                   noRoleRes,
                   HttpStatusCode.Unauthorized,
                   ProblemDetailsConstants.UnauthorizedErrorType))
        {
        }

        // Missing X-Aura-Actor -> 401
        using var noActorReq = CreateRequest(HttpMethod.Get, "/api/policies", role: ActorRole.SupportAgent, actor: null);
        using var noActorRes = await _client.SendAsync(noActorReq);
        using (await AssertProblemDetailsAsync(
                   noActorRes,
                   HttpStatusCode.Unauthorized,
                   ProblemDetailsConstants.UnauthorizedErrorType))
        {
        }

        // Numeric or invalid X-Aura-Role -> 401
        using var invalidRoleReq = new HttpRequestMessage(HttpMethod.Get, "/api/policies");
        invalidRoleReq.Headers.Add(ProblemDetailsConstants.ActorRoleHeader, "1");
        invalidRoleReq.Headers.Add(ProblemDetailsConstants.ActorIdHeader, "attacker");
        using var invalidRoleRes = await _client.SendAsync(invalidRoleReq);
        using (await AssertProblemDetailsAsync(
                   invalidRoleRes,
                   HttpStatusCode.Unauthorized,
                   ProblemDetailsConstants.UnauthorizedErrorType))
        {
        }

        // Merchant calling /approve -> 403
        using var merchantApproveReq = CreateRequest(
            HttpMethod.Post,
            $"/api/versions/{v1.Id}/approve",
            ActorRole.Merchant,
            "merchant.bob");
        using var merchantApproveRes = await _client.SendAsync(merchantApproveReq);
        using (await AssertProblemDetailsAsync(
                   merchantApproveRes,
                   HttpStatusCode.Forbidden,
                   ProblemDetailsConstants.ForbiddenErrorType))
        {
        }

        // Merchant calling /revoke -> 403
        using var merchantRevokeReq = CreateRequest(
            HttpMethod.Post,
            $"/api/versions/{v1.Id}/revoke",
            ActorRole.Merchant,
            "merchant.bob");
        using var merchantRevokeRes = await _client.SendAsync(merchantRevokeReq);
        using (await AssertProblemDetailsAsync(
                   merchantRevokeRes,
                   HttpStatusCode.Forbidden,
                   ProblemDetailsConstants.ForbiddenErrorType))
        {
        }

        // SupportAgent calling POST /api/policies -> 403
        using var supportCreateReq = CreateRequest(
            HttpMethod.Post,
            "/api/policies",
            ActorRole.SupportAgent,
            "agent.bob",
            new CreatePolicyRequest(UniqueMerchant(), PolicyType.Warranty, "Warranty text"));
        using var supportCreateRes = await _client.SendAsync(supportCreateReq);
        using (await AssertProblemDetailsAsync(
                   supportCreateRes,
                   HttpStatusCode.Forbidden,
                   ProblemDetailsConstants.ForbiddenErrorType))
        {
        }
    }

    [Fact]
    public async Task PolicyListDetailDiffAndOutboxErrorVisibility_WorkAcrossAllValidRoles()
    {
        var merchantId = UniqueMerchant();
        var v1 = await CreatePolicyViaApiAsync(merchantId, PolicyType.Warranty, "Line 1\nLine 2");
        await ForceVersionStateInDbAsync(v1.Id, PolicyState.Active);

        using var createV2Req = CreateRequest(
            HttpMethod.Post,
            $"/api/policies/{v1.PolicyId}/versions",
            ActorRole.Merchant,
            "merchant.alice",
            new CreateDraftVersionRequest("Line 1\nLine 2 updated\nLine 3"));
        using var createV2Res = await _client.SendAsync(createV2Req);
        Assert.Equal(HttpStatusCode.Created, createV2Res.StatusCode);
        var v2 = await createV2Res.Content.ReadFromJsonAsync<VersionDto>(JsonOptions);
        Assert.NotNull(v2);

        await SubmitVersionViaApiAsync(v2.Id);
        using var approveV2Req = CreateRequest(
            HttpMethod.Post,
            $"/api/versions/{v2.Id}/approve",
            ActorRole.ComplianceOfficer,
            "officer.ivanova",
            new DecisionRequest("Approved v2"));
        using var approveV2Res = await _client.SendAsync(approveV2Req);
        Assert.Equal(HttpStatusCode.OK, approveV2Res.StatusCode);

        // Simulate outbox failure details written by IndexingWorker so GET populates LastIndexingError & IndexingAttempts
        using (var scope = _fixture.ScopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AuraMarketDbContext>();
            var outbox = await db.OutboxMessages.FirstAsync(m => m.VersionId == v2.Id);
            outbox.Attempts = 5;
            outbox.LastError = "Prompt injection pattern detected in chunk 1";
            await db.SaveChangesAsync();
        }

        // GET /api/policies?merchantId=... as Merchant
        using var listReq = CreateRequest(
            HttpMethod.Get,
            $"/api/policies?merchantId={Uri.EscapeDataString(merchantId)}",
            ActorRole.Merchant,
            "merchant.alice");
        using var listRes = await _client.SendAsync(listReq);
        Assert.Equal(HttpStatusCode.OK, listRes.StatusCode);
        var list = await listRes.Content.ReadFromJsonAsync<List<PolicyDto>>(JsonOptions);
        Assert.NotNull(list);
        var listedPolicy = Assert.Single(list);
        Assert.Equal(v1.PolicyId, listedPolicy.Id);

        // GET /api/policies/{policyId} as ComplianceOfficer
        using var detailReq = CreateRequest(
            HttpMethod.Get,
            $"/api/policies/{v1.PolicyId}",
            ActorRole.ComplianceOfficer,
            "officer.ivanova");
        using var detailRes = await _client.SendAsync(detailReq);
        Assert.Equal(HttpStatusCode.OK, detailRes.StatusCode);
        var detail = await detailRes.Content.ReadFromJsonAsync<PolicyDto>(JsonOptions);
        Assert.NotNull(detail);
        Assert.Equal(2, detail.Versions.Count);
        var v2Detail = detail.Versions.Single(v => v.Id == v2.Id);
        Assert.Equal(5, v2Detail.IndexingAttempts);
        Assert.Equal("Prompt injection pattern detected in chunk 1", v2Detail.LastIndexingError);
        Assert.NotNull(v2Detail.ApprovedAt);
        Assert.Null(v2Detail.ActivatedAt);
        Assert.True(detail.AuditEvents.Count >= 4);

        // GET /api/policies/{policyId}/versions/{versionId}/diff
        using var diffReq = CreateRequest(
            HttpMethod.Get,
            $"/api/policies/{v1.PolicyId}/versions/{v2.Id}/diff",
            ActorRole.ComplianceOfficer,
            "officer.ivanova");
        using var diffRes = await _client.SendAsync(diffReq);
        Assert.Equal(HttpStatusCode.OK, diffRes.StatusCode);
        var diff = await diffRes.Content.ReadFromJsonAsync<DiffDto>(JsonOptions);
        Assert.NotNull(diff);
        Assert.Equal(v1.Id, diff.ActiveVersionId);
        Assert.Equal(1, diff.ActiveVersionNumber);
        Assert.Equal(v2.Id, diff.CandidateVersionId);
        Assert.Equal(2, diff.CandidateVersionNumber);
        Assert.Contains(diff.Lines, l => l.Kind == DiffLineKind.Removed && l.Text == "Line 2");
        Assert.Contains(diff.Lines, l => l.Kind == DiffLineKind.Added && l.Text == "Line 2 updated");
        Assert.Contains(diff.Lines, l => l.Kind == DiffLineKind.Added && l.Text == "Line 3");

        // Revoke active v1 as ComplianceOfficer
        using var revokeReq = CreateRequest(
            HttpMethod.Post,
            $"/api/versions/{v1.Id}/revoke",
            ActorRole.ComplianceOfficer,
            "officer.ivanova",
            new DecisionRequest("Emergency revoke"));
        using var revokeRes = await _client.SendAsync(revokeReq);
        Assert.Equal(HttpStatusCode.OK, revokeRes.StatusCode);
        var revoked = await revokeRes.Content.ReadFromJsonAsync<VersionDto>(JsonOptions);
        Assert.NotNull(revoked);
        Assert.Equal(PolicyState.Revoked, revoked.State);
    }

    [Fact]
    public async Task Repository_TranslatesPostgres23505UniqueViolations_ToConflictException_AndUsesDbNowTimestamps()
    {
        var merchantId = UniqueMerchant();
        var v1 = await CreatePolicyViaApiAsync(merchantId, PolicyType.Fulfillment, "V1 fulfillment");
        await SubmitVersionViaApiAsync(v1.Id);

        using var approveReq = CreateRequest(
            HttpMethod.Post,
            $"/api/versions/{v1.Id}/approve",
            ActorRole.ComplianceOfficer,
            "officer.ivanova",
            new DecisionRequest("Approve v1"));
        using var approveRes = await _client.SendAsync(approveReq);
        Assert.Equal(HttpStatusCode.OK, approveRes.StatusCode);
        var approvedDto = await approveRes.Content.ReadFromJsonAsync<VersionDto>(JsonOptions);
        Assert.NotNull(approvedDto);
        Assert.NotNull(approvedDto.ApprovedAt);

        // Verify DB approved_at and outbox payload approvedAt match the returned DB-now timestamp
        using (var verifyScope = _fixture.ScopeFactory.CreateScope())
        {
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AuraMarketDbContext>();
            var dbVersion = await verifyDb.PolicyVersions.AsNoTracking().FirstAsync(v => v.Id == v1.Id);
            var outbox = await verifyDb.OutboxMessages.AsNoTracking().FirstAsync(o => o.VersionId == v1.Id);
            using var payload = JsonDocument.Parse(outbox.PayloadJson);
            var outboxApprovedAt = payload.RootElement.GetProperty("approvedAt").GetDateTimeOffset();

            Assert.Equal(dbVersion.ApprovedAt, approvedDto.ApprovedAt);
            Assert.Equal(dbVersion.ApprovedAt, outboxApprovedAt);
            Assert.Null(dbVersion.ActivatedAt);
        }

        // Trigger ux_policies_merchant_type (23505) through GovernanceRepository directly
        using (var scope = _fixture.ScopeFactory.CreateScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<AuraMarket.Governance.Abstractions.IGovernanceRepository>();
            await repo.AddPolicyAsync(new AuraMarket.Governance.Entities.Policy
            {
                Id = Guid.NewGuid(),
                MerchantId = merchantId,
                PolicyType = PolicyType.Fulfillment
            });

            var ex = await Assert.ThrowsAsync<AuraMarket.Governance.Exceptions.ConflictException>(
                () => repo.SaveChangesAsync());
            var pg = Assert.IsType<Npgsql.PostgresException>(ex.InnerException);
            Assert.Equal(Npgsql.PostgresErrorCodes.UniqueViolation, pg.SqlState);
            Assert.Equal("ux_policies_merchant_type", pg.ConstraintName);
        }

        // Trigger ux_policy_versions_one_in_progress (23505) while v1 is ApprovedIndexing
        using (var scope = _fixture.ScopeFactory.CreateScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<AuraMarket.Governance.Abstractions.IGovernanceRepository>();
            await repo.AddVersionAsync(new AuraMarket.Governance.Entities.PolicyVersion
            {
                Id = Guid.NewGuid(),
                PolicyId = v1.PolicyId,
                VersionNumber = 2,
                State = PolicyState.Draft,
                Content = "Competing draft violating one_in_progress",
                Author = "merchant.alice"
            });

            var ex = await Assert.ThrowsAsync<AuraMarket.Governance.Exceptions.ConflictException>(
                () => repo.SaveChangesAsync());
            var pg = Assert.IsType<Npgsql.PostgresException>(ex.InnerException);
            Assert.Equal(Npgsql.PostgresErrorCodes.UniqueViolation, pg.SqlState);
            Assert.Equal("ux_policy_versions_one_in_progress", pg.ConstraintName);
        }

        // Force v1 Active and trigger ux_policy_versions_one_active (23505)
        await ForceVersionStateInDbAsync(v1.Id, PolicyState.Active);
        using (var scope = _fixture.ScopeFactory.CreateScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<AuraMarket.Governance.Abstractions.IGovernanceRepository>();
            await repo.AddVersionAsync(new AuraMarket.Governance.Entities.PolicyVersion
            {
                Id = Guid.NewGuid(),
                PolicyId = v1.PolicyId,
                VersionNumber = 3,
                State = PolicyState.Active,
                Content = "Competing active violating one_active",
                Author = "merchant.alice"
            });

            var ex = await Assert.ThrowsAsync<AuraMarket.Governance.Exceptions.ConflictException>(
                () => repo.SaveChangesAsync());
            var pg = Assert.IsType<Npgsql.PostgresException>(ex.InnerException);
            Assert.Equal(Npgsql.PostgresErrorCodes.UniqueViolation, pg.SqlState);
            Assert.Equal("ux_policy_versions_one_active", pg.ConstraintName);
        }
    }

    [Fact]
    public async Task NotFoundInvalidRouteGuidMalformedJsonAndDiffWithoutActive_ReturnExpectedProblemDetailsAndDtos()
    {
        var merchantId = UniqueMerchant();
        var v1 = await CreatePolicyViaApiAsync(merchantId, PolicyType.Return, "First line\nSecond line");

        // Diff when no Active version exists -> all lines Added, ActiveVersionId is null
        using var diffReq = CreateRequest(
            HttpMethod.Get,
            $"/api/policies/{v1.PolicyId}/versions/{v1.Id}/diff",
            ActorRole.Merchant,
            "merchant.alice");
        using var diffRes = await _client.SendAsync(diffReq);
        Assert.Equal(HttpStatusCode.OK, diffRes.StatusCode);
        var diff = await diffRes.Content.ReadFromJsonAsync<DiffDto>(JsonOptions);
        Assert.NotNull(diff);
        Assert.Null(diff.ActiveVersionId);
        Assert.Null(diff.ActiveVersionNumber);
        Assert.All(diff.Lines, l => Assert.Equal(DiffLineKind.Added, l.Kind));

        // 404 on unknown policyId
        using var missingPolicyReq = CreateRequest(
            HttpMethod.Get,
            $"/api/policies/{Guid.NewGuid()}",
            ActorRole.ComplianceOfficer,
            "officer.ivanova");
        using var missingPolicyRes = await _client.SendAsync(missingPolicyReq);
        using (await AssertProblemDetailsAsync(
                   missingPolicyRes,
                   HttpStatusCode.NotFound,
                   ProblemDetailsConstants.NotFoundErrorType))
        {
        }

        // 400 ProblemDetails on invalid route Guid
        using var badGuidReq = CreateRequest(
            HttpMethod.Get,
            "/api/policies/not-a-guid",
            ActorRole.ComplianceOfficer,
            "officer.ivanova");
        using var badGuidRes = await _client.SendAsync(badGuidReq);
        using (var doc = await AssertProblemDetailsAsync(
                   badGuidRes,
                   HttpStatusCode.BadRequest,
                   ProblemDetailsConstants.ValidationErrorType))
        {
            Assert.True(doc.RootElement.TryGetProperty("errors", out _));
        }

        // 400 ProblemDetails on malformed JSON body
        using var malformedJsonReq = new HttpRequestMessage(HttpMethod.Post, "/api/policies");
        malformedJsonReq.Headers.Add(ProblemDetailsConstants.ActorRoleHeader, nameof(ActorRole.Merchant));
        malformedJsonReq.Headers.Add(ProblemDetailsConstants.ActorIdHeader, "merchant.alice");
        malformedJsonReq.Content = new StringContent("{invalid-json", Encoding.UTF8, "application/json");
        using var malformedJsonRes = await _client.SendAsync(malformedJsonReq);
        using (var doc = await AssertProblemDetailsAsync(
                   malformedJsonRes,
                   HttpStatusCode.BadRequest,
                   ProblemDetailsConstants.ValidationErrorType))
        {
            Assert.True(doc.RootElement.TryGetProperty("errors", out _));
        }

        // OpenAPI stays unauthenticated
        using var openApiRes = await _client.GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, openApiRes.StatusCode);
    }

    [Fact]
    public async Task SupportAgent_Receives403Forbidden_OnGovernanceReadEndpoints()
    {
        var merchantId = UniqueMerchant();
        var v1 = await CreatePolicyViaApiAsync(merchantId, PolicyType.Return, "Draft content hidden from support");

        using (var listReq = CreateRequest(HttpMethod.Get, "/api/policies", ActorRole.SupportAgent, "agent.bob"))
        using (var listRes = await _client.SendAsync(listReq))
        using (await AssertProblemDetailsAsync(listRes, HttpStatusCode.Forbidden, ProblemDetailsConstants.ForbiddenErrorType))
        {
        }

        using (var detailReq = CreateRequest(HttpMethod.Get, $"/api/policies/{v1.PolicyId}", ActorRole.SupportAgent, "agent.bob"))
        using (var detailRes = await _client.SendAsync(detailReq))
        using (await AssertProblemDetailsAsync(detailRes, HttpStatusCode.Forbidden, ProblemDetailsConstants.ForbiddenErrorType))
        {
        }

        using (var diffReq = CreateRequest(HttpMethod.Get, $"/api/policies/{v1.PolicyId}/versions/{v1.Id}/diff", ActorRole.SupportAgent, "agent.bob"))
        using (var diffRes = await _client.SendAsync(diffReq))
        using (await AssertProblemDetailsAsync(diffRes, HttpStatusCode.Forbidden, ProblemDetailsConstants.ForbiddenErrorType))
        {
        }
    }

    [Fact]
    public async Task ThreeActorFourEyes_DeniesAuthorEditorAndSubmitter_AllowsIndependentOfficer()
    {
        var merchantId = UniqueMerchant();
        var v1 = await CreatePolicyViaApiAsync(merchantId, PolicyType.Return, "Initial draft", actor: "merchant.alice");

        using (var editReq = CreateRequest(
                   HttpMethod.Put,
                   $"/api/versions/{v1.Id}",
                   ActorRole.Merchant,
                   "merchant.bob",
                   new UpdateDraftRequest("Edited draft by Bob")))
        using (var editRes = await _client.SendAsync(editReq))
        {
            Assert.Equal(HttpStatusCode.OK, editRes.StatusCode);
        }

        await SubmitVersionViaApiAsync(v1.Id, actor: "merchant.carol", reason: "Submitted by Carol");

        foreach (var blockedActor in new[] { "merchant.bob", "MERCHANT.CAROL", "merchant.alice" })
        {
            using var approveReq = CreateRequest(
                HttpMethod.Post,
                $"/api/versions/{v1.Id}/approve",
                ActorRole.ComplianceOfficer,
                blockedActor,
                new DecisionRequest("Should be blocked"));
            using var approveRes = await _client.SendAsync(approveReq);
            using (await AssertProblemDetailsAsync(
                       approveRes,
                       HttpStatusCode.Forbidden,
                       ProblemDetailsConstants.ForbiddenErrorType))
            {
            }
        }

        using (var daveReq = CreateRequest(
                   HttpMethod.Post,
                   $"/api/versions/{v1.Id}/approve",
                   ActorRole.ComplianceOfficer,
                   "officer.dave",
                   new DecisionRequest("Approved by Dave")))
        using (var daveRes = await _client.SendAsync(daveReq))
        {
            Assert.Equal(HttpStatusCode.OK, daveRes.StatusCode);
            var approved = await daveRes.Content.ReadFromJsonAsync<VersionDto>(JsonOptions);
            Assert.NotNull(approved);
            Assert.Equal(PolicyState.ApprovedIndexing, approved.State);
            Assert.Equal("officer.dave", approved.ApprovedBy);
        }

        using var detailReq = CreateRequest(
            HttpMethod.Get,
            $"/api/policies/{v1.PolicyId}",
            ActorRole.ComplianceOfficer,
            "officer.dave");
        using var detailRes = await _client.SendAsync(detailReq);
        Assert.Equal(HttpStatusCode.OK, detailRes.StatusCode);
        var detail = await detailRes.Content.ReadFromJsonAsync<PolicyDto>(JsonOptions);
        Assert.NotNull(detail);

        var deniedAudits = detail.AuditEvents.Where(a => a.Action == "ApprovalDenied").ToList();
        Assert.Equal(3, deniedAudits.Count);
        Assert.Contains(deniedAudits, a => a.Actor == "merchant.bob");
        Assert.Contains(deniedAudits, a => a.Actor == "MERCHANT.CAROL");
        Assert.Contains(deniedAudits, a => a.Actor == "merchant.alice");
    }

    [Fact]
    public async Task PolicyAuditEvents_AreAppendOnly_AndCannotBeOrphanedByPolicyDelete()
    {
        var merchantId = UniqueMerchant();
        var v1 = await CreatePolicyViaApiAsync(merchantId, PolicyType.Warranty, "Audit append-only test");

        await using var conn = new Npgsql.NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();

        await using (var updateCmd = new Npgsql.NpgsqlCommand(
            "UPDATE policy_audit_events SET reason = 'tampered' WHERE policy_id = @policyId;",
            conn))
        {
            updateCmd.Parameters.AddWithValue("policyId", v1.PolicyId);
            var ex = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => updateCmd.ExecuteNonQueryAsync());
            Assert.Equal("23001", ex.SqlState);
        }

        await using (var deleteAuditCmd = new Npgsql.NpgsqlCommand(
            "DELETE FROM policy_audit_events WHERE policy_id = @policyId;",
            conn))
        {
            deleteAuditCmd.Parameters.AddWithValue("policyId", v1.PolicyId);
            var ex = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => deleteAuditCmd.ExecuteNonQueryAsync());
            Assert.Equal("23001", ex.SqlState);
        }

        await using (var deletePolicyCmd = new Npgsql.NpgsqlCommand(
            "DELETE FROM policies WHERE id = @policyId;",
            conn))
        {
            deletePolicyCmd.Parameters.AddWithValue("policyId", v1.PolicyId);
            var ex = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => deletePolicyCmd.ExecuteNonQueryAsync());
            Assert.Equal("23503", ex.SqlState);
        }
    }
}
