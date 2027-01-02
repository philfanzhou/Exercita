using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Exercita.Domain.Models;
using Exercita.Host.Worksheets;
using Microsoft.Extensions.Caching.Memory;

namespace Exercita.Host.Repractice;

/// <summary>
/// Shares preview work between requests of this instance. One list has at most one layout under way: the
/// same content joins it, newer content replaces it. Page images are made a few at a time and kept briefly.
/// </summary>
public sealed class PracticePreviews(WorksheetRenderer renderer, IConfiguration config,
    ILogger<PracticePreviews> log) : IDisposable
{
    /// <summary>Pages drawn by one renderer process. Starting it costs more than drawing a page.</summary>
    private const int PagesPerJob = 6;

    /// <summary>A finished layout stays available this long, for a page that was reloaded while it was made.</summary>
    private static readonly TimeSpan FinishedLayout = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan IdlePages = TimeSpan.FromMinutes(10);

    private sealed record Layout(string Fingerprint, int Version, Task<byte[]> Output, CancellationTokenSource Stop);

    private readonly Dictionary<string, Layout> layouts = [];
    private readonly ConcurrentDictionary<string, Lazy<Task<string[]>>> drawing = new();
    private readonly MemoryCache pages = new(new MemoryCacheOptions
        { SizeLimit = Math.Max(1, config.GetValue<int?>("Repractice:PreviewCacheMegabytes") ?? 64) * 1024L * 1024 });

    /// <param name="list">The saved list the layout belongs to.</param>
    /// <param name="version">Its version, so a delayed older request cannot stop a newer one.</param>
    public async Task<byte[]> LayoutAsync(string list, string fingerprint, int version, object request, CancellationToken ct)
    {
        Layout layout;
        lock (layouts)
        {
            if (!layouts.TryGetValue(list, out layout!) || layout.Fingerprint != fingerprint)
            {
                if (layout != null && layout.Version > version) throw Outdated();
                layout?.Stop.Cancel();
                var stop = new CancellationTokenSource();
                layout = new(fingerprint, version, Task.Run(() => RenderAsync(request, stop.Token)), stop);
                layouts[list] = layout;
                _ = ForgetAsync(list, layout);
            }
        }
        // A reader who leaves does not stop the work: after a reload the same page asks for it again.
        try { return await layout.Output.WaitAsync(ct); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && layout.Stop.IsCancellationRequested)
        { throw Outdated(); }
    }

    private async Task<byte[]> RenderAsync(object request, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var output = await renderer.RunAsync(request, ct);
        log.LogInformation("Repractice preview laid out in {ElapsedMs} ms including the wait for a slot", clock.ElapsedMilliseconds);
        return output;
    }

    private async Task ForgetAsync(string list, Layout layout)
    {
        await ((Task)layout.Output).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (layout.Output.IsCompletedSuccessfully) await Task.Delay(FinishedLayout);
        lock (layouts)
            if (layouts.GetValueOrDefault(list) == layout) layouts.Remove(list);
    }

    private static PracticeConflict Outdated() => new("内容已变更，请刷新后重试");

    /// <summary>One page as a JPEG data URL. <paramref name="readPdf"/> only runs when it has to be drawn.</summary>
    public async Task<string> PageAsync(string digest, int page, int count, Func<Task<byte[]>> readPdf, CancellationToken ct)
    {
        var first = (page - 1) / PagesPerJob * PagesPerJob + 1;
        var key = digest + ":" + first;
        if (!pages.TryGetValue(key, out string[]? images))
        {
            var job = drawing.GetOrAdd(key, _ => new(() => DrawAsync(key, first, Math.Min(PagesPerJob, count - first + 1), readPdf)));
            images = await job.Value.WaitAsync(ct);
        }
        return images![page - first];
    }

    private async Task<string[]> DrawAsync(string key, int first, int length, Func<Task<byte[]>> readPdf)
    {
        try
        {
            var clock = Stopwatch.StartNew();
            var output = await renderer.RunAsync(new { action = "pages", pdf = await readPdf(),
                pages = Enumerable.Range(first, length), preview = true }, CancellationToken.None, quick: true);
            var images = JsonSerializer.Deserialize<string[]>(output)!;
            pages.Set(key, images, new MemoryCacheEntryOptions
                { SlidingExpiration = IdlePages, Size = images.Sum(i => (long)i.Length * sizeof(char)) });
            log.LogInformation("Repractice preview drew {Count} pages in {ElapsedMs} ms", images.Length, clock.ElapsedMilliseconds);
            return images;
        }
        finally { drawing.TryRemove(key, out _); }
    }

    public void Dispose() => pages.Dispose();
}
