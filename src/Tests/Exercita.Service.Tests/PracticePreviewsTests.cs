using System.Text;
using Exercita.Domain.Models;
using Exercita.Host.Repractice;
using Exercita.Host.Worksheets;
using Microsoft.Extensions.Logging.Abstractions;

namespace Exercita.Service.Tests;

public sealed class PracticePreviewsTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);
    private readonly StubRenderer stub = new();
    private readonly PracticePreviews previews;

    public PracticePreviewsTests()
    {
        var config = stub.Configuration();
        previews = new(new WorksheetRenderer(config), config, NullLogger<PracticePreviews>.Instance);
    }

    private Task<byte[]> Layout(string title, int version, CancellationToken ct = default, string list = "list") =>
        previews.LayoutAsync(list, title, version, StubRenderer.Paper(title), ct);

    [Fact]
    public async Task TheSameContentIsLaidOutOnceForEveryReader()
    {
        stub.Hold();
        var readers = Enumerable.Range(0, 5).Select(_ => Layout("a", 1)).ToArray();
        await stub.StartedAsync(1);
        stub.Release();
        var results = await Task.WhenAll(readers).WaitAsync(Patience);
        Assert.Single(results.Distinct());
        Assert.Equal(["a"], stub.Runs);
    }

    [Fact]
    public async Task AReloadPicksUpTheLayoutItsFirstRequestStarted()
    {
        stub.Hold();
        using var gone = new CancellationTokenSource();
        var first = Layout("a", 1, gone.Token);
        await stub.StartedAsync(1);
        gone.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(Patience));
        stub.Release();
        await Layout("a", 1).WaitAsync(Patience);
        Assert.Equal(["a"], stub.Runs);
    }

    [Fact]
    public async Task NewerContentStopsTheLayoutItReplacesAndALateOlderRequestIsRefused()
    {
        stub.Hold();
        var old = Layout("a", 1);
        var other = Layout("x", 1, list: "another list");
        await stub.StartedAsync(2);
        var current = Layout("b", 2);
        await Assert.ThrowsAsync<PracticeConflict>(() => old.WaitAsync(Patience));
        await Assert.ThrowsAsync<PracticeConflict>(() => Layout("a", 1).WaitAsync(Patience));
        stub.Release();
        Assert.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes("pdf of b")),
            Encoding.UTF8.GetString(await current.WaitAsync(Patience)));
        await other.WaitAsync(Patience);
    }

    [Fact]
    public async Task AFailedLayoutIsNotHandedOutAgain()
    {
        // The stub cannot lay out a paper without questions.
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            previews.LayoutAsync("list", "a", 1, new { title = "broken" }, default).WaitAsync(Patience));
        for (var i = 0; ; i++)
        {
            // The failure is forgotten right after it was reported.
            try { await Layout("a", 1).WaitAsync(Patience); break; }
            catch (InvalidDataException) when (i < 50) { await Task.Delay(20); }
        }
    }

    [Fact]
    public async Task PagesAreDrawnInBatchesAndRereadFromMemory()
    {
        var reads = 0;
        Task<string> Page(int n) => previews.PageAsync("digest", n, 8, () =>
        {
            Interlocked.Increment(ref reads);
            return Task.FromResult(new byte[] { 1 });
        }, default);

        for (var round = 0; round < 2; round++)
            Assert.Equal(Enumerable.Range(1, 8).Select(n => "image-" + n),
                await Task.WhenAll(Enumerable.Range(1, 8).Select(Page)).WaitAsync(Patience));
        Assert.Equal(["pages", "pages"], stub.Runs);
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task AFullQueueRefusesLayoutsWhilePagesStillGetThrough()
    {
        var renderer = new WorksheetRenderer(stub.Configuration(
            ("Worksheets:LayoutConcurrency", "1"), ("Worksheets:LayoutQueue", "1")));
        stub.Hold();
        var running = renderer.RunAsync(StubRenderer.Paper("running"), default);
        await stub.StartedAsync(1);
        using var impatient = new CancellationTokenSource();
        var leaving = renderer.RunAsync(StubRenderer.Paper("leaving"), impatient.Token);
        await Assert.ThrowsAsync<RendererBusyException>(() => renderer.RunAsync(StubRenderer.Paper("refused"), default));

        await renderer.RunAsync(new { action = "pages", pages = new[] { 1 } }, default, quick: true).WaitAsync(Patience);

        // Whoever leaves the queue makes room in it.
        impatient.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaving.WaitAsync(Patience));
        var waiting = renderer.RunAsync(StubRenderer.Paper("waiting"), default);
        stub.Release();
        await Task.WhenAll(running, waiting).WaitAsync(Patience);
        Assert.Equal(["running", "pages", "waiting"], stub.Runs);
    }

    public void Dispose()
    {
        previews.Dispose();
        stub.Dispose();
    }
}
