using AuraMarket.Contracts;
using AuraMarket.Retrieval.Abstractions;
using AuraMarket.Retrieval.Models;
using AuraMarket.Retrieval.Providers;
using AuraMarket.Retrieval.Services;
using AuraMarket.Retrieval.Verification;

namespace AuraMarket.Retrieval.Tests;

public sealed class CitationVerifierTests
{
    private static readonly DateTimeOffset ApprovedAt = new(2026, 12, 10, 14, 3, 22, TimeSpan.Zero);
    private static readonly DateTimeOffset SnapshotAt = new(2026, 12, 11, 9, 15, 0, TimeSpan.Zero);

    [Fact]
    public async Task T9_UnknownCitationRef7_IsStripped_AndFailsClosedWhenNoneRemain()
    {
        var chunk1 = MakeChunk("Unopened electronics may be returned within 30 days.", 1);
        var draft = new ChatDraft(
            "Unopened electronics may be returned within 30 days [7].",
            [new DraftCitation(7, "Unopened electronics may be returned within 30 days.")]);

        var verifier = new CitationVerifier();
        var verified = verifier.VerifyAndFilter(draft, [chunk1]);

        Assert.Empty(verified.Citations);
        Assert.Empty(verified.Sentences);

        var composer = new AnswerComposer(
            new ScriptedChatProvider(draft),
            verifier,
            new DeterministicPassThroughFakeJudge());

        var response = await composer.ComposeAsync("Return window?", [chunk1], SnapshotAt, CancellationToken.None);

        Assert.Equal(ProblemDetailsConstants.NoApprovedPolicyAnswer, response.Answer);
        Assert.Empty(response.Citations);
        Assert.Equal(SnapshotAt, response.RetrievalSnapshotAt);
    }

    [Fact]
    public async Task T9a_HallucinatedExcerptNotInChunk_IsStripped_AndFailsClosed()
    {
        var chunk1 = MakeChunk("Unopened electronics may be returned within 30 days of delivery.", 1);
        var draft = new ChatDraft(
            "Returns are accepted within 30 days with free lifetime concierge support [1].",
            [new DraftCitation(1, "free lifetime concierge support")]);

        var verifier = new CitationVerifier();
        var verified = verifier.VerifyAndFilter(draft, [chunk1]);

        Assert.Empty(verified.Citations);
        Assert.Empty(verified.Sentences);

        var composer = new AnswerComposer(
            new ScriptedChatProvider(draft),
            verifier,
            new DeterministicPassThroughFakeJudge());

        var response = await composer.ComposeAsync("Return concierge?", [chunk1], SnapshotAt, CancellationToken.None);

        Assert.Equal(ProblemDetailsConstants.NoApprovedPolicyAnswer, response.Answer);
        Assert.Empty(response.Citations);
    }

    [Fact]
    public async Task T9b_TwoSentencesOneCitedOneUncited_ReturnsOnlyCitedSentence()
    {
        var chunk1 = MakeChunk("Unopened electronics may be returned within 30 days of delivery.", 1);
        var chunk2 = MakeChunk("Opened electronics returned within 14 days incur a 15% restocking fee.", 2);

        // Sentence 2 has no citation marker in text, even though Citations contains Ref=2 -> Ref=2 must be pruned as an orphan.
        var draft = new ChatDraft(
            "Unopened electronics may be returned within 30 days [1]. Please also feel free to contact support anytime.",
            [
                new DraftCitation(1, "Unopened electronics may be returned within 30 days"),
                new DraftCitation(2, "Opened electronics returned within 14 days")
            ]);

        var composer = new AnswerComposer(
            new ScriptedChatProvider(draft),
            new CitationVerifier(),
            new DeterministicPassThroughFakeJudge());

        var response = await composer.ComposeAsync("Return window?", [chunk1, chunk2], SnapshotAt, CancellationToken.None);

        Assert.Equal("Unopened electronics may be returned within 30 days [1].", response.Answer);
        var singleCitation = Assert.Single(response.Citations);
        Assert.Equal(1, singleCitation.Ref);
        Assert.Equal(chunk1.DocumentId, singleCitation.DocumentId);
        Assert.Equal(chunk1.VersionId, singleCitation.VersionId);
        Assert.Equal(chunk1.ApprovedAt, singleCitation.ApprovedAt);
        Assert.Equal(chunk1.ApprovedBy, singleCitation.ApprovedBy);
    }

    [Fact]
    public void RF1_ExcerptWithExtraNewlinesAndSpaces_MatchesNormalizedChunk()
    {
        var chunk1 = MakeChunk(
            "# TechZone Return Policy\r\n\r\nUnopened   electronics\tmay be\nreturned   within 30 days of delivery.",
            1);
        var draft = new ChatDraft(
            "Unopened electronics may be returned within 30 days [1].",
            [new DraftCitation(1, "unopened electronics\n  may be   returned within 30 days")]);

        var verifier = new CitationVerifier();
        var verified = verifier.VerifyAndFilter(draft, [chunk1]);

        var verifiedCitation = Assert.Single(verified.Citations);
        Assert.Equal(1, verifiedCitation.Ref);
        var sentence = Assert.Single(verified.Sentences);
        Assert.Equal([1], sentence.CitationRefs);
    }

    [Fact]
    public void CitationVerifier_DoesNotSplitOnDecimalsAbbreviationsOrListNumbers_AndStripsInvalidRefFromMixedSentence()
    {
        var chunk1 = MakeChunk(
            "Orders (e.g. laptops) cost $50.00 for priority shipping or 30.5% discount applies.",
            1);
        var draft = new ChatDraft(
            "1. Orders (e.g. laptops) cost $50.00 or 30.5% discount applies [1] [7]. Uncited trailing sentence.",
            [
                new DraftCitation(1, "Orders (e.g. laptops) cost $50.00"),
                new DraftCitation(7, "Made up ref")
            ]);

        var verifier = new CitationVerifier();
        var verified = verifier.VerifyAndFilter(draft, [chunk1]);

        var sentence = Assert.Single(verified.Sentences);
        Assert.Equal("1. Orders (e.g. laptops) cost $50.00 or 30.5% discount applies [1].", sentence.Text);
        Assert.Equal([1], sentence.CitationRefs);
        Assert.Single(verified.Citations);
    }

    private static RetrievedChunk MakeChunk(string content, int chunkNo) =>
        new(
            ChunkId: Guid.NewGuid(),
            DocumentId: Guid.NewGuid(),
            MerchantId: "m_techzone",
            PolicyType: PolicyType.Return,
            VersionId: Guid.NewGuid(),
            VersionNumber: 4,
            ApprovedAt: ApprovedAt,
            ApprovedBy: "officer.ivanova",
            ChunkNo: chunkNo,
            Content: content,
            Score: 0.92);

    private sealed class ScriptedChatProvider(ChatDraft draft) : IChatProvider
    {
        public Task<ChatDraft> GenerateDraftAsync(
            string question,
            IReadOnlyList<RetrievedChunk> guardedChunks,
            CancellationToken ct = default) =>
            Task.FromResult(draft);
    }
}
