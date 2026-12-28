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

    [Fact]
    public async Task MatchingEtagReturnsNotModifiedWithoutReadingStorage()
    {
        using var files = new WorksheetFiles(FixtureConfig());
        var etag = WorksheetFiles.EntityTag(Guid.NewGuid(), 6);
        var http = new DefaultHttpContext();
        http.Request.Headers.IfNoneMatch = etag.ToString();
        using var output = new MemoryStream();
        http.Response.Body = output;
        await files.Download("sheet", "worksheet.pdf", etag).ExecuteAsync(http);
        Assert.Equal(StatusCodes.Status304NotModified, http.Response.StatusCode);
        Assert.Equal(etag.ToString(), http.Response.Headers.ETag.ToString());
        Assert.Equal("private, max-age=0, must-revalidate", http.Response.Headers.CacheControl.ToString());
        Assert.Equal(0, output.Length);
    }

    [Theory]
    [InlineData("list")]
    [InlineData("weak")]
    [InlineData("star")]
    public async Task IfNoneMatchListWeakAndStarReturnNotModifiedWithoutReadingStorage(string kind)
    {
        using var files = new WorksheetFiles(FixtureConfig());
        var etag = WorksheetFiles.EntityTag(Guid.NewGuid(), 6);
        var header = kind switch
        {
            "list" => $"\"other\", {etag}",
            "weak" => $"W/{etag}",
            _ => "*"
        };
        var http = new DefaultHttpContext();
        http.Request.Headers.IfNoneMatch = header;
        using var output = new MemoryStream();
        http.Response.Body = output;
        await files.Download("sheet", "worksheet.pdf", etag).ExecuteAsync(http);
        Assert.Equal(StatusCodes.Status304NotModified, http.Response.StatusCode);
        Assert.Equal(etag.ToString(), http.Response.Headers.ETag.ToString());
        Assert.Equal("private, max-age=0, must-revalidate", http.Response.Headers.CacheControl.ToString());
        Assert.Equal(0, output.Length);
    }

    private static IConfiguration FixtureConfig() => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?>
        {
            ["Worksheets:Storage:Endpoint"] = "http://127.0.0.1:1",
            ["Worksheets:Storage:Bucket"] = "fixture",
            ["Worksheets:Storage:AccessKey"] = Guid.NewGuid().ToString("N"),
            ["Worksheets:Storage:SecretKey"] = Guid.NewGuid().ToString("N")
        }).Build();

    [Fact]
    public async Task StaleEtagReturnsObjectWithCurrentValidatorAndCachePolicy()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var server = builder.Build();
        server.MapGet("/fixture/sheet", async (HttpContext context) =>
        {
            context.Response.ContentLength = 6;
            await context.Response.Body.WriteAsync("abcdef"u8.ToArray(), timeout.Token);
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
        var etag = WorksheetFiles.EntityTag(Guid.NewGuid(), 6);
        var http = new DefaultHttpContext { RequestServices = server.Services, RequestAborted = timeout.Token };
        http.Request.Headers.IfNoneMatch = "\"stale\"";
        using var output = new MemoryStream();
        http.Response.Body = output;
        await files.Download("sheet", "worksheet.pdf", etag).ExecuteAsync(http);
        Assert.Equal(StatusCodes.Status200OK, http.Response.StatusCode);
        Assert.Equal(etag.ToString(), http.Response.Headers.ETag.ToString());
        Assert.Equal("private, max-age=0, must-revalidate", http.Response.Headers.CacheControl.ToString());
        Assert.Equal("abcdef"u8.ToArray(), output.ToArray());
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
