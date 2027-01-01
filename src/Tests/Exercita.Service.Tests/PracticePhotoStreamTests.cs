using System.Globalization;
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

public class PracticePhotoStreamTests
{
    private sealed class StubHandler(Func<HttpResponseMessage> respond) : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls;
        public HttpClient CreateClient(string name) => new(this, false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(respond());
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public HomeworkDbContext Db { get; }
        public PracticeApi Api { get; }
        public StubHandler Handler { get; }
        public ServiceProvider Services { get; }
        public MemoryCache Cache { get; }
        public Guid Student { get; }
        public Guid Actor { get; }
        public Guid PaperId { get; }
        public Guid Part { get; }
        public string PhotoDigest { get; } = new('p', 64);

        private Fixture(HomeworkDbContext db, PracticeApi api, StubHandler handler,
            ServiceProvider services, MemoryCache cache, Guid student, Guid actor, Guid paperId, Guid part)
        {
            Db = db;
            Api = api;
            Handler = handler;
            Services = services;
            Cache = cache;
            Student = student;
            Actor = actor;
            PaperId = paperId;
            Part = part;
        }

        public static async Task<Fixture> CreateAsync(Func<HttpResponseMessage> respond, double? timeoutSeconds = null)
        {
            var student = Guid.NewGuid();
            var actor = Guid.NewGuid();
            var paperId = Guid.NewGuid();
            var part = Guid.NewGuid();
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
                Subject = 2, StudentId = student.ToString(), Digest = new('d', 64),
                Pages = new() { [1] = new Photo(part, photoDigest) }
            });
            db.PracticeDocuments.Add(doc);
            await db.SaveChangesAsync();

            var handler = new StubHandler(respond);
            var values = new Dictionary<string, string?>
            {
                ["Repractice:StudentUrl"] = "https://student.invalid",
                ["Repractice:StudentKey"] = "student-key"
            };
            if (timeoutSeconds.HasValue)
                values["Repractice:PhotoCopyTimeoutSeconds"] = timeoutSeconds.Value.ToString(CultureInfo.InvariantCulture);
            var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
            var renderer = new WorksheetRenderer(config);
            var providers = new PracticeProviders(handler, config, renderer, new PhotoFixture(handler));
            var services = new ServiceCollection().AddLogging().BuildServiceProvider();
            var cache = new MemoryCache(new MemoryCacheOptions());
            var api = new PracticeApi(db, providers, renderer, services, cache);
            return new Fixture(db, api, handler, services, cache, student, actor, paperId, part);
        }

        public async Task<HttpContext> ExecutePhotoAsync(Stream body)
        {
            var http = new DefaultHttpContext { RequestServices = Services };
            http.Response.Body = body;
            var scope = new Scope(Student.ToString(), Actor.ToString(), false, [2],
                new Input { Id = PaperId, Page = 1 });
            var result = await Api.ExecuteAsync("photo", scope, CancellationToken.None, http);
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
    public async Task PhotoStreamsBytesWithValidatorAndCachePolicy()
    {
        var bytes = new byte[] { 255, 216, 1, 2, 3, 4 };
        await using var fixture = await Fixture.CreateAsync(() => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StreamContent(new MemoryStream(bytes, writable: false))
        });
        using var output = new MemoryStream();

        var http = await fixture.ExecutePhotoAsync(output);

        Assert.Equal(StatusCodes.Status200OK, http.Response.StatusCode);
        Assert.Equal("image/jpeg", http.Response.ContentType);
        Assert.Equal($"\"{fixture.PhotoDigest}\"", http.Response.Headers.ETag.ToString());
        Assert.Equal("private, max-age=0, must-revalidate", http.Response.Headers.CacheControl.ToString());
        Assert.Equal(bytes, output.ToArray());
        Assert.Equal(1, fixture.Handler.Calls);
    }

    [Fact]
    public async Task DeclaredPhotoLengthOverBudgetIsRejectedBeforeCopying()
    {
        await using var fixture = await Fixture.CreateAsync(() =>
        {
            var content = new StreamContent(Stream.Null);
            content.Headers.ContentLength = PracticeApi.MaxPhotoBytes + 1;
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content };
        });
        using var output = new MemoryStream();

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ExecutePhotoAsync(output));
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public async Task StreamedPhotoOverBudgetStopsWithinBudget()
    {
        await using var fixture = await Fixture.CreateAsync(() =>
        {
            var stream = new NonSeekableStream(PracticeApi.MaxPhotoBytes + 1024);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StreamContent(stream)
            };
        });
        using var output = new MemoryStream();

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ExecutePhotoAsync(output));
        Assert.InRange(output.Length, 1, PracticeApi.MaxPhotoBytes);
    }

    [Fact]
    public async Task SlowPhotoReadIsCancelledByCopyDeadline()
    {
        await using var fixture = await Fixture.CreateAsync(() => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StreamContent(new HangingStream())
        }, timeoutSeconds: 0.1);
        using var output = new MemoryStream();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => fixture.ExecutePhotoAsync(output).WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private sealed class NonSeekableStream(long remaining) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
            => ReadAsync(buffer.AsMemory(offset, count)).GetAwaiter().GetResult();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (remaining <= 0) return ValueTask.FromResult(0);
            var count = (int)Math.Min(buffer.Length, Math.Min(remaining, 64 * 1024));
            buffer.Span[..count].Fill(1);
            remaining -= count;
            return ValueTask.FromResult(count);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class HangingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
