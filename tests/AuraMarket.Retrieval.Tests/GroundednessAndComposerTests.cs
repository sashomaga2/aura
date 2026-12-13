using System.Net;
using System.Text;
using System.Text.Json;
using AuraMarket.Contracts;
using AuraMarket.Infrastructure.Providers;
using AuraMarket.Retrieval.Abstractions;
using AuraMarket.Retrieval.Models;
using AuraMarket.Retrieval.Providers;
using AuraMarket.Retrieval.Services;
using AuraMarket.Retrieval.Verification;

namespace AuraMarket.Retrieval.Tests;

public sealed class GroundednessAndComposerTests
{
    private static readonly DateTimeOffset ApprovedAt = new(2026, 12, 10, 14, 3, 22, TimeSpan.Zero);
    private static readonly DateTimeOffset SnapshotAt = new(2026, 12, 11, 9, 15, 0, TimeSpan.Zero);

    [Fact]
    public async Task T9c_ChunkSays30Days_LlmAnswers60Days_DroppedAndFailsClosed_60DaysNeverAppears()
    {
        var chunk1 = MakeChunk("Unopened electronics may be returned within 30 days of delivery.", 1);
        var draft = new ChatDraft(
            "Returns accepted within 60 days [1].",
            [new DraftCitation(1, "Unopened electronics may be returned within 30 days of delivery.")]);

        var composer = new AnswerComposer(
            new ScriptedChatProvider(draft),
            new CitationVerifier(),
            new DeterministicPassThroughFakeJudge());

        var response = await composer.ComposeAsync("Return window?", [chunk1], SnapshotAt, CancellationToken.None);

        Assert.Equal(ProblemDetailsConstants.NoApprovedPolicyAnswer, response.Answer);
        Assert.DoesNotContain("60 days", response.Answer, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(response.Citations);
    }

    [Fact]
    public async Task T9d_ScriptedJudgeMarksSentence2NotEntailed_ReturnsOnlySentence1()
    {
        var chunk1 = MakeChunk("Unopened electronics may be returned within 30 days of delivery.", 1);
        var chunk2 = MakeChunk("Opened electronics returned within 14 days incur a 15% restocking fee.", 2);

        var draft = new ChatDraft(
            "Unopened electronics may be returned within 30 days [1]. Opened electronics always receive a full refund with zero fee [2].",
            [
                new DraftCitation(1, "Unopened electronics may be returned within 30 days"),
                new DraftCitation(2, "Opened electronics returned within 14 days")
            ]);

        var scriptedJudge = new DeterministicPassThroughFakeJudge((sentence, _) =>
            !sentence.Contains("zero fee", StringComparison.OrdinalIgnoreCase));

        var composer = new AnswerComposer(
            new ScriptedChatProvider(draft),
            new CitationVerifier(),
            scriptedJudge);

        var response = await composer.ComposeAsync("Return policy?", [chunk1, chunk2], SnapshotAt, CancellationToken.None);

        Assert.Equal("Unopened electronics may be returned within 30 days [1].", response.Answer);
        var citation = Assert.Single(response.Citations);
        Assert.Equal(1, citation.Ref);
        Assert.Equal(chunk1.DocumentId, citation.DocumentId);
    }

    [Theory]
    [InlineData("Returns accepted within 30 days [1].", "Returns accepted within 300 days of delivery.", false)]
    [InlineData("Returns accepted within 30 days [1].", "Returns accepted within 130 days of delivery.", false)]
    [InlineData("Returns accepted within 30 days [1].", "Returns accepted within 30.5 days of delivery.", false)]
    [InlineData("Returns accepted within 30 days [1].", "Returns accepted within 30 months of delivery.", false)]
    [InlineData("Fee is $50 [1].", "Fee is $500 for freight returns.", false)]
    [InlineData("Fee is $50 [1].", "Restocking fee is 50% of item price.", false)]
    [InlineData("Restocking fee is 15% [1].", "Restocking fee is 150% of item price.", false)]
    [InlineData("Returns accepted within 30 days [1].", "30-day return window for unopened electronics.", true)]
    [InlineData("14-day return window applies [1].", "Items may be returned within 14 days.", true)]
    [InlineData("Restocking fee is 15% [1].", "Opened electronics incur a 15% restocking fee.", true)]
    [InlineData("Fee is $50 [1].", "Returns include a $50 handling fee.", true)]
    [InlineData("Use code RMA-402 [1].", "Use code RMA-402 on warehouse return labels.", true)]
    [InlineData("Use code RMA-402 [1].", "Use code RMA-4020 on warehouse return labels.", false)]
    public void RF1_ChunkSays300Days_SentenceSays30Days_FailsWordBoundaryNumberCheck(
        string sentence,
        string chunkText,
        bool expected)
    {
        var actual = NumberDurationVerifier.AllNumbersAppearInChunks(sentence, [chunkText]);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task ExtractiveMockChatProvider_ComposesGroundedDraftWithVerbatimExcerpts_ThatPassComposer()
    {
        var chunk1 = MakeChunk(
            "# TechZone Standard Return Policy\n\nUnopened electronics may be returned within 30 days of delivery with original packaging and receipt.",
            1);
        var chunk2 = MakeChunk(
            "Opened electronics returned within 14 days incur a 15% restocking fee unless defective. Use code RMA-402 on standard warehouse return labels.",
            2);

        var chat = new ExtractiveMockChatProvider();
        var composer = new AnswerComposer(
            chat,
            new CitationVerifier(),
            new DeterministicPassThroughFakeJudge());

        var response = await composer.ComposeAsync(
            "What is the return window and RMA code?",
            [chunk1, chunk2],
            SnapshotAt,
            CancellationToken.None);

        Assert.NotEqual(ProblemDetailsConstants.NoApprovedPolicyAnswer, response.Answer);
        Assert.Contains("30 days", response.Answer);
        Assert.True(response.Citations.Count >= 1);
        Assert.All(response.Citations, c =>
        {
            Assert.False(string.IsNullOrWhiteSpace(c.Excerpt));
            Assert.Equal(ApprovedAt, c.ApprovedAt);
            Assert.Equal("officer.ivanova", c.ApprovedBy);
        });
    }

    [Fact]
    public async Task OpenAiCompatibleChatProvider_ParsesValidJson_AndFailsClosedOnInvalidJson()
    {
        string? capturedAuth = null;
        string? capturedPath = null;

        var goodHandler = new StubHttpMessageHandler(req =>
        {
            capturedAuth = req.Headers.Authorization?.ToString();
            capturedPath = req.RequestUri?.AbsolutePath;
            const string completionJson = """
                {
                  "choices": [
                    {
                      "message": {
                        "content": "```json\n{\"answer\": \"Unopened electronics may be returned within 30 days [1].\", \"citations\": [{\"ref\": 1, \"excerpt\": \"Unopened electronics may be returned within 30 days\"}]}\n```"
                      }
                    }
                  ]
                }
                """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(completionJson, Encoding.UTF8, "application/json")
            };
        });

        using var goodClient = new HttpClient(goodHandler);
        var provider = new OpenAiCompatibleChatProvider(
            goodClient,
            new OpenAiCompatibleChatOptions
            {
                Endpoint = "http://localhost:11434",
                ApiKey = "test-api-key",
                Model = "llama3.2"
            });

        var chunk = MakeChunk("Unopened electronics may be returned within 30 days.", 1);
        var draft = await provider.GenerateDraftAsync("Return window?", [chunk], CancellationToken.None);

        Assert.Equal("Bearer test-api-key", capturedAuth);
        Assert.Equal("/v1/chat/completions", capturedPath);
        Assert.Equal("Unopened electronics may be returned within 30 days [1].", draft.Answer);
        var citation = Assert.Single(draft.Citations);
        Assert.Equal(1, citation.Ref);
        Assert.Equal("Unopened electronics may be returned within 30 days", citation.Excerpt);

        // Invalid JSON inside choice content -> fails closed to empty draft without throwing
        var badHandler = new StubHttpMessageHandler(_ =>
        {
            const string badCompletionJson = """
                {
                  "choices": [
                    {
                      "message": {
                        "content": "Sure! Here is the policy: not valid json at all."
                      }
                    }
                  ]
                }
                """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(badCompletionJson, Encoding.UTF8, "application/json")
            };
        });

        using var badClient = new HttpClient(badHandler);
        var badProvider = new OpenAiCompatibleChatProvider(
            badClient,
            new OpenAiCompatibleChatOptions
            {
                Endpoint = "http://localhost:11434/v1",
                Model = "llama3.2"
            });

        var emptyDraft = await badProvider.GenerateDraftAsync("Return window?", [chunk], CancellationToken.None);
        Assert.Equal(string.Empty, emptyDraft.Answer);
        Assert.Empty(emptyDraft.Citations);
    }

    [Fact]
    public async Task AnswerComposer_WithAlwaysTrueSpyJudge_DropsMismatchedNumbers_WithZeroJudgeCalls()
    {
        var thirtyDaysChunk = MakeChunk("Unopened electronics may be returned within 30 days of delivery.", 1);
        var sixtyDaysDraft = new ChatDraft(
            "Returns take 60 days [1].",
            [new DraftCitation(1, "Unopened electronics may be returned within 30 days of delivery.")]);

        var spyJudge60 = new AlwaysTrueSpyJudge();
        var composer60 = new AnswerComposer(
            new ScriptedChatProvider(sixtyDaysDraft),
            new CitationVerifier(),
            spyJudge60);

        var response60 = await composer60.ComposeAsync("Return window?", [thirtyDaysChunk], SnapshotAt, CancellationToken.None);

        Assert.Equal(ProblemDetailsConstants.NoApprovedPolicyAnswer, response60.Answer);
        Assert.Empty(response60.Citations);
        Assert.Equal(0, spyJudge60.CallCount);

        var threeHundredDaysChunk = MakeChunk("Returns accepted within 300 days of delivery.", 1);
        var thirtyDaysDraft = new ChatDraft(
            "Returns accepted within 30 days [1].",
            [new DraftCitation(1, "Returns accepted within 300 days of delivery.")]);

        var spyJudge300 = new AlwaysTrueSpyJudge();
        var composer300 = new AnswerComposer(
            new ScriptedChatProvider(thirtyDaysDraft),
            new CitationVerifier(),
            spyJudge300);

        var response300 = await composer300.ComposeAsync("Return window?", [threeHundredDaysChunk], SnapshotAt, CancellationToken.None);

        Assert.Equal(ProblemDetailsConstants.NoApprovedPolicyAnswer, response300.Answer);
        Assert.Empty(response300.Citations);
        Assert.Equal(0, spyJudge300.CallCount);
    }

    [Fact]
    public async Task DeterministicPassThroughFakeJudge_EvaluatesScriptOnly_WithoutDuplicatingNumberVerification()
    {
        var passThrough = new DeterministicPassThroughFakeJudge();

        Assert.True(await passThrough.IsEntailedAsync(
            "Returns take 60 days [1].",
            ["Unopened electronics may be returned within 30 days."],
            CancellationToken.None));

        Assert.False(await passThrough.IsEntailedAsync(
            "   ",
            ["Unopened electronics may be returned within 30 days."],
            CancellationToken.None));

        Assert.False(await passThrough.IsEntailedAsync(
            "Returns accepted within 30 days [1].",
            [],
            CancellationToken.None));

        var scripted = new DeterministicPassThroughFakeJudge((sentence, _) =>
            sentence.Contains("30 days", StringComparison.Ordinal));
        Assert.False(await scripted.IsEntailedAsync(
            "Returns take 60 days [1].",
            ["Unopened electronics may be returned within 30 days."],
            CancellationToken.None));
    }

    [Fact]
    public async Task LlmGroundednessJudge_RequiresExplicitYes_WithoutDuplicatingNumberVerification()
    {
        var httpCalls = 0;
        var currentAnswer = "YES";
        string? capturedBody = null;

        var handler = new StubHttpMessageHandler(req =>
        {
            httpCalls++;
            capturedBody = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            var json = JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new { message = new { content = currentAnswer } }
                }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        using var client = new HttpClient(handler);
        var judge = new LlmGroundednessJudge(
            client,
            new LlmGroundednessJudgeOptions
            {
                Endpoint = "http://localhost:11434",
                Model = "llama3.2"
            });

        // Empty sentence / empty chunks fast-fail without HTTP
        Assert.False(await judge.IsEntailedAsync("   ", ["Unopened electronics."], CancellationToken.None));
        Assert.False(await judge.IsEntailedAsync("Valid sentence.", [], CancellationToken.None));
        Assert.Equal(0, httpCalls);

        // Judge handles LLM entailment only; number/duration enforcement lives in AnswerComposer
        currentAnswer = "YES";
        var entailed = await judge.IsEntailedAsync(
            "Returns accepted within 60 days [1].",
            ["Unopened electronics may be returned within 30 days."],
            CancellationToken.None);
        Assert.True(entailed);
        Assert.Equal(1, httpCalls);
        using (var doc = JsonDocument.Parse(capturedBody!))
        {
            Assert.Equal(0.0, doc.RootElement.GetProperty("temperature").GetDouble());
        }

        // Anything other than YES -> false
        currentAnswer = "NO";
        Assert.False(await judge.IsEntailedAsync(
            "Unopened electronics may be returned within 30 days [1].",
            ["Unopened electronics may be returned within 30 days."],
            CancellationToken.None));

        currentAnswer = "Maybe, depends on condition";
        Assert.False(await judge.IsEntailedAsync(
            "Unopened electronics may be returned within 30 days [1].",
            ["Unopened electronics may be returned within 30 days."],
            CancellationToken.None));
    }

    [Fact]
    public async Task AnswerComposer_WithLlmGroundednessJudge_FastFailsOnNumberMismatchWithoutHttp()
    {
        var httpCalls = 0;
        var handler = new StubHttpMessageHandler(_ =>
        {
            httpCalls++;
            const string json = """{"choices":[{"message":{"content":"YES"}}]}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        using var client = new HttpClient(handler);
        var judge = new LlmGroundednessJudge(
            client,
            new LlmGroundednessJudgeOptions
            {
                Endpoint = "http://localhost:11434",
                Model = "llama3.2"
            });

        var chunk = MakeChunk("Unopened electronics may be returned within 30 days.", 1);
        var mismatchedDraft = new ChatDraft(
            "Returns accepted within 60 days [1].",
            [new DraftCitation(1, "Unopened electronics may be returned within 30 days.")]);

        var composer = new AnswerComposer(
            new ScriptedChatProvider(mismatchedDraft),
            new CitationVerifier(),
            judge);

        var response = await composer.ComposeAsync("Return window?", [chunk], SnapshotAt, CancellationToken.None);

        Assert.Equal(ProblemDetailsConstants.NoApprovedPolicyAnswer, response.Answer);
        Assert.Empty(response.Citations);
        Assert.Equal(0, httpCalls);
    }

    [Fact]
    public async Task LlmGroundednessJudge_StripsCitationMarkersFromSentencePrompt_WithoutBreakingWhitespace()
    {
        string? capturedUserPrompt = null;
        var handler = new StubHttpMessageHandler(req =>
        {
            var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            using var doc = JsonDocument.Parse(body);
            capturedUserPrompt = doc.RootElement.GetProperty("messages")[1].GetProperty("content").GetString();

            var json = JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new { message = new { content = "YES" } }
                }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        using var client = new HttpClient(handler);
        var judge = new LlmGroundednessJudge(
            client,
            new LlmGroundednessJudgeOptions
            {
                Endpoint = "http://localhost:11434",
                Model = "llama3.2"
            });

        var entailed = await judge.IsEntailedAsync(
            "Opened electronics [2] returned within 14 days [3] incur a 15% restocking fee [2][3].",
            ["Opened electronics returned within 14 days incur a 15% restocking fee."],
            CancellationToken.None);

        Assert.True(entailed);
        Assert.NotNull(capturedUserPrompt);
        var normalizedPrompt = capturedUserPrompt.Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Contains("[1] Opened electronics returned within 14 days incur a 15% restocking fee.", normalizedPrompt);
        Assert.Contains("Sentence: Opened electronics returned within 14 days incur a 15% restocking fee.", normalizedPrompt);
        Assert.DoesNotContain("[2]", normalizedPrompt);
        Assert.DoesNotContain("[3]", normalizedPrompt);
        Assert.DoesNotContain("  ", normalizedPrompt);
        Assert.DoesNotContain(" .", normalizedPrompt);
    }

    [Fact]
    public async Task AnswerComposer_WithLlmGroundednessJudge_OnRef2_StripsMarkerFromJudgePrompt()
    {
        var chunk1 = MakeChunk("Unopened electronics may be returned within 30 days of delivery.", 1);
        var chunk2 = MakeChunk("Opened electronics returned within 14 days incur a 15% restocking fee.", 2);

        var draft = new ChatDraft(
            "Opened electronics returned within 14 days incur a 15% restocking fee [2].",
            [new DraftCitation(2, "Opened electronics returned within 14 days incur a 15% restocking fee.")]);

        string? capturedUserPrompt = null;
        var handler = new StubHttpMessageHandler(req =>
        {
            var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            using var doc = JsonDocument.Parse(body);
            capturedUserPrompt = doc.RootElement.GetProperty("messages")[1].GetProperty("content").GetString();

            var normalized = capturedUserPrompt!.Replace("\r\n", "\n", StringComparison.Ordinal);
            var strictVerdict = normalized.Contains(
                "Sentence: Opened electronics returned within 14 days incur a 15% restocking fee.\n",
                StringComparison.Ordinal) && !normalized.Contains("[2]", StringComparison.Ordinal)
                ? "YES"
                : "NO";

            var json = JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new { message = new { content = strictVerdict } }
                }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        using var client = new HttpClient(handler);
        var judge = new LlmGroundednessJudge(
            client,
            new LlmGroundednessJudgeOptions
            {
                Endpoint = "http://localhost:11434",
                Model = "llama3.2"
            });

        var composer = new AnswerComposer(
            new ScriptedChatProvider(draft),
            new CitationVerifier(),
            judge);

        var response = await composer.ComposeAsync("Restocking fee?", [chunk1, chunk2], SnapshotAt, CancellationToken.None);

        Assert.Equal("Opened electronics returned within 14 days incur a 15% restocking fee [2].", response.Answer);
        var citation = Assert.Single(response.Citations);
        Assert.Equal(2, citation.Ref);
        Assert.NotNull(capturedUserPrompt);
        Assert.DoesNotContain("[2]", capturedUserPrompt);
    }

    [Theory]
    [InlineData("http")]
    [InlineData("timeout")]
    [InlineData("task_canceled_timeout")]
    [InlineData("invalid_op")]
    [InlineData("json")]
    public async Task AnswerComposer_ExternalProviderOutages_FailClosed(string failureKind)
    {
        var chunk = MakeChunk("Unopened electronics may be returned within 30 days.", 1);
        var validDraft = new ChatDraft(
            "Unopened electronics may be returned within 30 days [1].",
            [new DraftCitation(1, "Unopened electronics may be returned within 30 days.")]);

        var outageChatComposer = new AnswerComposer(
            new ThrowingChatProvider(() => CreateOutageException(failureKind)),
            new CitationVerifier(),
            new AlwaysTrueSpyJudge());

        var chatResponse = await outageChatComposer.ComposeAsync("Return window?", [chunk], SnapshotAt, CancellationToken.None);
        Assert.Equal(ProblemDetailsConstants.NoApprovedPolicyAnswer, chatResponse.Answer);
        Assert.Empty(chatResponse.Citations);
        Assert.Equal(SnapshotAt, chatResponse.RetrievalSnapshotAt);

        var outageJudgeComposer = new AnswerComposer(
            new ScriptedChatProvider(validDraft),
            new CitationVerifier(),
            new ThrowingJudge(() => CreateOutageException(failureKind)));

        var judgeResponse = await outageJudgeComposer.ComposeAsync("Return window?", [chunk], SnapshotAt, CancellationToken.None);
        Assert.Equal(ProblemDetailsConstants.NoApprovedPolicyAnswer, judgeResponse.Answer);
        Assert.Empty(judgeResponse.Citations);
        Assert.Equal(SnapshotAt, judgeResponse.RetrievalSnapshotAt);
    }

    [Fact]
    public async Task AnswerComposer_CallerCancellation_PropagatesOperationCanceledException()
    {
        var chunk = MakeChunk("Unopened electronics may be returned within 30 days.", 1);
        var validDraft = new ChatDraft(
            "Unopened electronics may be returned within 30 days [1].",
            [new DraftCitation(1, "Unopened electronics may be returned within 30 days.")]);

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var chatCancelingComposer = new AnswerComposer(
            new ThrowingChatProvider(() => new OperationCanceledException(cts.Token)),
            new CitationVerifier(),
            new AlwaysTrueSpyJudge());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            chatCancelingComposer.ComposeAsync("Return window?", [chunk], SnapshotAt, cts.Token));

        var judgeCancelingComposer = new AnswerComposer(
            new ScriptedChatProvider(validDraft),
            new CitationVerifier(),
            new ThrowingJudge(() => new TaskCanceledException("Canceled by caller", null, cts.Token)));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            judgeCancelingComposer.ComposeAsync("Return window?", [chunk], SnapshotAt, cts.Token));
    }

    private static Exception CreateOutageException(string kind) =>
        kind switch
        {
            "http" => new HttpRequestException("Upstream provider unavailable"),
            "timeout" => new TimeoutException("Provider timed out"),
            "task_canceled_timeout" => new TaskCanceledException("HttpClient internal timeout"),
            "invalid_op" => new InvalidOperationException("Malformed provider response"),
            "json" => new JsonException("Malformed provider JSON"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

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
            Score: 0.9);

    private sealed class ScriptedChatProvider(ChatDraft draft) : IChatProvider
    {
        public Task<ChatDraft> GenerateDraftAsync(
            string question,
            IReadOnlyList<RetrievedChunk> guardedChunks,
            CancellationToken ct = default) =>
            Task.FromResult(draft);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class AlwaysTrueSpyJudge : IGroundednessJudge
    {
        public int CallCount { get; private set; }

        public Task<bool> IsEntailedAsync(
            string sentence,
            IReadOnlyList<string> citedChunkTexts,
            CancellationToken ct = default)
        {
            CallCount++;
            return Task.FromResult(true);
        }
    }

    private sealed class ThrowingChatProvider(Func<Exception> exceptionFactory) : IChatProvider
    {
        public Task<ChatDraft> GenerateDraftAsync(
            string question,
            IReadOnlyList<RetrievedChunk> guardedChunks,
            CancellationToken ct = default) =>
            Task.FromException<ChatDraft>(exceptionFactory());
    }

    private sealed class ThrowingJudge(Func<Exception> exceptionFactory) : IGroundednessJudge
    {
        public Task<bool> IsEntailedAsync(
            string sentence,
            IReadOnlyList<string> citedChunkTexts,
            CancellationToken ct = default) =>
            Task.FromException<bool>(exceptionFactory());
    }
}
