using Exercita.Host.Worksheets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Exercita.Service.Tests;

public class WorksheetDownloadTests
{
    [Fact]
    public async Task DownloadForwardsFirstBytesBeforeS3CompletesAndKeepsFilename()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var firstWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var server = builder.Build();
        server.MapGet("/fixture/sheet", async (HttpContext context) =>
        {
            context.Response.ContentLength = 6;
            await context.Response.Body.WriteAsync("abc"u8.ToArray(), timeout.Token);
            await context.Response.Body.FlushAsync(timeout.Token);
            await firstWrite.Task.WaitAsync(timeout.Token);
            await context.Response.Body.WriteAsync("def"u8.ToArray(), timeout.Token);
        });
        await server.StartAsync(timeout.Token);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Worksheets:Storage:Endpoint"] = server.Urls.Single(),
            ["Worksheets:Storage:Bucket"] = "fixture",
            ["Worksheets:Storage:AccessKey"] = Guid.NewGuid().ToString("N"),
            ["Worksheets:Storage:SecretKey"] = Guid.NewGuid().ToString("N")
        }).Build();
        using var files = new WorksheetFiles(config);
        var http = new DefaultHttpContext { RequestServices = server.Services, RequestAborted = timeout.Token };
        using var output = new ObservedStream(firstWrite);
        http.Response.Body = output;
        await files.Download("sheet", "worksheet.pdf").ExecuteAsync(http);
        Assert.Equal("abcdef"u8.ToArray(), output.ToArray());
        Assert.Equal("application/pdf", http.Response.ContentType);
        Assert.Equal(6, http.Response.ContentLength);
        Assert.Contains("worksheet.pdf", http.Response.Headers.ContentDisposition.ToString());
        var verifiedInput = await files.ReadAsync("sheet", timeout.Token);
        Assert.Equal("abcdef"u8.ToArray(), verifiedInput);
    }

    private sealed class ObservedStream(TaskCompletionSource firstWrite) : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            if (!buffer.IsEmpty) firstWrite.TrySetResult();
            return base.WriteAsync(buffer, ct);
        }
    }
}
