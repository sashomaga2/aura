using AuraMarket.Contracts;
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

        var processed = 0;
        for (var i = 0; i < _options.BatchSize; i++)
        {
            var item = await repository.ClaimNextOutboxItemAsync(_options.LeaseDuration, ct);
            if (item is null)
            {
                break;
            }

            processed++;
            var retriedWithZeroBackoff = await ProcessOutboxItemAsync(repository, item, ct);
            if (retriedWithZeroBackoff)
            {
                break;
            }
        }

        return processed;
    }

    private async Task<bool> ProcessOutboxItemAsync(
        IIngestionRepository repository,
        ClaimedOutboxItem item,
        CancellationToken ct)
    {
        var phase = IndexingPhase.General;

        try
        {
            if (!string.Equals(item.EventType, OutboxEventTypes.VersionApproved, StringComparison.Ordinal))
            {
                _logger.LogWarning(
                    "Skipping unknown outbox event type '{EventType}' for outbox {OutboxId}.",
                    item.EventType,
                    item.OutboxId);
                await repository.MarkOutboxProcessedAsync(item.OutboxId, item.LeaseToken, ct);
                return false;
            }

            var version = await repository.GetVersionForIndexingAsync(item.VersionId, ct);
            if (version is null)
            {
                _logger.LogWarning(
                    "Version {VersionId} for outbox {OutboxId} was not found; marking outbox processed.",
                    item.VersionId,
                    item.OutboxId);
                await repository.MarkOutboxProcessedAsync(item.OutboxId, item.LeaseToken, ct);
                return false;
            }

            if (version.State != PolicyState.ApprovedIndexing || version.ApprovedAt is null)
            {
                _logger.LogInformation(
                    "Skipping version {VersionId} (state={State}, approvedAt={ApprovedAt}) for outbox {OutboxId}.",
                    version.VersionId,
                    version.State,
                    version.ApprovedAt,
                    item.OutboxId);
                await repository.MarkOutboxProcessedAsync(item.OutboxId, item.LeaseToken, ct);
                return false;
            }

            var slices = _chunker.Chunk(version.Content);
            if (slices.Count == 0)
            {
                await repository.MarkOutboxFailedOrDeadLetterAsync(
                    item.OutboxId,
                    item.VersionId,
                    item.LeaseToken,
                    "EmptyPolicyContent",
                    TimeSpan.Zero,
                    _options.MaxAttempts,
                    forceDeadLetter: true,
                    ct);
                return false;
            }

            phase = IndexingPhase.Scanning;
            var chunkTexts = slices.Select(s => s.Content).ToList();
            var scanResult = await _contentScanner.ScanChunksAsync(chunkTexts, ct);
            if (scanResult.IsFlagged)
            {
                var safeError = FormatScannerRejection(scanResult.Reason);

                _logger.LogWarning(
                    "Policy version {VersionId} flagged by content scanner: {Reason}",
                    version.VersionId,
                    scanResult.Reason);

                await repository.MarkOutboxFailedOrDeadLetterAsync(
                    item.OutboxId,
                    item.VersionId,
                    item.LeaseToken,
                    safeError,
                    TimeSpan.Zero,
                    _options.MaxAttempts,
                    forceDeadLetter: true,
                    ct);
                return false;
            }

            phase = IndexingPhase.Embedding;
            var chunks = new List<PolicyChunk>(slices.Count);
            foreach (var slice in slices)
            {
                var embedding = await _embeddingProvider.EmbedAsync(slice.Content, ct);
                if (embedding is null || embedding.Length != _options.EmbeddingDimensions)
                {
                    throw new EmbeddingDimensionMismatchException(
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

            phase = IndexingPhase.Persistence;
            var outcome = await repository.ReplaceChunksAndActivateTransactionAsync(
                version.VersionId,
                item.OutboxId,
                item.LeaseToken,
                chunks,
                ct);

            if (outcome == ActivationOutcome.LeaseLost)
            {
                _logger.LogWarning(
                    "Lost lease {LeaseToken} for outbox {OutboxId}, version {VersionId} before activation.",
                    item.LeaseToken,
                    item.OutboxId,
                    version.VersionId);
            }
            else
            {
                _logger.LogInformation(
                    "Processed outbox {OutboxId} for version {VersionId} with outcome {Outcome} ({ChunkCount} chunks).",
                    item.OutboxId,
                    version.VersionId,
                    outcome,
                    chunks.Count);
            }

            return false;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var nextAttempt = item.Attempts + 1;
            var backoff = _options.ComputeBackoff(nextAttempt);
            var errorCategory = ClassifyFailureCategory(phase, ex, ct);

            _logger.LogWarning(
                ex,
                "Indexing failed for outbox {OutboxId}, version {VersionId} on attempt {Attempt}/{MaxAttempts} (category={Category}).",
                item.OutboxId,
                item.VersionId,
                nextAttempt,
                _options.MaxAttempts,
                errorCategory);

            try
            {
                await repository.MarkOutboxFailedOrDeadLetterAsync(
                    item.OutboxId,
                    item.VersionId,
                    item.LeaseToken,
                    errorCategory,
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

            return nextAttempt < _options.MaxAttempts && backoff <= TimeSpan.Zero;
        }
    }

    private static string FormatScannerRejection(string? rawReason)
    {
        const string defaultReason = "Indirect prompt injection detected.";
        if (string.IsNullOrWhiteSpace(rawReason))
        {
            return $"ScannerRejected: {defaultReason}";
        }

        var singleLine = rawReason
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();

        if (singleLine.Contains("://", StringComparison.Ordinal) ||
            singleLine.Contains("localhost", StringComparison.OrdinalIgnoreCase) ||
            singleLine.Length > 256)
        {
            return $"ScannerRejected: {defaultReason}";
        }

        return $"ScannerRejected: {singleLine}";
    }

    private static string ClassifyFailureCategory(
        IndexingPhase phase,
        Exception ex,
        CancellationToken workerCt)
    {
        if (ex is EmbeddingDimensionMismatchException)
        {
            return "EmbeddingDimensionMismatch";
        }

        if (ex is TimeoutException || (ex is OperationCanceledException && !workerCt.IsCancellationRequested))
        {
            return phase switch
            {
                IndexingPhase.Scanning => "ScannerTimeout",
                IndexingPhase.Embedding => "EmbeddingTimeout",
                _ => "IndexingError"
            };
        }

        return phase switch
        {
            IndexingPhase.Scanning => "ScannerProviderError",
            IndexingPhase.Embedding => "EmbeddingProviderError",
            _ => "IndexingError"
        };
    }

    private enum IndexingPhase
    {
        General,
        Scanning,
        Embedding,
        Persistence
    }

    private sealed class EmbeddingDimensionMismatchException(string message) : Exception(message);
}
