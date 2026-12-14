using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Exercita.Consul;

public sealed class ExercitaConsulCacheService : IDisposable
{
    private const string CacheFileName = "cache.json";
    private const string MetadataFileName = "cache.metadata.json";
    private const string TemporaryFileSuffix = ".tmp";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = null
    };

    private readonly string _cacheFilePath;
    private readonly string _metadataFilePath;
    private readonly string _cacheDirectory;
    private readonly string _consulAddress;
    private readonly ILogger<ExercitaConsulCacheService>? _logger;
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private bool _disposed;

    public ExercitaConsulCacheService(string cacheDirectory, string consulAddress, ILogger<ExercitaConsulCacheService>? logger = null)
    {
        _cacheDirectory = cacheDirectory;
        _consulAddress = consulAddress;
        _cacheFilePath = Path.Combine(cacheDirectory, CacheFileName);
        _metadataFilePath = Path.Combine(cacheDirectory, MetadataFileName);
        _logger = logger;
    }

    public Dictionary<string, string?>? Load()
    {
        _semaphore.Wait();
        try
        {
            if (!File.Exists(_cacheFilePath))
            {
                return null;
            }

            var json = File.ReadAllText(_cacheFilePath);
            return JsonSerializer.Deserialize<Dictionary<string, string?>>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            _logger?.LogCritical(ex, "Consul cache file is corrupted: {FilePath}", _cacheFilePath);
            throw;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public void Save(Dictionary<string, string?> data)
    {
        _semaphore.Wait();
        try
        {
            Directory.CreateDirectory(_cacheDirectory);

            var tmpPath = _cacheFilePath + TemporaryFileSuffix;
            var json = JsonSerializer.Serialize(data, JsonOptions);
            File.WriteAllText(tmpPath, json);

            var verify = File.ReadAllText(tmpPath);
            _ = JsonSerializer.Deserialize<Dictionary<string, string?>>(verify, JsonOptions);

            CommitFile(tmpPath, _cacheFilePath);

            var metadata = new CacheMetadata
            {
                UpdatedAt = DateTimeOffset.UtcNow,
                ConsulAddress = _consulAddress,
                KeyCount = data.Count
            };
            var metaJson = JsonSerializer.Serialize(metadata, JsonOptions);
            var metaTmp = _metadataFilePath + TemporaryFileSuffix;
            File.WriteAllText(metaTmp, metaJson);

            CommitFile(metaTmp, _metadataFilePath);

            _logger?.LogDebug("Consul cache saved: {Count} keys at {Path}", data.Count, _cacheFilePath);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private static void CommitFile(string temporaryPath, string destination)
    {
        if (File.Exists(destination))
            File.Replace(temporaryPath, destination, destinationBackupFileName: null);
        else
            File.Move(temporaryPath, destination);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _semaphore.Dispose();
        _disposed = true;
    }

    private sealed class CacheMetadata
    {
        public DateTimeOffset UpdatedAt { get; set; }

        public string ConsulAddress { get; set; } = string.Empty;

        public int KeyCount { get; set; }
    }
}
