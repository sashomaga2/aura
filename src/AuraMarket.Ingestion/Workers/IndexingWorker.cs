using AuraMarket.Contracts;
using AuraMarket.Governance.Services;
using AuraMarket.Ingestion.Abstractions;
using AuraMarket.Ingestion.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Pgvector;

namespace AuraMarket.Ingestion.Workers;

/// <summary>
/// Configuration options controlling outbox polling, lease duration, retries, and dimension validation.
/// </summary>
public sealed class IndexingWorkerOptions
{
    public bool Enabled { get; init; } = true;
    public int BatchSize { get; init; } = 10;
    public int MaxAttempts { get; init; } = IndexingWorker.DefaultMaxAttempts;
    public int EmbeddingDimensions { get; init; } = 384;
    public TimeSpan LeaseDuration { get; init; } = TimeSpan.FromMinutes(2);
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxRetryBackoff { get; init; } = TimeSpan.FromSeconds(60);
    public double RetryBackoffScale { get; init; } = 1.0;

    public TimeSpan ComputeBackoff(int attemptNumber)
    {
        if (RetryBackoffScale <= 0 || attemptNumber <= 0)
        {
            return TimeSpan.Zero;
        }

        var rawSeconds = Math.Pow(2, attemptNumber) * RetryBackoffScale;
        var clampedSeconds = Math.Min(MaxRetryBackoff.TotalSeconds, rawSeconds);
        return TimeSpan.FromSeconds(clampedSeconds);
    }
}

/// <summary>
/// Background worker consuming transactional outbox messages to chunk, scan, embed,
/// and atomically activate approved policy versions.
/// </summary>
public sealed class IndexingWorker : BackgroundService
{
    public const int DefaultMaxAttempts = 5;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IPolicyChunker _chunker;
    private readonly IEmbeddingProvider _embeddingProvider;
    private readonly IPolicyContentScanner _contentScanner;
    private readonly ILogger<IndexingWorker> _logger;
    private readonly IndexingWorkerOptions _options;

    public IndexingWorker(
        IServiceScopeFactory scopeFactory,
        IPolicyChunker chunker,
        IEmbeddingProvider embeddingProvider,
        IPolicyContentScanner contentScanner,
        ILogger<IndexingWorker> logger,
        IndexingWorkerOptions? options = null)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _chunker = chunker ?? throw new ArgumentNullException(nameof(chunker));
        _embeddingProvider = embeddingProvider ?? throw new ArgumentNullException(nameof(embeddingProvider));
        _contentScanner = contentScanner ?? throw new ArgumentNullException(nameof(contentScanner));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _options = options ?? new IndexingWorkerOptions();

        if (_options.BatchSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "BatchSize must be positive.");
        }

        if (_options.MaxAttempts <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxAttempts must be positive.");
        }

        if (_options.EmbeddingDimensions <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "EmbeddingDimensions must be positive.");
        }

        if (_options.LeaseDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "LeaseDuration must be positive.");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            _logger.LogInformation("IndexingWorker background polling is disabled by configuration.");
            return;
        }

        _logger.LogInformation("IndexingWorker background polling started.");

        while (!stoppingToken.IsCancellationRequested)
        {
            var processed = 0;
            try
            {
                processed = await ProcessOneCycleAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unhandled error in IndexingWorker polling cycle.");
            }

            if (processed < _options.BatchSize)
            {
                try
                {
                    await Task.Delay(_options.PollInterval, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    public async Task<int> ProcessOneCycleAsync(CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IIngestionRepository>();

        var batch = await repository.ClaimNextOutboxBatchAsync(
            _options.BatchSize,
            _options.LeaseDuration,
            ct);

        if (batch.Count == 0)
        {
            return 0;
        }

        foreach (var item in batch)
        {
            await ProcessOutboxItemAsync(repository, item, ct);
        }

        return batch.Count;
    }

    private async Task ProcessOutboxItemAsync(
        IIngestionRepository repository,
        ClaimedOutboxItem item,
        CancellationToken ct)
    {
        try
        {
            if (!string.Equals(item.EventType, PolicyGovernanceService.VersionApprovedEventType, StringComparison.Ordinal))
            {
                _logger.LogWarning(
                    "Skipping unknown outbox event type '{EventType}' for outbox {OutboxId}.",
                    item.EventType,
                    item.OutboxId);
                await repository.MarkOutboxProcessedAsync(item.OutboxId, ct);
                return;
            }

            var version = await repository.GetVersionForIndexingAsync(item.VersionId, ct);
            if (version is null)
            {
                _logger.LogWarning(
                    "Version {VersionId} for outbox {OutboxId} was not found; marking outbox processed.",
                    item.VersionId,
                    item.OutboxId);
                await repository.MarkOutboxProcessedAsync(item.OutboxId, ct);
                return;
            }

            if (version.State != PolicyState.ApprovedIndexing || version.ApprovedAt is null)
            {
                _logger.LogInformation(
                    "Skipping version {VersionId} (state={State}, approvedAt={ApprovedAt}) for outbox {OutboxId}.",
                    version.VersionId,
                    version.State,
                    version.ApprovedAt,
                    item.OutboxId);
                await repository.MarkOutboxProcessedAsync(item.OutboxId, ct);
                return;
            }

            var slices = _chunker.Chunk(version.Content);
            if (slices.Count == 0)
            {
                await repository.MarkOutboxFailedOrDeadLetterAsync(
                    item.OutboxId,
                    item.VersionId,
                    "Policy content produced zero chunks.",
                    TimeSpan.Zero,
                    _options.MaxAttempts,
                    forceDeadLetter: true,
                    ct);
                return;
            }

            var chunkTexts = slices.Select(s => s.Content).ToList();
            var scanResult = await _contentScanner.ScanChunksAsync(chunkTexts, ct);
            if (scanResult.IsFlagged)
            {
                var reason = string.IsNullOrWhiteSpace(scanResult.Reason)
                    ? "Policy content flagged by indirect prompt-injection scanner."
                    : scanResult.Reason.Trim();

                _logger.LogWarning(
                    "Policy version {VersionId} flagged by content scanner: {Reason}",
                    version.VersionId,
                    reason);

                await repository.MarkOutboxFailedOrDeadLetterAsync(
                    item.OutboxId,
                    item.VersionId,
                    reason,
                    TimeSpan.Zero,
                    _options.MaxAttempts,
                    forceDeadLetter: true,
                    ct);
                return;
            }

            var chunks = new List<PolicyChunk>(slices.Count);
            foreach (var slice in slices)
            {
                var embedding = await _embeddingProvider.EmbedAsync(slice.Content, ct);
                if (embedding is null || embedding.Length != _options.EmbeddingDimensions)
                {
                    throw new InvalidOperationException(
                        $"Embedding provider returned {embedding?.Length ?? 0} dimensions, expected {_options.EmbeddingDimensions}.");
                }

                chunks.Add(new PolicyChunk
                {
                    Id = Guid.NewGuid(),
                    VersionId = version.VersionId,
                    ChunkNo = slice.ChunkNo,
                    Content = slice.Content,
                    Embedding = new Vector(embedding)
                });
            }

            var outcome = await repository.ReplaceChunksAndActivateTransactionAsync(
                version.VersionId,
                item.OutboxId,
                chunks,
                ct);

            _logger.LogInformation(
                "Processed outbox {OutboxId} for version {VersionId} with outcome {Outcome} ({ChunkCount} chunks).",
                item.OutboxId,
                version.VersionId,
                outcome,
                chunks.Count);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var nextAttempt = item.Attempts + 1;
            var backoff = _options.ComputeBackoff(nextAttempt);

            _logger.LogWarning(
                ex,
                "Indexing failed for outbox {OutboxId}, version {VersionId} on attempt {Attempt}/{MaxAttempts}.",
                item.OutboxId,
                item.VersionId,
                nextAttempt,
                _options.MaxAttempts);

            try
            {
                await repository.MarkOutboxFailedOrDeadLetterAsync(
                    item.OutboxId,
                    item.VersionId,
                    ex.Message,
                    backoff,
                    _options.MaxAttempts,
                    forceDeadLetter: false,
                    ct);
            }
            catch (Exception recordEx)
            {
                _logger.LogError(
                    recordEx,
                    "Failed to record outbox failure state for outbox {OutboxId}, version {VersionId}.",
                    item.OutboxId,
                    item.VersionId);
            }
        }
    }
}
