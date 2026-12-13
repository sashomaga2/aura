using System.Globalization;
using AuraMarket.Governance.Abstractions;
using AuraMarket.Governance.Services;
using AuraMarket.Infrastructure.Persistence;
using AuraMarket.Infrastructure.Providers;
using AuraMarket.Infrastructure.Time;
using AuraMarket.Ingestion.Abstractions;
using AuraMarket.Ingestion.Chunking;
using AuraMarket.Ingestion.Embedding;
using AuraMarket.Ingestion.Guards;
using AuraMarket.Ingestion.Workers;
using AuraMarket.Retrieval.Abstractions;
using AuraMarket.Retrieval.Guards;
using AuraMarket.Retrieval.Models;
using AuraMarket.Retrieval.Providers;
using AuraMarket.Retrieval.Services;
using AuraMarket.Retrieval.Verification;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AuraMarket.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddAuraMarketInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddDbContext<AuraMarketDbContext>((sp, options) =>
        {
            var resolvedConfiguration = sp.GetService<IConfiguration>() ?? configuration;
            var connectionString = resolvedConfiguration.GetConnectionString("DefaultConnection");
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new InvalidOperationException("ConnectionStrings:DefaultConnection is not configured.");
            }

            options.UseNpgsql(connectionString, npgsql => npgsql.UseVector());
        });

        var embeddingDimensions = ReadInt(configuration, "Embedding:Dimensions", 384);
        if (embeddingDimensions <= 0)
        {
            throw new InvalidOperationException("Embedding:Dimensions must be positive.");
        }

        var minCosineSimilarity = ReadDouble(configuration, "Retrieval:MinCosineSimilarity", 0.2);
        if (!double.IsFinite(minCosineSimilarity) || minCosineSimilarity < 0.0 || minCosineSimilarity > 1.0)
        {
            throw new InvalidOperationException("Retrieval:MinCosineSimilarity must be between 0.0 and 1.0.");
        }

        var topK = ReadInt(configuration, "Retrieval:TopK", 5);
        if (topK <= 0)
        {
            throw new InvalidOperationException("Retrieval:TopK must be positive.");
        }

        var retrievalOptions = new RetrievalOptions
        {
            MinCosineSimilarity = minCosineSimilarity,
            TopK = topK,
            ExpectedDimensions = embeddingDimensions
        };
        services.AddSingleton(retrievalOptions);

        services.AddSingleton<SystemClock>();
        services.AddSingleton<IClock>(sp => sp.GetRequiredService<SystemClock>());
        services.AddSingleton<IRetrievalClock>(sp => sp.GetRequiredService<SystemClock>());

        services.AddScoped<GovernanceRepository>();
        services.AddScoped<IGovernanceRepository>(sp => sp.GetRequiredService<GovernanceRepository>());
        services.AddScoped<PolicyGovernanceService>();
        services.AddSingleton<PolicyDiffService>();
        services.AddSingleton<IVersionActivationPort, VersionActivationPort>();

        services.AddSingleton<IPolicyChunker, MarkdownPolicyChunker>();
        RegisterEmbeddingProvider(services, configuration, embeddingDimensions);
        RegisterInputGuards(services, configuration);
        RegisterChatProvider(services, configuration);
        RegisterGroundednessJudge(services, configuration);

        services.AddSingleton<IQueryEmbedder, EmbeddingProviderQueryEmbedderAdapter>();

        services.AddScoped<IngestionRepository>(sp =>
            new IngestionRepository(
                sp.GetRequiredService<AuraMarketDbContext>(),
                sp.GetRequiredService<IVersionActivationPort>(),
                embeddingDimensions));
        services.AddScoped<IIngestionRepository>(sp => sp.GetRequiredService<IngestionRepository>());

        services.AddScoped<RetrievalRepository>();
        services.AddScoped<IRetrievalRepository>(sp => sp.GetRequiredService<RetrievalRepository>());
        services.AddScoped<ISecurityAuditLogger, SecurityAuditLogger>();
        services.AddScoped<ActiveVersionGuard>();
        services.AddSingleton<CitationVerifier>();
        services.AddScoped<AnswerComposer>(sp =>
        {
            var logger = sp.GetService<ILoggerFactory>()?.CreateLogger<AnswerComposer>();
            return new AnswerComposer(
                sp.GetRequiredService<IChatProvider>(),
                sp.GetRequiredService<CitationVerifier>(),
                sp.GetRequiredService<IGroundednessJudge>(),
                CreateOutageWarningHandler(logger));
        });
        services.AddScoped<PolicyQueryService>(sp =>
        {
            var logger = sp.GetService<ILoggerFactory>()?.CreateLogger<PolicyQueryService>();
            return new PolicyQueryService(
                sp.GetRequiredService<IInputGuard>(),
                sp.GetRequiredService<ISecurityAuditLogger>(),
                sp.GetRequiredService<IQueryEmbedder>(),
                sp.GetRequiredService<IRetrievalRepository>(),
                sp.GetRequiredService<ActiveVersionGuard>(),
                sp.GetRequiredService<AnswerComposer>(),
                sp.GetRequiredService<IRetrievalClock>(),
                sp.GetRequiredService<RetrievalOptions>(),
                CreateOutageWarningHandler(logger));
        });

        var workerEnabled = ReadBool(configuration, "Worker:Enabled", true);
        var workerOptions = new IndexingWorkerOptions
        {
            Enabled = workerEnabled,
            EmbeddingDimensions = embeddingDimensions,
            BatchSize = ReadInt(configuration, "Worker:BatchSize", 10),
            MaxAttempts = ReadInt(configuration, "Worker:MaxAttempts", IndexingWorker.DefaultMaxAttempts),
            LeaseDuration = TimeSpan.FromSeconds(ReadInt(configuration, "Worker:LeaseSeconds", 120)),
            PollInterval = TimeSpan.FromMilliseconds(ReadInt(configuration, "Worker:PollIntervalMs", 1000)),
            MaxRetryBackoff = TimeSpan.FromSeconds(ReadInt(configuration, "Worker:MaxRetryBackoffSeconds", 60)),
            RetryBackoffScale = ReadDouble(configuration, "Worker:RetryBackoffScale", 1.0)
        };

        services.AddSingleton(workerOptions);
        services.AddSingleton<IndexingWorker>();
        if (workerEnabled)
        {
            services.AddHostedService(sp => sp.GetRequiredService<IndexingWorker>());
        }

        return services;
    }

    private static void RegisterEmbeddingProvider(
        IServiceCollection services,
        IConfiguration configuration,
        int embeddingDimensions)
    {
        var providerName = configuration["Providers:Embedding"] ?? "Deterministic";
        if (string.Equals(providerName, "Deterministic", StringComparison.OrdinalIgnoreCase))
        {
            services.AddSingleton<IEmbeddingProvider>(_ => new DeterministicHashEmbeddingProvider(embeddingDimensions));
            return;
        }

        if (string.Equals(providerName, "Ollama", StringComparison.OrdinalIgnoreCase))
        {
            var options = new OllamaEmbeddingOptions
            {
                Endpoint = configuration["Ollama:Endpoint"] ?? "http://localhost:11434",
                Model = configuration["Ollama:EmbeddingModel"] ?? "all-minilm",
                Dimensions = embeddingDimensions
            };

            services.AddSingleton<IEmbeddingProvider>(_ =>
            {
                var httpClient = new HttpClient
                {
                    BaseAddress = new Uri(options.Endpoint, UriKind.Absolute),
                    Timeout = TimeSpan.FromSeconds(30)
                };
                return new OllamaEmbeddingProvider(httpClient, options);
            });
            return;
        }

        throw new InvalidOperationException(
            $"Unsupported Providers:Embedding '{providerName}'. Supported values: 'Deterministic', 'Ollama'.");
    }

    private static void RegisterInputGuards(
        IServiceCollection services,
        IConfiguration configuration)
    {
        var guardName = configuration["Providers:InputGuard"] ?? "Deterministic";
        if (string.Equals(guardName, "Deterministic", StringComparison.OrdinalIgnoreCase))
        {
            services.AddSingleton<IPolicyContentScanner, DeterministicPatternPolicyScanner>();
            services.AddSingleton<IInputGuard, DeterministicPatternInputGuard>();
            return;
        }

        if (string.Equals(guardName, "PromptShields", StringComparison.OrdinalIgnoreCase))
        {
            var options = new PromptShieldsOptions
            {
                Endpoint = configuration["PromptShields:Endpoint"] ?? string.Empty,
                ApiKey = configuration["PromptShields:ApiKey"] ?? string.Empty,
                ApiVersion = configuration["PromptShields:ApiVersion"] ?? "2024-09-01"
            };

            services.AddSingleton<IPolicyContentScanner>(_ =>
                new PromptShieldsPolicyScanner(new HttpClient { Timeout = TimeSpan.FromSeconds(30) }, options));
            services.AddSingleton<IInputGuard>(_ =>
                new PromptShieldsInputGuard(new HttpClient { Timeout = TimeSpan.FromSeconds(30) }, options));
            return;
        }

        throw new InvalidOperationException(
            $"Unsupported Providers:InputGuard '{guardName}'. Supported values: 'Deterministic', 'PromptShields'.");
    }

    private static void RegisterChatProvider(
        IServiceCollection services,
        IConfiguration configuration)
    {
        var providerName = configuration["Providers:Chat"] ?? "ExtractiveMock";
        if (string.Equals(providerName, "ExtractiveMock", StringComparison.OrdinalIgnoreCase))
        {
            services.AddSingleton<IChatProvider>(_ => new ExtractiveMockChatProvider());
            return;
        }

        if (string.Equals(providerName, "OpenAiCompatible", StringComparison.OrdinalIgnoreCase))
        {
            var options = new OpenAiCompatibleChatOptions
            {
                Endpoint = FirstNonEmpty(
                    "http://localhost:11434",
                    configuration["OpenAiCompatibleChat:Endpoint"],
                    configuration["Ollama:Endpoint"]),
                ApiKey = FirstNonEmptyOrNull(configuration["OpenAiCompatibleChat:ApiKey"]),
                Model = FirstNonEmpty(
                    "llama3.2",
                    configuration["OpenAiCompatibleChat:Model"],
                    configuration["Ollama:ChatModel"]),
                Temperature = ReadDouble(configuration, "OpenAiCompatibleChat:Temperature", 0.0)
            };

            services.AddSingleton<IChatProvider>(_ =>
                new OpenAiCompatibleChatProvider(new HttpClient { Timeout = TimeSpan.FromSeconds(60) }, options));
            return;
        }

        throw new InvalidOperationException(
            $"Unsupported Providers:Chat '{providerName}'. Supported values: 'ExtractiveMock', 'OpenAiCompatible'.");
    }

    private static void RegisterGroundednessJudge(
        IServiceCollection services,
        IConfiguration configuration)
    {
        var providerName = configuration["Providers:Groundedness"] ?? "Fake";
        if (string.Equals(providerName, "Fake", StringComparison.OrdinalIgnoreCase))
        {
            services.AddSingleton<IGroundednessJudge>(_ => new DeterministicPassThroughFakeJudge());
            return;
        }

        if (string.Equals(providerName, "Llm", StringComparison.OrdinalIgnoreCase))
        {
            var options = new LlmGroundednessJudgeOptions
            {
                Endpoint = FirstNonEmpty(
                    "http://localhost:11434",
                    configuration["LlmGroundednessJudge:Endpoint"],
                    configuration["OpenAiCompatibleChat:Endpoint"],
                    configuration["Ollama:Endpoint"]),
                ApiKey = FirstNonEmptyOrNull(
                    configuration["LlmGroundednessJudge:ApiKey"],
                    configuration["OpenAiCompatibleChat:ApiKey"]),
                Model = FirstNonEmpty(
                    "llama3.2",
                    configuration["LlmGroundednessJudge:Model"],
                    configuration["OpenAiCompatibleChat:Model"],
                    configuration["Ollama:ChatModel"])
            };

            services.AddSingleton<IGroundednessJudge>(_ =>
                new LlmGroundednessJudge(new HttpClient { Timeout = TimeSpan.FromSeconds(60) }, options));
            return;
        }

        throw new InvalidOperationException(
            $"Unsupported Providers:Groundedness '{providerName}'. Supported values: 'Fake', 'Llm'.");
    }

    private static Action<string, Exception>? CreateOutageWarningHandler(ILogger? logger) =>
        logger is null
            ? null
            : (stage, ex) => logger.LogWarning(
                ex,
                "External AI provider outage at {Stage}; failing closed with no approved policy found.",
                stage);

    private static string FirstNonEmpty(string fallback, params string?[] candidates) =>
        FirstNonEmptyOrNull(candidates) ?? fallback;

    private static string? FirstNonEmptyOrNull(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate.Trim();
            }
        }

        return null;
    }

    private static bool ReadBool(IConfiguration configuration, string key, bool defaultValue)
    {
        var raw = configuration[key];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return defaultValue;
        }

        return bool.TryParse(raw, out var parsed)
            ? parsed
            : throw new InvalidOperationException($"Invalid boolean configuration value for '{key}': '{raw}'.");
    }

    private static int ReadInt(IConfiguration configuration, string key, int defaultValue)
    {
        var raw = configuration[key];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return defaultValue;
        }

        return int.TryParse(raw, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : throw new InvalidOperationException($"Invalid integer configuration value for '{key}': '{raw}'.");
    }

    private static double ReadDouble(IConfiguration configuration, string key, double defaultValue)
    {
        var raw = configuration[key];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return defaultValue;
        }

        return double.TryParse(raw, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : throw new InvalidOperationException($"Invalid numeric configuration value for '{key}': '{raw}'.");
    }
}
