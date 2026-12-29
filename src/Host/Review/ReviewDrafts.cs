using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace Exercita.Host.PhotoReviews;

// Disposable capabilities for a single grant and immutable submission snapshot.
// No originals, rendered images or authentication credentials enter the cache.
public sealed class ReviewDrafts : IDisposable
{
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 32 * 1024 * 1024 });
    private sealed record Entry<T>(string Snapshot, T Value);

    public Guid Put<T>(string snapshot, T value)
    {
        var key = Guid.NewGuid();
        var entry = new Entry<T>(snapshot, value);
        cache.Set(key, entry, new MemoryCacheEntryOptions()
            .SetAbsoluteExpiration(TimeSpan.FromHours(2))
            .SetSize(512 + JsonSerializer.SerializeToUtf8Bytes(entry).Length));
        return key;
    }

    public T Get<T>(Guid key, string snapshot) =>
        cache.TryGetValue<Entry<T>>(key, out var entry) && entry?.Snapshot == snapshot
            ? entry.Value : throw new ReviewConflict("Review expired or changed. Reload context and preview again.");

    private readonly Lock previewLock = new();

    public Guid SetPreview<T>(string snapshot, int position, T value, Guid? expected = null, string? binding = null)
    {
        lock (previewLock)
        {
            if (expected.HasValue)
            {
                if (binding == null) Latest<T>(snapshot, position, expected.Value);
                else Bound<T>(binding, expected.Value);
            }
            var key = StorePreview(snapshot, position, value);
            if (binding != null)
                cache.Set(("page", binding), (snapshot, key), new MemoryCacheEntryOptions()
                    .SetAbsoluteExpiration(TimeSpan.FromHours(2)).SetSize(512));
            return key;
        }
    }

    private Guid StorePreview<T>(string snapshot, int position, T value)
    {
        var token = Put(snapshot, value);
        cache.Set((snapshot, position), token, new MemoryCacheEntryOptions()
            .SetAbsoluteExpiration(TimeSpan.FromHours(2)).SetSize(512));
        return token;
    }

    public T Latest<T>(string snapshot, int position, Guid token)
    {
        if (!cache.TryGetValue<Guid>((snapshot, position), out var latest) || latest != token)
            throw new ReviewConflict($"Missing or superseded preview for page {position}.");
        return Get<T>(token, snapshot);
    }

    public T Bound<T>(string binding, Guid token)
    {
        if (!cache.TryGetValue<(string Snapshot, Guid Token)>(("page", binding), out var entry) || entry.Token != token)
            throw new ReviewConflict("Preview expired, superseded or edited. Reload the affected page.");
        return Get<T>(token, entry.Snapshot);
    }

    public void Dispose() => cache.Dispose();
}

public sealed class ReviewConflict(string message) : Exception(message);
