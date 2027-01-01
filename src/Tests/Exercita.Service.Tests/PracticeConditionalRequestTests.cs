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

    private sealed class Fixture : IAsyncDisposable
    {
        public HomeworkDbContext Db { get; }
        public NoCallHandler Handler { get; }
        public PracticeApi Api { get; }
        public ServiceProvider Services { get; }
        public MemoryCache Cache { get; }
        public Guid Student { get; }
        public Guid Actor { get; }
        public Guid PaperId { get; }
        public string Digest { get; } = new('d', 64);
        public string PhotoDigest { get; } = new('p', 64);

        private Fixture(HomeworkDbContext db, NoCallHandler handler, PracticeApi api,
            ServiceProvider services, MemoryCache cache, Guid student, Guid actor, Guid paperId)
        {
            Db = db;
            Handler = handler;
            Api = api;
            Services = services;
            Cache = cache;
            Student = student;
            Actor = actor;
            PaperId = paperId;
        }

        public static async Task<Fixture> CreateAsync()
        {
            var student = Guid.NewGuid();
            var actor = Guid.NewGuid();
            var paperId = Guid.NewGuid();
            var digest = new string('d', 64);
            var photoDigest = new string('p', 64);
            var options = new DbContextOptionsBuilder<HomeworkDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
            var db = new HomeworkDbContext(options);
            var doc = new PracticeDocument
            {
                Id = paperId, StudentId = student.ToString(), Subject = 2,
                Owner = "learner:" + student, Kind = "paper", State = Pending
            };
            doc.Write(new Paper
            {
                Id = paperId, Creator = "account:" + actor, Owner = "learner:" + student,
                Subject = 2, StudentId = student.ToString(), Digest = digest,
                Pages = new() { [1] = new Photo(Guid.NewGuid(), photoDigest) }
            });
            db.PracticeDocuments.Add(doc);
            await db.SaveChangesAsync();

            var handler = new NoCallHandler();
            var config = new ConfigurationBuilder().Build();
            var renderer = new WorksheetRenderer(config);
            var providers = new PracticeProviders(handler, config, renderer, new PhotoFixture(handler));
            // Worksheet storage is deliberately unregistered: the not-modified path must return before resolving it.
            var services = new ServiceCollection().AddLogging().BuildServiceProvider();
            var cache = new MemoryCache(new MemoryCacheOptions());
            var api = new PracticeApi(db, providers, renderer, services, cache);
            var fixture = new Fixture(db, handler, api, services, cache, student, actor, paperId);
            // Digest values are computed from the generated fixture instance's fields.
            return fixture;
        }

        public async Task<HttpContext> Call(string op, string? ifNoneMatch, int page,
            int subject = 2, int? bodySubject = null)
        {
            var http = new DefaultHttpContext { RequestServices = Services };
            if (ifNoneMatch != null) http.Request.Headers.IfNoneMatch = ifNoneMatch;
            var scope = new Scope(Student.ToString(), Actor.ToString(), false, [subject],
                new Input { Id = PaperId, Page = page, Subject = bodySubject ?? subject });
            var result = await Api.ExecuteAsync(op, scope, CancellationToken.None, http);
            await result.ExecuteAsync(http);
            return http;
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            Services.Dispose();
            Cache.Dispose();
        }
    }

    [Fact]
    public async Task FileAndPhotoMatchingEtagReturnNotModifiedWithoutStorageOrPhotoReads()
    {
        await using var fixture = await Fixture.CreateAsync();

        var file = await fixture.Call("file", $"\"{fixture.Digest}\"", 0);
        Assert.Equal(StatusCodes.Status304NotModified, file.Response.StatusCode);
        Assert.Equal($"\"{fixture.Digest}\"", file.Response.Headers.ETag.ToString());

        var photo = await fixture.Call("photo", $"\"{fixture.PhotoDigest}\"", 1);
        Assert.Equal(StatusCodes.Status304NotModified, photo.Response.StatusCode);
        Assert.Equal($"\"{fixture.PhotoDigest}\"", photo.Response.Headers.ETag.ToString());

        Assert.Equal(0, fixture.Handler.Calls);
    }

    [Fact]
    public async Task IfNoneMatchListWeakAndStarReturnNotModifiedForFileAndPhoto()
    {
        await using var fixture = await Fixture.CreateAsync();
        var fileHeaders = new[]
        {
            $"\"other\", \"{fixture.Digest}\"",
            $"W/\"{fixture.Digest}\"",
            "*"
        };
        foreach (var header in fileHeaders)
        {
            var file = await fixture.Call("file", header, 0);
            Assert.Equal(StatusCodes.Status304NotModified, file.Response.StatusCode);
            Assert.Equal($"\"{fixture.Digest}\"", file.Response.Headers.ETag.ToString());
        }
        var photoHeaders = new[]
        {
            $"\"other\", \"{fixture.PhotoDigest}\"",
            $"W/\"{fixture.PhotoDigest}\"",
            "*"
        };
        foreach (var header in photoHeaders)
        {
            var photo = await fixture.Call("photo", header, 1);
            Assert.Equal(StatusCodes.Status304NotModified, photo.Response.StatusCode);
            Assert.Equal($"\"{fixture.PhotoDigest}\"", photo.Response.Headers.ETag.ToString());
        }
        Assert.Equal(0, fixture.Handler.Calls);
    }

    [Fact]
    public async Task PublishEarlyReturnDoesNotBypassSubjectScopeCheck()
    {
        await using var fixture = await Fixture.CreateAsync();

        var http = await fixture.Call("publish", null, 0, subject: 2, bodySubject: 3);

        Assert.Equal(StatusCodes.Status403Forbidden, http.Response.StatusCode);
        Assert.Equal(0, fixture.Handler.Calls);
    }
}
