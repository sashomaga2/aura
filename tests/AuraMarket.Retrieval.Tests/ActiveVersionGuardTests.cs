using AuraMarket.Contracts;
using AuraMarket.Retrieval.Abstractions;
using AuraMarket.Retrieval.Guards;
using AuraMarket.Retrieval.Models;
using AuraMarket.Retrieval.Providers;
using AuraMarket.Retrieval.Services;
using AuraMarket.Retrieval.Verification;

namespace AuraMarket.Retrieval.Tests;

public sealed class ActiveVersionGuardTests
{
    private static readonly DateTimeOffset ApprovedAt = new(2026, 12, 10, 14, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset SnapshotAt = new(2026, 12, 11, 9, 15, 0, TimeSpan.Zero);

    [Fact]
    public async Task FilterActiveAsync_DropsNonActiveChunks_PreservesOrderOfActiveChunks()
    {
        var activeV1 = Guid.NewGuid();
        var revokedV2 = Guid.NewGuid();
        var supersededV3 = Guid.NewGuid();
        var activeV4 = Guid.NewGuid();

        var chunk1 = MakeChunk(activeV1, "Unopened electronics may be returned within 30 days.", 1);
        var chunk2 = MakeChunk(revokedV2, "Revoked return exception.", 1);
        var chunk3 = MakeChunk(supersededV3, "Superseded 15-day rule.", 1);
        var chunk4 = MakeChunk(activeV4, "Hardware carries a 1-year warranty.", 2);

        var repo = new StubRetrievalRepository([activeV1, activeV4]);
        var guard = new ActiveVersionGuard(repo);

        var guarded = await guard.FilterActiveAsync([chunk1, chunk2, chunk3, chunk4], CancellationToken.None);

        Assert.Equal(1, repo.GetActiveCalls);
        Assert.Equal(2, guarded.Count);
        Assert.Equal(chunk1.ChunkId, guarded[0].ChunkId);
        Assert.Equal(chunk4.ChunkId, guarded[1].ChunkId);
    }

    [Fact]
    public async Task FilterActiveAsync_WhenCandidatesEmpty_ReturnsEmptyWithoutQueryingRepository()
    {
        var repo = new StubRetrievalRepository([]);
        var guard = new ActiveVersionGuard(repo);

        var guarded = await guard.FilterActiveAsync([], CancellationToken.None);

        Assert.Empty(guarded);
        Assert.Equal(0, repo.GetActiveCalls);
    }

    [Fact]
    public async Task EmptyGuardedChunks_ReturnsNoApprovedPolicyFound_WithoutCallingChatProvider()
    {
        var revokedVersionId = Guid.NewGuid();
        var candidate = MakeChunk(revokedVersionId, "Revoked policy chunk that must never reach LLM.", 1);

        var repo = new StubRetrievalRepository([]); // none active
        var guard = new ActiveVersionGuard(repo);
        var guarded = await guard.FilterActiveAsync([candidate], CancellationToken.None);

        var spyChatProvider = new SpyChatProvider();
        var composer = new AnswerComposer(
            spyChatProvider,
            new CitationVerifier(),
            new DeterministicPassThroughFakeJudge());

        var response = await composer.ComposeAsync(
            "What is the return window?",
            guarded,
            SnapshotAt,
            CancellationToken.None);

        Assert.Empty(guarded);
        Assert.Equal(0, spyChatProvider.Calls);
        Assert.Equal(ProblemDetailsConstants.NoApprovedPolicyAnswer, response.Answer);
        Assert.Empty(response.Citations);
        Assert.Equal(SnapshotAt, response.RetrievalSnapshotAt);
    }

    private static RetrievedChunk MakeChunk(Guid versionId, string content, int chunkNo) =>
        new(
            ChunkId: Guid.NewGuid(),
            DocumentId: Guid.NewGuid(),
            MerchantId: "m_techzone",
            PolicyType: PolicyType.Return,
            VersionId: versionId,
            VersionNumber: 1,
            ApprovedAt: ApprovedAt,
            ApprovedBy: "officer.ivanova",
            ChunkNo: chunkNo,
            Content: content,
            Score: 0.9);

    private sealed class StubRetrievalRepository(IEnumerable<Guid> activeVersionIds) : IRetrievalRepository
    {
        private readonly HashSet<Guid> _active = [.. activeVersionIds];
        public int GetActiveCalls { get; private set; }

        public Task<IReadOnlySet<Guid>> GetActiveVersionIdsAsync(
            IEnumerable<Guid> versionIds,
            CancellationToken ct = default)
        {
            GetActiveCalls++;
            IReadOnlySet<Guid> matching = versionIds.Where(id => _active.Contains(id)).ToHashSet();
            return Task.FromResult(matching);
        }

        public Task<IReadOnlyList<RetrievedChunk>> SearchActiveChunksAsync(
            float[] queryVector,
            string? rawQuery,
            string? merchantId,
            int topK,
            CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RetrievedChunk>>([]);

        public Task<IReadOnlyList<string>> GetActiveMerchantsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }

    private sealed class SpyChatProvider : IChatProvider
    {
        public int Calls { get; private set; }

        public Task<ChatDraft> GenerateDraftAsync(
            string question,
            IReadOnlyList<RetrievedChunk> guardedChunks,
            CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(new ChatDraft("Should never be called [1].", [new DraftCitation(1, "x")]));
        }
    }
}
