using System.Net;
using System.Net.Sockets;
using Exercita.Host.Worksheets;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Exercita.Service.Tests;

public sealed class DownloadConcurrencyTests
{
    [Fact]
    public async Task WaitingDownloadCancelsWithoutOpeningASecondConnection()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var storage = new WorksheetFiles(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Worksheets:Storage:Endpoint"] = $"http://{listener.LocalEndpoint}",
            ["Worksheets:Storage:AccessKey"] = Guid.NewGuid().ToString("N"),
            ["Worksheets:Storage:SecretKey"] = Guid.NewGuid().ToString("N"),
            ["Worksheets:Storage:Bucket"] = "fixture",
            ["Oss:DownloadConcurrency"] = "1"
        }).Build());
        Task ReadAsync(CancellationToken ct) => storage.Download("sheet.pdf").ExecuteAsync(new DefaultHttpContext { RequestAborted = ct });

        // Hold the first request at a real loopback socket before S3 responds.
        using var writing = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var first = ReadAsync(writing.Token);
        using var socket = await listener.AcceptTcpClientAsync(timeout.Token);
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var second = ReadAsync(waiting.Token);
        Assert.False(second.IsCompleted);
        waiting.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(timeout.Token));
        Assert.False(listener.Pending());
        Assert.False(first.IsCompleted);

        writing.Cancel();
        socket.Dispose();
        await Record.ExceptionAsync(() => first.WaitAsync(timeout.Token));
        timeout.Token.ThrowIfCancellationRequested();

        using var retry = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var third = ReadAsync(retry.Token);
        using var resumed = await listener.AcceptTcpClientAsync(timeout.Token);
        retry.Cancel();
        resumed.Dispose();
        await Record.ExceptionAsync(() => third.WaitAsync(timeout.Token));
        timeout.Token.ThrowIfCancellationRequested();
    }
}
