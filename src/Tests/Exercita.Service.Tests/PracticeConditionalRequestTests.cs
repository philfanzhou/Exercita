using System.Net;
using Exercita.Database;
using Exercita.Database.Entities;
using Exercita.Host.Repractice;
using Exercita.Host.Worksheets;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using static Exercita.Domain.Models.Practice;

namespace Exercita.Service.Tests;

public class PracticeConditionalRequestTests
{
    private sealed class NoCallHandler : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls;
        public HttpClient CreateClient(string name) => new(this, false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            throw new InvalidOperationException("External call must not run for a matching ETag.");
        }
    }

    [Fact]
    public async Task FileAndPhotoMatchingEtagReturnNotModifiedWithoutStorageOrPhotoReads()
    {
        var student = Guid.NewGuid();
        var actor = Guid.NewGuid();
        var digest = new string('d', 64);
        var photoDigest = new string('p', 64);
        var part = Guid.NewGuid();
        var paperId = Guid.NewGuid();
        var options = new DbContextOptionsBuilder<HomeworkDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new HomeworkDbContext(options);
        var doc = new PracticeDocument
        {
            Id = paperId, StudentId = student.ToString(), Subject = 2,
            Owner = "learner:" + student, Kind = "paper", State = Pending
        };
        doc.Write(new Paper
        {
            Id = paperId, Creator = "account:" + actor, Owner = "learner:" + student, Subject = 2,
            StudentId = student.ToString(), Digest = digest,
            Pages = new() { [1] = new Photo(part, photoDigest) }
        });
        db.PracticeDocuments.Add(doc);
        await db.SaveChangesAsync();

        var handler = new NoCallHandler();
        var config = new ConfigurationBuilder().Build();
        var renderer = new WorksheetRenderer(config);
        var providers = new PracticeProviders(handler, config, renderer);
        // Worksheet storage is deliberately unregistered: the not-modified path must return before resolving it.
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var api = new PracticeApi(db, providers, renderer, services, cache);

        async Task<HttpContext> Call(string op, string ifNoneMatch, int page)
        {
            var http = new DefaultHttpContext { RequestServices = services };
            http.Request.Headers.IfNoneMatch = ifNoneMatch;
            var scope = new Scope(student.ToString(), actor.ToString(), false, [2],
                new Input { Id = paperId, Page = page });
            var result = await api.ExecuteAsync(op, scope, CancellationToken.None, http);
            await result.ExecuteAsync(http);
            return http;
        }

        var file = await Call("file", $"\"{digest}\"", 0);
        Assert.Equal(StatusCodes.Status304NotModified, file.Response.StatusCode);
        Assert.Equal($"\"{digest}\"", file.Response.Headers.ETag.ToString());

        var photo = await Call("photo", $"\"{photoDigest}\"", 1);
        Assert.Equal(StatusCodes.Status304NotModified, photo.Response.StatusCode);
        Assert.Equal($"\"{photoDigest}\"", photo.Response.Headers.ETag.ToString());

        Assert.Equal(0, handler.Calls);
    }
}
