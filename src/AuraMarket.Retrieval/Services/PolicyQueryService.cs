using AuraMarket.Contracts;
using AuraMarket.Retrieval.Abstractions;
using AuraMarket.Retrieval.Exceptions;
using AuraMarket.Retrieval.Guards;
using AuraMarket.Retrieval.Models;

namespace AuraMarket.Retrieval.Services;

/// <summary>
/// Orchestrates the 4-layer retrieval pipeline: request validation, Layer 0 InputGuard + audit logging,
/// query embedding, Layer 1 active-only vector search, Layer 2 ActiveVersionGuard, and Layer 3 AnswerComposer.
/// </summary>
public sealed class PolicyQueryService
{
    public const int MaxQuestionLength = 1_000;
    public const int MaxMerchantIdLength = 128;

    private readonly IInputGuard _inputGuard;
    private readonly ISecurityAuditLogger _securityAuditLogger;
    private readonly IQueryEmbedder _queryEmbedder;
    private readonly IRetrievalRepository _retrievalRepository;
    private readonly ActiveVersionGuard _activeVersionGuard;
    private readonly AnswerComposer _answerComposer;
    private readonly IRetrievalClock _clock;
    private readonly RetrievalOptions _options;
    private readonly Action<string, Exception>? _onProviderOutage;

    public PolicyQueryService(
        IInputGuard inputGuard,
        ISecurityAuditLogger securityAuditLogger,
        IQueryEmbedder queryEmbedder,
        IRetrievalRepository retrievalRepository,
        ActiveVersionGuard activeVersionGuard,
        AnswerComposer answerComposer,
        IRetrievalClock clock,
        RetrievalOptions? options = null,
        Action<string, Exception>? onProviderOutage = null)
    {
        _inputGuard = inputGuard ?? throw new ArgumentNullException(nameof(inputGuard));
        _securityAuditLogger = securityAuditLogger ?? throw new ArgumentNullException(nameof(securityAuditLogger));
        _queryEmbedder = queryEmbedder ?? throw new ArgumentNullException(nameof(queryEmbedder));
        _retrievalRepository = retrievalRepository ?? throw new ArgumentNullException(nameof(retrievalRepository));
        _activeVersionGuard = activeVersionGuard ?? throw new ArgumentNullException(nameof(activeVersionGuard));
        _answerComposer = answerComposer ?? throw new ArgumentNullException(nameof(answerComposer));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _options = options ?? new RetrievalOptions();
        _onProviderOutage = onProviderOutage;

        if (_options.TopK <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Retrieval:TopK must be positive.");
        }
    }

    public async Task<PolicyQueryResponse> QueryAsync(
        PolicyQueryRequest request,
        string actor,
        string role,
        CancellationToken ct = default)
    {
        var (normalizedQuestion, normalizedMerchantId) = ValidateAndNormalizeRequest(request);
        var normalizedActor = string.IsNullOrWhiteSpace(actor) ? "anonymous" : actor.Trim();
        var normalizedRole = string.IsNullOrWhiteSpace(role) ? "Unknown" : role.Trim();
        var snapshotAt = _clock.UtcNow;

        // Layer 0: screen direct prompt injection before embedding, retrieval, or LLM invocation.
        InputGuardResult guardResult;
        try
        {
            guardResult = await _inputGuard.CheckQuestionAsync(normalizedQuestion, ct);
        }
        catch (Exception ex) when (ProviderOutageGuard.IsProviderOutageException(ex, ct))
        {
            _onProviderOutage?.Invoke("InputGuard", ex);
            return FailClosed(snapshotAt);
        }

        if (guardResult.IsFlagged)
        {
            var reason = string.IsNullOrWhiteSpace(guardResult.Reason)
                ? "Blocked by Layer 0 input guard."
                : guardResult.Reason;
            await _securityAuditLogger.LogBlockedQueryAsync(normalizedActor, normalizedRole, reason, ct);
            return FailClosed(snapshotAt);
        }

        // Layer 1: embed question and search active policy chunks only.
        float[] queryVector;
        try
        {
            queryVector = await _queryEmbedder.EmbedQueryAsync(normalizedQuestion, ct);
        }
        catch (Exception ex) when (ProviderOutageGuard.IsProviderOutageException(ex, ct))
        {
            _onProviderOutage?.Invoke("QueryEmbedder", ex);
            return FailClosed(snapshotAt);
        }

        var candidates = await _retrievalRepository.SearchActiveChunksAsync(
            queryVector,
            normalizedQuestion,
            normalizedMerchantId,
            _options.TopK,
            ct);

        // Layer 2: re-check active status immediately before generation.
        var guardedChunks = await _activeVersionGuard.FilterActiveAsync(candidates, ct);

        // Layer 3: grounded synthesis, citation/number verification, and fail-closed fallback.
        return await _answerComposer.ComposeAsync(normalizedQuestion, guardedChunks, snapshotAt, ct);
    }

    private static PolicyQueryResponse FailClosed(DateTimeOffset snapshotAt) =>
        new(ProblemDetailsConstants.NoApprovedPolicyAnswer, [], snapshotAt);

    private static (string Question, string? MerchantId) ValidateAndNormalizeRequest(PolicyQueryRequest? request)
    {
        if (request is null)
        {
            throw new QueryValidationException("request", "Request body is required.");
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);

        if (string.IsNullOrWhiteSpace(request.Question))
        {
            errors["question"] = ["Question must not be empty."];
        }
        else if (request.Question.Length > MaxQuestionLength)
        {
            errors["question"] = [$"Question must not exceed {MaxQuestionLength:N0} characters."];
        }

        string? normalizedMerchantId = null;
        if (!string.IsNullOrWhiteSpace(request.MerchantId))
        {
            normalizedMerchantId = request.MerchantId.Trim();
            if (normalizedMerchantId.Length > MaxMerchantIdLength)
            {
                errors["merchantId"] = [$"Merchant ID must not exceed {MaxMerchantIdLength} characters."];
            }
        }

        if (errors.Count > 0)
        {
            var summary = string.Join(" ", errors.Values.SelectMany(v => v));
            throw new QueryValidationException(summary, errors);
        }

        return (request.Question.Trim(), normalizedMerchantId);
    }
}
