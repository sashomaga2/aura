using System.Text.Json;
using AuraMarket.Contracts;
using AuraMarket.Governance.Abstractions;
using AuraMarket.Governance.Entities;
using AuraMarket.Governance.Exceptions;
using AuraMarket.Governance.Services;

namespace AuraMarket.Governance.Tests;

public sealed class PolicyGovernanceServiceTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

    private static (PolicyGovernanceService Service, FakeGovernanceRepository Repo, FakeClock Clock) CreateSut()
    {
        var repo = new FakeGovernanceRepository();
        var clock = new FakeClock(BaseTime);
        var service = new PolicyGovernanceService(repo, clock);
        return (service, repo, clock);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\r\n\t")]
    public async Task CreatePolicy_WhenContentEmptyOrWhitespace_ThrowsValidation(string invalidContent)
    {
        var (service, _, _) = CreateSut();

        var ex = await Assert.ThrowsAsync<ValidationException>(() =>
            service.CreatePolicyAsync("m_test", PolicyType.Return, invalidContent, "merchant.alice", CancellationToken.None));

        Assert.True(ex.Errors.ContainsKey("content"));
    }

    [Fact]
    public async Task CreateDraft_WhenContentEmptyOrOver50000Chars_ThrowsValidation()
    {
        var (service, _, _) = CreateSut();
        var v1 = await service.CreatePolicyAsync("m_test", PolicyType.Return, "Initial policy text", "merchant.alice", CancellationToken.None);
        await service.WithdrawAsync(v1.Id, "merchant.alice", "Free slot", CancellationToken.None);

        await Assert.ThrowsAsync<ValidationException>(() =>
            service.CreateDraftVersionAsync(v1.PolicyId, "", "merchant.alice", CancellationToken.None));

        await Assert.ThrowsAsync<ValidationException>(() =>
            service.CreateDraftVersionAsync(v1.PolicyId, "   ", "merchant.alice", CancellationToken.None));

        var ex = await Assert.ThrowsAsync<ValidationException>(() =>
            service.CreateDraftVersionAsync(v1.PolicyId, new string('a', 50_001), "merchant.alice", CancellationToken.None));

        Assert.True(ex.Errors.ContainsKey("content"));
    }

    [Fact]
    public async Task CreateDraft_WhenContentExactly50000Chars_Succeeds()
    {
        var (service, _, _) = CreateSut();
        var maxValidContent = new string('a', 50_000);

        var version = await service.CreatePolicyAsync("m_test", PolicyType.Warranty, maxValidContent, "merchant.alice", CancellationToken.None);

        Assert.Equal(PolicyState.Draft, version.State);
        Assert.Equal(50_000, version.Content.Length);
    }

    [Fact]
    public async Task CreatePolicy_WhenInvalidPolicyTypeOrMerchant_ThrowsValidation()
    {
        var (service, _, _) = CreateSut();

        var invalidTypeEx = await Assert.ThrowsAsync<ValidationException>(() =>
            service.CreatePolicyAsync("m_test", (PolicyType)999, "Valid content", "merchant.alice", CancellationToken.None));
        Assert.True(invalidTypeEx.Errors.ContainsKey("policyType"));

        var invalidMerchantEx = await Assert.ThrowsAsync<ValidationException>(() =>
            service.CreatePolicyAsync("   ", PolicyType.Return, "Valid content", "merchant.alice", CancellationToken.None));
        Assert.True(invalidMerchantEx.Errors.ContainsKey("merchantId"));
    }

    [Fact]
    public async Task CreatePolicy_WhenMerchantAndTypeAlreadyExists_ThrowsConflict()
    {
        var (service, _, _) = CreateSut();
        await service.CreatePolicyAsync("m_test", PolicyType.Return, "V1 policy", "merchant.alice", CancellationToken.None);

        await Assert.ThrowsAsync<ConflictException>(() =>
            service.CreatePolicyAsync("m_test", PolicyType.Return, "Duplicate policy", "merchant.alice", CancellationToken.None));
    }

    [Theory]
    [InlineData(PolicyState.InReview)]
    [InlineData(PolicyState.ApprovedIndexing)]
    [InlineData(PolicyState.Active)]
    [InlineData(PolicyState.Rejected)]
    [InlineData(PolicyState.Superseded)]
    [InlineData(PolicyState.Revoked)]
    [InlineData(PolicyState.Withdrawn)]
    [InlineData(PolicyState.IndexingFailed)]
    public async Task UpdateDraftContent_WhenNotDraft_ThrowsConflict(PolicyState nonDraftState)
    {
        var (service, repo, _) = CreateSut();
        var version = await service.CreatePolicyAsync("m_test", PolicyType.Return, "Original content", "merchant.alice", CancellationToken.None);
        repo.ForceSetState(version.Id, nonDraftState);

        await Assert.ThrowsAsync<ConflictException>(() =>
            service.UpdateDraftContentAsync(version.Id, "Tampered content", "merchant.alice", CancellationToken.None));

        Assert.Equal("Original content", repo.GetVersion(version.Id)!.Content);
    }

    [Fact]
    public async Task UpdateDraftContent_WhenDraft_UpdatesContent()
    {
        var (service, _, _) = CreateSut();
        var version = await service.CreatePolicyAsync("m_test", PolicyType.Return, "Original content", "merchant.alice", CancellationToken.None);

        var updated = await service.UpdateDraftContentAsync(version.Id, "Revised draft content", "merchant.alice", CancellationToken.None);

        Assert.Equal("Revised draft content", updated.Content);
        Assert.Equal(PolicyState.Draft, updated.State);
    }

    [Theory]
    [InlineData("merchant.alice", "merchant.alice")]
    [InlineData("merchant.alice", "MERCHANT.ALICE")]
    public async Task Approve_WhenApproverEqualsAuthor_ThrowsForbidden_AndWritesAuditRow(string author, string approver)
    {
        var (service, repo, clock) = CreateSut();
        var version = await service.CreatePolicyAsync("m_test", PolicyType.Return, "Returns accepted within 30 days.", author, CancellationToken.None);
        await service.SubmitForReviewAsync(version.Id, author, "Ready for review", CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(5));

        await Assert.ThrowsAsync<ForbiddenException>(() =>
            service.ApproveAsync(version.Id, approver, "Self approving", CancellationToken.None));

        var current = repo.GetVersion(version.Id)!;
        Assert.Equal(PolicyState.InReview, current.State);
        Assert.Null(current.ApprovedBy);
        Assert.Null(current.ApprovedAt);
        Assert.Empty(repo.OutboxMessages);

        var deniedAudit = repo.AuditEvents.Last();
        Assert.Equal(version.PolicyId, deniedAudit.PolicyId);
        Assert.Equal(version.Id, deniedAudit.VersionId);
        Assert.Equal(approver, deniedAudit.Actor);
        Assert.Equal("ComplianceOfficer", deniedAudit.ActorRole);
        Assert.Equal(PolicyState.InReview, deniedAudit.FromState);
        Assert.Equal(PolicyState.InReview, deniedAudit.ToState);
        Assert.Equal("Four-eyes violation: author cannot approve own version", deniedAudit.Reason);
        Assert.Equal(BaseTime.AddMinutes(5), deniedAudit.CreatedAt);
    }

    [Fact]
    public async Task Approve_WhenApproverDiffersFromAuthor_MovesToApprovedIndexing_AndEnqueuesOutbox()
    {
        var (service, repo, clock) = CreateSut();
        var version = await service.CreatePolicyAsync("m_test", PolicyType.Return, "Returns accepted within 30 days.", "merchant.alice", CancellationToken.None);
        await service.SubmitForReviewAsync(version.Id, "merchant.alice", null, CancellationToken.None);
        var approvedAt = BaseTime.AddMinutes(10);
        clock.Set(approvedAt);

        var approved = await service.ApproveAsync(version.Id, "officer.ivanova", "Looks compliant", CancellationToken.None);

        Assert.Equal(PolicyState.ApprovedIndexing, approved.State);
        Assert.Equal("officer.ivanova", approved.ApprovedBy);
        Assert.Equal(approvedAt, approved.ApprovedAt);
        Assert.Null(approved.ActivatedAt);

        var outbox = Assert.Single(repo.OutboxMessages);
        Assert.Equal("VersionApproved", outbox.EventType);
        Assert.Equal(version.Id, outbox.VersionId);

        using var payload = JsonDocument.Parse(outbox.PayloadJson);
        Assert.Equal(version.Id, payload.RootElement.GetProperty("versionId").GetGuid());
        Assert.Equal(version.PolicyId, payload.RootElement.GetProperty("policyId").GetGuid());
    }

    [Fact]
    public async Task Approve_ThreeActorFourEyes_DeniesAuthorEditorAndSubmitter_AllowsIndependentOfficer()
    {
        var (service, repo, clock) = CreateSut();
        var version = await service.CreatePolicyAsync("m_test", PolicyType.Return, "Initial draft", "  merchant.alice  ", CancellationToken.None);
        Assert.Null(version.LastEditedBy);
        Assert.Null(version.SubmittedBy);
        clock.Advance(TimeSpan.FromMinutes(1));
        await service.UpdateDraftContentAsync(version.Id, "Edited draft", "  merchant.bob  ", CancellationToken.None);
        Assert.Equal("merchant.bob", version.LastEditedBy);
        clock.Advance(TimeSpan.FromMinutes(1));
        await service.SubmitForReviewAsync(version.Id, "  merchant.carol  ", "Ready for compliance", CancellationToken.None);
        Assert.Equal("merchant.carol", version.SubmittedBy);

        foreach (var restrictedApprover in new[] { "MERCHANT.ALICE", "merchant.bob", "MERCHANT.BOB", "merchant.carol", "MERCHANT.CAROL" })
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            await Assert.ThrowsAsync<ForbiddenException>(() =>
                service.ApproveAsync(version.Id, restrictedApprover, "Attempt self/participant approve", CancellationToken.None));

            var current = repo.GetVersion(version.Id)!;
            Assert.Equal(PolicyState.InReview, current.State);
            Assert.Null(current.ApprovedBy);
            Assert.Empty(repo.OutboxMessages);

            var deniedAudit = repo.AuditEvents.Last();
            Assert.Equal("ApprovalDenied", deniedAudit.Action);
            Assert.Equal(restrictedApprover, deniedAudit.Actor);
            Assert.Equal(PolicyState.InReview, deniedAudit.FromState);
            Assert.Equal(PolicyState.InReview, deniedAudit.ToState);
        }

        clock.Advance(TimeSpan.FromMinutes(1));
        var approved = await service.ApproveAsync(version.Id, "officer.dave", "Independent approval", CancellationToken.None);

        Assert.Equal(PolicyState.ApprovedIndexing, approved.State);
        Assert.Equal("officer.dave", approved.ApprovedBy);
        Assert.Single(repo.OutboxMessages);
    }

    [Fact]
    public async Task Withdraw_FromDraftAndInReview_TransitionsToWithdrawn_AndAllowsNewDraft()
    {
        var (service, _, _) = CreateSut();

        var v1 = await service.CreatePolicyAsync("m_test", PolicyType.Return, "Draft v1", "merchant.alice", CancellationToken.None);
        var v1Withdrawn = await service.WithdrawAsync(v1.Id, "merchant.alice", "Typo in v1", CancellationToken.None);
        Assert.Equal(PolicyState.Withdrawn, v1Withdrawn.State);

        var v2 = await service.CreateDraftVersionAsync(v1.PolicyId, "Draft v2", "merchant.alice", CancellationToken.None);
        Assert.Equal(2, v2.VersionNumber);
        await service.SubmitForReviewAsync(v2.Id, "merchant.alice", "Submitted", CancellationToken.None);
        var v2Withdrawn = await service.WithdrawAsync(v2.Id, "merchant.alice", "Pulled from review", CancellationToken.None);
        Assert.Equal(PolicyState.Withdrawn, v2Withdrawn.State);

        var v3 = await service.CreateDraftVersionAsync(v1.PolicyId, "Draft v3", "merchant.alice", CancellationToken.None);
        Assert.Equal(3, v3.VersionNumber);
        Assert.Equal(PolicyState.Draft, v3.State);
    }

    [Theory]
    [InlineData(PolicyState.Active)]
    [InlineData(PolicyState.ApprovedIndexing)]
    [InlineData(PolicyState.Rejected)]
    [InlineData(PolicyState.Superseded)]
    [InlineData(PolicyState.Revoked)]
    [InlineData(PolicyState.Withdrawn)]
    [InlineData(PolicyState.IndexingFailed)]
    public async Task Withdraw_WhenNotDraftOrInReview_ThrowsConflict(PolicyState state)
    {
        var (service, repo, _) = CreateSut();
        var version = await service.CreatePolicyAsync("m_test", PolicyType.Return, "Policy text", "merchant.alice", CancellationToken.None);
        repo.ForceSetState(version.Id, state);

        await Assert.ThrowsAsync<ConflictException>(() =>
            service.WithdrawAsync(version.Id, "merchant.alice", "Cannot withdraw", CancellationToken.None));
    }

    [Theory]
    [InlineData(PolicyState.Draft)]
    [InlineData(PolicyState.InReview)]
    [InlineData(PolicyState.ApprovedIndexing)]
    public async Task CreateDraftVersion_WhenPolicyHasInProgressVersion_ThrowsConflict(PolicyState inProgressState)
    {
        var (service, repo, _) = CreateSut();
        var v1 = await service.CreatePolicyAsync("m_test", PolicyType.Return, "Policy text", "merchant.alice", CancellationToken.None);
        repo.ForceSetState(v1.Id, inProgressState);

        await Assert.ThrowsAsync<ConflictException>(() =>
            service.CreateDraftVersionAsync(v1.PolicyId, "Competing draft", "merchant.alice", CancellationToken.None));
    }

    [Fact]
    public async Task EveryTransition_AppendsAuditEvent_WithActorFromToAndReason()
    {
        var (service, repo, clock) = CreateSut();

        var v1 = await service.CreatePolicyAsync("m_test", PolicyType.Fulfillment, "V1 content", "merchant.alice", CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(1));
        await service.SubmitForReviewAsync(v1.Id, "merchant.alice", "Initial submit", CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(1));
        await service.RejectAsync(v1.Id, "officer.ivanova", "Missing SLA", CancellationToken.None);

        clock.Advance(TimeSpan.FromMinutes(1));
        var v2 = await service.CreateDraftVersionAsync(v1.PolicyId, "V2 content", "merchant.alice", CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(1));
        await service.WithdrawAsync(v2.Id, "merchant.alice", "Need legal review", CancellationToken.None);

        clock.Advance(TimeSpan.FromMinutes(1));
        var v3 = await service.CreateDraftVersionAsync(v1.PolicyId, "V3 content", "merchant.alice", CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(1));
        await service.SubmitForReviewAsync(v3.Id, "merchant.alice", "Final submit", CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(1));
        await service.ApproveAsync(v3.Id, "officer.ivanova", "Approved v3", CancellationToken.None);

        repo.ForceSetState(v3.Id, PolicyState.Active);
        clock.Advance(TimeSpan.FromMinutes(1));
        await service.RevokeAsync(v3.Id, "officer.ivanova", "Merchant suspended", CancellationToken.None);

        Assert.Equal(9, repo.AuditEvents.Count);

        var expected = new (Guid VersionId, string Actor, string Role, string Action, PolicyState? From, PolicyState? To, string? Reason)[]
        {
            (v1.Id, "merchant.alice", "Merchant", "Created", null, PolicyState.Draft, null),
            (v1.Id, "merchant.alice", "Merchant", "Submitted", PolicyState.Draft, PolicyState.InReview, "Initial submit"),
            (v1.Id, "officer.ivanova", "ComplianceOfficer", "Rejected", PolicyState.InReview, PolicyState.Rejected, "Missing SLA"),
            (v2.Id, "merchant.alice", "Merchant", "Created", null, PolicyState.Draft, null),
            (v2.Id, "merchant.alice", "Merchant", "Withdrawn", PolicyState.Draft, PolicyState.Withdrawn, "Need legal review"),
            (v3.Id, "merchant.alice", "Merchant", "Created", null, PolicyState.Draft, null),
            (v3.Id, "merchant.alice", "Merchant", "Submitted", PolicyState.Draft, PolicyState.InReview, "Final submit"),
            (v3.Id, "officer.ivanova", "ComplianceOfficer", "Approved", PolicyState.InReview, PolicyState.ApprovedIndexing, "Approved v3"),
            (v3.Id, "officer.ivanova", "ComplianceOfficer", "Revoked", PolicyState.Active, PolicyState.Revoked, "Merchant suspended")
        };

        for (var i = 0; i < expected.Length; i++)
        {
            var actual = repo.AuditEvents[i];
            Assert.Equal(v1.PolicyId, actual.PolicyId);
            Assert.Equal(expected[i].VersionId, actual.VersionId);
            Assert.Equal(expected[i].Actor, actual.Actor);
            Assert.Equal(expected[i].Role, actual.ActorRole);
            Assert.Equal(expected[i].Action, actual.Action);
            Assert.Equal(expected[i].From, actual.FromState);
            Assert.Equal(expected[i].To, actual.ToState);
            Assert.Equal(expected[i].Reason, actual.Reason);
            Assert.Equal(BaseTime.AddMinutes(i), actual.CreatedAt);
        }
    }

    [Fact]
    public void DiffService_WhenNoActiveContent_MarksAllCandidateLinesAsAdded()
    {
        var diffService = new PolicyDiffService();

        var lines = diffService.ComputeUnifiedDiff(null, "Line one\nLine two");

        Assert.Equal(
            [
                new DiffLineDto(DiffLineKind.Added, "Line one", null, 1),
                new DiffLineDto(DiffLineKind.Added, "Line two", null, 2)
            ],
            lines);
    }

    [Fact]
    public void DiffService_WhenActiveAndCandidateMatch_MarksAllLinesUnchanged()
    {
        var diffService = new PolicyDiffService();

        var lines = diffService.ComputeUnifiedDiff("Line A\r\nLine B", "Line A\nLine B");

        Assert.Equal(
            [
                new DiffLineDto(DiffLineKind.Unchanged, "Line A", 1, 1),
                new DiffLineDto(DiffLineKind.Unchanged, "Line B", 2, 2)
            ],
            lines);
    }

    [Fact]
    public void DiffService_ComputesRemovedAddedAndUnchangedLinesWithAccurateLineNumbers()
    {
        var diffService = new PolicyDiffService();
        const string active = "# Return Policy\nReturn within 30 days.\nRestocking fee 15%.";
        const string candidate = "# Return Policy\nReturn within 60 days.\nFree return label.\nRestocking fee 15%.";

        var lines = diffService.ComputeUnifiedDiff(active, candidate);

        Assert.Equal(
            [
                new DiffLineDto(DiffLineKind.Unchanged, "# Return Policy", 1, 1),
                new DiffLineDto(DiffLineKind.Removed, "Return within 30 days.", 2, null),
                new DiffLineDto(DiffLineKind.Added, "Return within 60 days.", null, 2),
                new DiffLineDto(DiffLineKind.Added, "Free return label.", null, 3),
                new DiffLineDto(DiffLineKind.Unchanged, "Restocking fee 15%.", 3, 4)
            ],
            lines);
    }

    [Fact]
    public async Task CreateDraftVersion_AfterRejectedOrIndexingFailed_SucceedsWithIncrementedVersion()
    {
        var (service, repo, _) = CreateSut();
        var v1 = await service.CreatePolicyAsync("m_test", PolicyType.Return, "V1", "merchant.alice", CancellationToken.None);
        await service.SubmitForReviewAsync(v1.Id, "merchant.alice", null, CancellationToken.None);
        await service.RejectAsync(v1.Id, "officer.ivanova", "Incomplete", CancellationToken.None);

        var v2 = await service.CreateDraftVersionAsync(v1.PolicyId, "V2", "merchant.alice", CancellationToken.None);
        Assert.Equal(2, v2.VersionNumber);
        repo.ForceSetState(v2.Id, PolicyState.IndexingFailed);

        var v3 = await service.CreateDraftVersionAsync(v1.PolicyId, "V3", "merchant.alice", CancellationToken.None);
        Assert.Equal(3, v3.VersionNumber);
        Assert.Equal(PolicyState.Draft, v3.State);
    }

    [Fact]
    public async Task MissingPolicyOrVersion_ThrowsNotFound()
    {
        var (service, _, _) = CreateSut();
        var missingId = Guid.NewGuid();

        await Assert.ThrowsAsync<NotFoundException>(() =>
            service.CreateDraftVersionAsync(missingId, "Content", "merchant.alice", CancellationToken.None));
        await Assert.ThrowsAsync<NotFoundException>(() =>
            service.UpdateDraftContentAsync(missingId, "Content", "merchant.alice", CancellationToken.None));
        await Assert.ThrowsAsync<NotFoundException>(() =>
            service.SubmitForReviewAsync(missingId, "merchant.alice", null, CancellationToken.None));
        await Assert.ThrowsAsync<NotFoundException>(() =>
            service.WithdrawAsync(missingId, "merchant.alice", null, CancellationToken.None));
        await Assert.ThrowsAsync<NotFoundException>(() =>
            service.ApproveAsync(missingId, "officer.ivanova", null, CancellationToken.None));
        await Assert.ThrowsAsync<NotFoundException>(() =>
            service.RejectAsync(missingId, "officer.ivanova", null, CancellationToken.None));
        await Assert.ThrowsAsync<NotFoundException>(() =>
            service.RevokeAsync(missingId, "officer.ivanova", null, CancellationToken.None));
    }

    [Fact]
    public async Task Approve_WhenVersionIsStillDraft_ThrowsConflictBeforeFourEyesCheck_WithoutAuditRow()
    {
        var (service, repo, _) = CreateSut();
        var v1 = await service.CreatePolicyAsync("m_test", PolicyType.Return, "Draft", "merchant.alice", CancellationToken.None);
        var auditCountBefore = repo.AuditEvents.Count;

        await Assert.ThrowsAsync<ConflictException>(() =>
            service.ApproveAsync(v1.Id, "merchant.alice", null, CancellationToken.None));

        Assert.Equal(auditCountBefore, repo.AuditEvents.Count);
    }

    [Fact]
    public void DiffService_WhenTrailingLinesRemoved_EmitsRemovedLineWithNullNewNumber()
    {
        var diffService = new PolicyDiffService();

        var lines = diffService.ComputeUnifiedDiff("Keep\nDrop", "Keep");

        Assert.Equal(
            [
                new DiffLineDto(DiffLineKind.Unchanged, "Keep", 1, 1),
                new DiffLineDto(DiffLineKind.Removed, "Drop", 2, null)
            ],
            lines);
    }

    [Fact]
    public void DiffService_WhenLinePrepended_PreservesTrailingUnchangedLines()
    {
        var diffService = new PolicyDiffService();

        var lines = diffService.ComputeUnifiedDiff("Line A\nLine B", "Header\nLine A\nLine B");

        Assert.Equal(
            [
                new DiffLineDto(DiffLineKind.Added, "Header", null, 1),
                new DiffLineDto(DiffLineKind.Unchanged, "Line A", 1, 2),
                new DiffLineDto(DiffLineKind.Unchanged, "Line B", 2, 3)
            ],
            lines);
    }

    [Fact]
    public async Task CreateDraftVersion_WhenActiveVersionExists_CreatesNextDraftVersion()
    {
        var (service, repo, _) = CreateSut();
        var v1 = await service.CreatePolicyAsync("m_test", PolicyType.Return, "Active v1", "merchant.alice", CancellationToken.None);
        repo.ForceSetState(v1.Id, PolicyState.Active);

        var v2 = await service.CreateDraftVersionAsync(v1.PolicyId, "Candidate v2", "merchant.alice", CancellationToken.None);

        Assert.Equal(2, v2.VersionNumber);
        Assert.Equal(PolicyState.Draft, v2.State);
        Assert.Equal(PolicyState.Active, repo.GetVersion(v1.Id)!.State);
    }

    [Fact]
    public async Task UpdateDraftContent_WhenContentEmptyOrOver50000Chars_ThrowsValidation()
    {
        var (service, repo, _) = CreateSut();
        var v1 = await service.CreatePolicyAsync("m_test", PolicyType.Return, "Original", "merchant.alice", CancellationToken.None);

        await Assert.ThrowsAsync<ValidationException>(() =>
            service.UpdateDraftContentAsync(v1.Id, "   ", "merchant.alice", CancellationToken.None));
        await Assert.ThrowsAsync<ValidationException>(() =>
            service.UpdateDraftContentAsync(v1.Id, new string('x', 50_001), "merchant.alice", CancellationToken.None));

        Assert.Equal("Original", repo.GetVersion(v1.Id)!.Content);
    }

    [Fact]
    public async Task RejectAndRevoke_OnIllegalStates_ThrowConflictWithoutAppendingAudit()
    {
        var (service, repo, _) = CreateSut();
        var v1 = await service.CreatePolicyAsync("m_test", PolicyType.Return, "Draft content", "merchant.alice", CancellationToken.None);
        var auditCountBefore = repo.AuditEvents.Count;

        await Assert.ThrowsAsync<ConflictException>(() =>
            service.RejectAsync(v1.Id, "officer.ivanova", "Not submitted", CancellationToken.None));
        await Assert.ThrowsAsync<ConflictException>(() =>
            service.RevokeAsync(v1.Id, "officer.ivanova", "Not active", CancellationToken.None));

        Assert.Equal(PolicyState.Draft, repo.GetVersion(v1.Id)!.State);
        Assert.Equal(auditCountBefore, repo.AuditEvents.Count);
    }

    private sealed class FakeClock(DateTimeOffset initial) : IClock
    {
        public DateTimeOffset UtcNow { get; private set; } = initial;

        public void Advance(TimeSpan delta) => UtcNow = UtcNow.Add(delta);
        public void Set(DateTimeOffset utcNow) => UtcNow = utcNow;
    }

    private sealed record StagedOutbox(string EventType, Guid VersionId, string PayloadJson);

    private sealed class FakeGovernanceRepository : IGovernanceRepository
    {
        private readonly Dictionary<Guid, Policy> _policies = [];
        private readonly Dictionary<Guid, PolicyVersion> _versions = [];
        private readonly List<PolicyAuditEvent> _auditEvents = [];
        private readonly List<StagedOutbox> _outbox = [];

        private readonly List<Policy> _pendingPolicies = [];
        private readonly List<PolicyVersion> _pendingVersions = [];
        private readonly List<PolicyAuditEvent> _pendingAuditEvents = [];
        private readonly List<StagedOutbox> _pendingOutbox = [];

        public IReadOnlyList<PolicyAuditEvent> AuditEvents => _auditEvents;
        public IReadOnlyList<StagedOutbox> OutboxMessages => _outbox;

        public Task<bool> PolicyExistsAsync(string merchantId, PolicyType policyType, CancellationToken ct = default)
        {
            var exists = _policies.Values.Any(p =>
                string.Equals(p.MerchantId, merchantId, StringComparison.Ordinal) &&
                p.PolicyType == policyType);
            return Task.FromResult(exists);
        }

        public Task<Policy?> GetPolicyWithVersionsAsync(Guid policyId, CancellationToken ct = default)
        {
            _policies.TryGetValue(policyId, out var policy);
            return Task.FromResult(policy);
        }

        public Task<PolicyVersion?> GetVersionByIdAsync(Guid versionId, CancellationToken ct = default)
        {
            _versions.TryGetValue(versionId, out var version);
            return Task.FromResult(version);
        }

        public Task AddPolicyAsync(Policy policy, CancellationToken ct = default)
        {
            _pendingPolicies.Add(policy);
            return Task.CompletedTask;
        }

        public Task AddVersionAsync(PolicyVersion version, CancellationToken ct = default)
        {
            _pendingVersions.Add(version);
            return Task.CompletedTask;
        }

        public Task AddAuditEventAsync(PolicyAuditEvent auditEvent, CancellationToken ct = default)
        {
            _pendingAuditEvents.Add(auditEvent);
            return Task.CompletedTask;
        }

        public Task EnqueueOutboxEventAsync(string eventType, Guid versionId, string payloadJson, CancellationToken ct = default)
        {
            _pendingOutbox.Add(new StagedOutbox(eventType, versionId, payloadJson));
            return Task.CompletedTask;
        }

        public Task SaveChangesAsync(CancellationToken ct = default)
        {
            foreach (var policy in _pendingPolicies)
            {
                _policies[policy.Id] = policy;
            }
            _pendingPolicies.Clear();

            foreach (var version in _pendingVersions)
            {
                _versions[version.Id] = version;
                if (_policies.TryGetValue(version.PolicyId, out var policy) && !policy.Versions.Contains(version))
                {
                    policy.Versions.Add(version);
                }
            }
            _pendingVersions.Clear();

            foreach (var audit in _pendingAuditEvents)
            {
                _auditEvents.Add(audit);
                if (audit.PolicyId.HasValue && _policies.TryGetValue(audit.PolicyId.Value, out var policy))
                {
                    policy.AuditEvents.Add(audit);
                }
            }
            _pendingAuditEvents.Clear();

            _outbox.AddRange(_pendingOutbox);
            _pendingOutbox.Clear();

            return Task.CompletedTask;
        }

        public void ForceSetState(Guid versionId, PolicyState state)
        {
            _versions[versionId].State = state;
        }

        public PolicyVersion? GetVersion(Guid versionId)
        {
            _versions.TryGetValue(versionId, out var v);
            return v;
        }
    }
}
