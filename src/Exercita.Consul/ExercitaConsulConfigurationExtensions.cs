using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.CommandLine;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.DependencyInjection;
using Steeltoe.Discovery.Consul;

namespace Exercita.Consul;

public static class ExercitaConsulConfigurationExtensions
{
    public static IConfigurationBuilder AddExercitaConsulConfiguration(
        this IConfigurationBuilder builder,
        IConfiguration config)
    {
        var options = ExercitaConsulOptions.Bind(config);
        var prefixes = ExercitaConsulKvLoader.BuildPrefixes(options);
        StartupDiagnosticsFormatter.WriteBootstrap(
            $"Consul KV load begin: Address={options.Host}:{options.Port}, Prefixes={StartupDiagnosticsFormatter.SummarizePrefixes(prefixes)}, TimeoutMs={options.TimeoutMs}, RetryCount={options.RetryCount}, Cache={options.EnableCache}, Token={StartupDiagnosticsFormatter.SecretPresence(options.Token)}");

        if (!string.IsNullOrWhiteSpace(options.Token))
        {
            builder.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Consul:Token"] = options.Token
            });
        }

        var cacheService = new ExercitaConsulCacheService(options.CacheDirectory, $"{options.Host}:{options.Port}");
        try
        {
            var result = new ExercitaConsulKvLoader(options).Load();
            ApplySnapshotWithExpectedPrecedence(builder, result.Snapshot);
            if (options.EnableCache && result.Snapshot.Count > 0)
            {
                cacheService.Save(result.Snapshot);
            }

            ExercitaConsulRuntimeState.Instance.MarkLoaded("Consul", result.Snapshot.Count, result.Prefixes, options.CacheDirectory);
            StartupDiagnosticsFormatter.WriteBootstrap(
                $"Consul KV load success: Source=Consul, KeyCount={result.Snapshot.Count}, Prefixes={StartupDiagnosticsFormatter.SummarizePrefixes(result.Prefixes)}, CacheDirectory={options.CacheDirectory}");
            return builder;
        }
        catch (Exception ex)
        {
            StartupDiagnosticsFormatter.WriteBootstrap(
                $"Consul KV load failed: Address={options.Host}:{options.Port}, Prefixes={StartupDiagnosticsFormatter.SummarizePrefixes(prefixes)}, Error={StartupDiagnosticsFormatter.SummarizeError(ex.Message)}");

            if (options.EnableCache)
            {
                try
                {
                    var cached = cacheService.Load();
                    if (cached != null && cached.Count > 0)
                    {
                        ApplySnapshotWithExpectedPrecedence(builder, cached);
                        ExercitaConsulRuntimeState.Instance.MarkFallback("Cache", ex.Message, cached.Count, prefixes, options.CacheDirectory);
                        StartupDiagnosticsFormatter.WriteBootstrap(
                            $"Consul KV fallback: Source=Cache, KeyCount={cached.Count}, CacheDirectory={options.CacheDirectory}, Error={StartupDiagnosticsFormatter.SummarizeError(ex.Message)}");
                        return builder;
                    }
                }
                catch (Exception cacheEx)
                {
                    var mergedError = $"{ex.Message}; cache load failed: {cacheEx.Message}";
                    ExercitaConsulRuntimeState.Instance.MarkFallback("AppSettings", mergedError, 0, prefixes, options.CacheDirectory);
                    StartupDiagnosticsFormatter.WriteBootstrap(
                        $"Consul KV fallback: Source=AppSettings, CacheDirectory={options.CacheDirectory}, Error={StartupDiagnosticsFormatter.SummarizeError(mergedError)}");
                    return builder;
                }
            }

            ExercitaConsulRuntimeState.Instance.MarkFallback("AppSettings", ex.Message, 0, prefixes, options.CacheDirectory);
            StartupDiagnosticsFormatter.WriteBootstrap(
                $"Consul KV fallback: Source=AppSettings, CacheDirectory={options.CacheDirectory}, Error={StartupDiagnosticsFormatter.SummarizeError(ex.Message)}");
            return builder;
        }
        finally
        {
            cacheService.Dispose();
        }
    }

    public static IServiceCollection AddExercitaConsulDiscovery(
        this IServiceCollection services,
        IConfiguration config)
    {
        _ = config;
        services.AddSingleton(ExercitaConsulRuntimeState.Instance);
        services.AddConsulDiscoveryClient();
        return services;
    }

    public static void ApplySnapshotWithExpectedPrecedence(
        IConfigurationBuilder builder,
        IDictionary<string, string?> snapshot)
    {
        if (snapshot.Count == 0)
        {
            return;
        }

        var replaySources = builder.Sources
            .Where(static source =>
                source is EnvironmentVariablesConfigurationSource ||
                source is CommandLineConfigurationSource)
            .ToArray();

        builder.AddInMemoryCollection(snapshot);

        foreach (var replaySource in replaySources)
        {
            builder.Add(replaySource);
        }
    }
}
