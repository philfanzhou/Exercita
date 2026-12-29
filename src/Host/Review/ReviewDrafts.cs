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

    public Guid SetPreview<T>(string snapshot, int position, T value, Guid? expected = null)
    {
        lock (previewLock)
        {
            if (expected.HasValue) Latest<T>(snapshot, position, expected.Value);
            return StorePreview(snapshot, position, value);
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

    public void Dispose() => cache.Dispose();
}

public sealed class ReviewConflict(string message) : Exception(message);
