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
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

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

        services.AddSingleton<IClock, SystemClock>();
        services.AddScoped<GovernanceRepository>();
        services.AddScoped<IGovernanceRepository>(sp => sp.GetRequiredService<GovernanceRepository>());
        services.AddScoped<PolicyGovernanceService>();
        services.AddSingleton<PolicyDiffService>();
        services.AddSingleton<IVersionActivationPort, VersionActivationPort>();

        services.AddSingleton<IPolicyChunker, MarkdownPolicyChunker>();
        RegisterEmbeddingProvider(services, configuration, embeddingDimensions);
        RegisterPolicyContentScanner(services, configuration);

        services.AddScoped<IngestionRepository>(sp =>
            new IngestionRepository(
                sp.GetRequiredService<AuraMarketDbContext>(),
                sp.GetRequiredService<IVersionActivationPort>(),
                embeddingDimensions));
        services.AddScoped<IIngestionRepository>(sp => sp.GetRequiredService<IngestionRepository>());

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

    private static void RegisterPolicyContentScanner(
        IServiceCollection services,
        IConfiguration configuration)
    {
        var guardName = configuration["Providers:InputGuard"] ?? "Deterministic";
        if (string.Equals(guardName, "Deterministic", StringComparison.OrdinalIgnoreCase))
        {
            services.AddSingleton<IPolicyContentScanner, DeterministicPatternPolicyScanner>();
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
            {
                var httpClient = new HttpClient
                {
                    Timeout = TimeSpan.FromSeconds(30)
                };
                return new PromptShieldsPolicyScanner(httpClient, options);
            });
            return;
        }

        throw new InvalidOperationException(
            $"Unsupported Providers:InputGuard '{guardName}'. Supported values: 'Deterministic', 'PromptShields'.");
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

        return int.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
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

        return double.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : throw new InvalidOperationException($"Invalid numeric configuration value for '{key}': '{raw}'.");
    }
}
