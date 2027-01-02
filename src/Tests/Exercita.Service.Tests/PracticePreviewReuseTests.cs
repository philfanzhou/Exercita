using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Exercita.Database;
using Exercita.Database.Entities;
using Exercita.Host.Repractice;
using Exercita.Host.Worksheets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using static Exercita.Domain.Models.Practice;

namespace Exercita.Service.Tests;

/// <summary>Opening, reloading and editing a list against a real database, with a stub layout and object store.</summary>
public class PracticePreviewReuseTests
{
    private sealed class Partners(string student, Guid[] questions) : HttpMessageHandler, IHttpClientFactory
    {
        public string CatalogRevision = "v1";
        public HttpClient CreateClient(string name) => new(this, false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
            return Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("/sources")
                ? Json(new { items = questions.Select((q, i) => new Source(new Guid(i + 1, 0, 0, new byte[8]), student, 2, 6, q.ToString(),
                    DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow, null)) })
                : Json(new { success = true, data = questions.Select(q => new { id = q, question =
                    new Question(q, 2, 6, "2+2=?", "plain", [], [], 40, CatalogRevision) }) }));
        }
    }

    private sealed class Bench : IAsyncDisposable
    {
        public required PostgresDatabase Database { get; init; }
        public required ServiceProvider Services { get; init; }
        public required WebApplication Store { get; init; }
        public required ConcurrentDictionary<string, byte[]> Objects { get; init; }
        public required Partners Partners { get; init; }
        public required Scope Learner { get; init; }
        public required Guid[] Questions { get; init; }
        public StubRenderer Stub { get; init; } = new();

        public static async Task<Bench> CreateAsync()
        {
            var database = await PostgresDatabase.CreateAsync();
            await using (var init = database.Context())
                await DatabaseInitializer.InitializeAsync(init, NullLoggerFactory.Instance);
            var objects = new ConcurrentDictionary<string, byte[]>();
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var store = builder.Build();
            store.Run(async http =>
            {
                var key = http.Request.Path.Value!;
                if (HttpMethods.IsPut(http.Request.Method))
                {
                    using var body = new MemoryStream();
                    await http.Request.Body.CopyToAsync(body);
                    objects[key] = body.ToArray();
                }
                else if (objects.TryGetValue(key, out var bytes))
                {
                    http.Response.ContentLength = bytes.Length;
                    await http.Response.Body.WriteAsync(bytes);
                }
                else http.Response.StatusCode = 404;
            });
            await store.StartAsync();
            var student = Guid.NewGuid().ToString();
            Guid[] questions = [Guid.NewGuid(), Guid.NewGuid()];
            var partners = new Partners(student, questions);
            var bench = new Bench
            {
                Database = database, Store = store, Objects = objects, Partners = partners, Questions = questions,
                Learner = new(student, "family", false, [2], new()), Services = null!
            };
            var config = bench.Stub.Configuration(
                ("Worksheets:Storage:Endpoint", store.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
                    .Features.Get<IServerAddressesFeature>()!.Addresses.Single()),
                ("Worksheets:Storage:Bucket", "practice"), ("Worksheets:Storage:AccessKey", "stub"), ("Worksheets:Storage:SecretKey", "stub"),
                ("Repractice:EmendaUrl", "https://fixture.invalid"), ("Repractice:EmendaKey", new string('k', 32)),
                ("Repractice:CatalogUrl", "https://fixture.invalid"), ("Repractice:CatalogKey", new string('k', 32)));
            var services = new ServiceCollection().AddSingleton(config).AddMemoryCache().AddLogging()
                .AddSingleton<IHttpClientFactory>(partners).AddSingleton<WorksheetRenderer>().AddSingleton<PracticePreviews>()
                .AddSingleton<WorksheetFiles>().AddScoped<Exercita.Host.IHomeworkPhotos, PhotoFixture>()
                .AddScoped<PracticeProviders>().AddScoped<PracticeApi>().AddScoped(_ => database.Context()).BuildServiceProvider();
            return new Bench
            {
                Database = database, Store = store, Objects = objects, Partners = partners, Questions = questions,
                Learner = bench.Learner, Services = services, Stub = bench.Stub
            };
        }

        public async Task<JsonElement> Call(string op, Input? input = null, int status = 200, Scope? who = null)
        {
            await using var lifetime = Services.CreateAsyncScope();
            try
            {
                var result = await lifetime.ServiceProvider.GetRequiredService<PracticeApi>()
                    .ExecuteAsync(op, (who ?? Learner) with { Body = input ?? new() }, default).WaitAsync(TimeSpan.FromSeconds(30));
                Assert.Equal(status, ((IStatusCodeHttpResult)result).StatusCode);
                return JsonSerializer.SerializeToElement((result as IValueHttpResult)?.Value, JsonSerializerOptions.Web);
            }
            catch (Exercita.Domain.Models.PracticeConflict) when (status == 409) { return default; }
        }

        public async Task<int> Save(int version, string title, params Choice[] items) =>
            (await Call("save", new() { Subject = 2, Version = version, Title = title, Items = [.. items] })).GetProperty("version").GetInt32();

        public async Task<Guid> Preview(int version, Scope? who = null) =>
            (await Call("preview", new() { Subject = 2, Version = version }, who: who)).GetProperty("id").GetGuid();

        public async ValueTask DisposeAsync()
        {
            await Services.DisposeAsync();
            await Store.DisposeAsync();
            await Database.DisposeAsync();
            Stub.Dispose();
        }
    }

    [PostgresFact]
    public async Task ReopeningAListReusesItsPreviewUntilWhatIsPrintedChanges()
    {
        await using var bench = await Bench.CreateAsync();
        var (a, b) = (bench.Questions[0], bench.Questions[1]);
        await bench.Call("add", new() { Ids = [a, b] });
        var version = await bench.Save(1, "Paper", new(a, true), new(b, true));

        var first = await bench.Call("preview", new() { Subject = 2, Version = version });
        var id = first.GetProperty("id").GetGuid();
        Assert.Equal([(a, 1, 1), (b, 2, 2)], first.GetProperty("questions").EnumerateArray().Select(x =>
            (x.GetProperty("id").GetGuid(), x.GetProperty("start").GetInt32(), x.GetProperty("end").GetInt32())));
        Assert.Equal(id, await bench.Preview(version));
        // Saved again without a change, as the composer does for a suggested title.
        version = await bench.Save(version, "Paper", new(a, true), new(b, true));
        Assert.Equal(id, await bench.Preview(version));
        Assert.Single(bench.Stub.Runs);

        // Another order is another paper. Going back finds the first one again.
        version = await bench.Save(version, "Paper", new(b, true), new(a, true));
        var swapped = await bench.Call("preview", new() { Subject = 2, Version = version });
        Assert.NotEqual(id, swapped.GetProperty("id").GetGuid());
        Assert.Equal(b, swapped.GetProperty("questions")[0].GetProperty("id").GetGuid());
        version = await bench.Save(version, "Paper", new(a, true), new(b, true));
        Assert.Equal(id, await bench.Preview(version));
        Assert.Equal(2, bench.Stub.Runs.Length);

        // Another family member has to approve a preview of their own; a catalog correction invalidates all.
        Assert.NotEqual(id, await bench.Preview(version, bench.Learner with { ActorId = "other" }));
        bench.Partners.CatalogRevision = "v2";
        Assert.NotEqual(id, await bench.Preview(version));

        // The reused preview can still be read and is refused for publication once the catalog moved on.
        Assert.Equal("image-2", (await bench.Call("preview-page", new() { Id = id, Page = 2 })).GetProperty("image").GetString());
        await bench.Call("publish", new() { Id = id, Subject = 2, Version = version }, 409);
    }

    [PostgresFact]
    public async Task AnExpiringOrLostPreviewIsNotReused()
    {
        await using var bench = await Bench.CreateAsync();
        await bench.Call("add", new() { Ids = bench.Questions });
        var version = await bench.Save(1, "Paper", new Choice(bench.Questions[0], true));
        var id = await bench.Preview(version);
        await bench.Database.SqlAsync("UPDATE homework_practice SET due = now() + interval '1 minute' WHERE kind='preview'");
        var next = await bench.Preview(version);
        Assert.NotEqual(id, next);
        // Without its file a preview would fail on every page, however often the reader retries.
        bench.Objects.Clear();
        Assert.NotEqual(next, await bench.Preview(version));
    }

    [PostgresFact]
    public async Task ALayoutUnderWayBlocksNeitherEditsNorASecondRequestForIt()
    {
        await using var bench = await Bench.CreateAsync();
        var (a, b) = (bench.Questions[0], bench.Questions[1]);
        await bench.Call("add", new() { Ids = [a, b] });
        var version = await bench.Save(1, "Paper", new(a, true), new(b, true));
        bench.Stub.Hold();
        var reads = new[] { bench.Preview(version), bench.Preview(version), bench.Preview(version) };
        await bench.Stub.StartedAsync(1);

        // Saving used to wait for the learner's lock until the layout was finished.
        var outdated = bench.Call("preview", new() { Subject = 2, Version = version }, 409);
        version = await bench.Save(version, "Paper 2", new(a, true), new(b, true));
        bench.Stub.Release();

        // The list moved on, so nobody is handed the old paper.
        foreach (var read in reads) await Assert.ThrowsAsync<Exercita.Domain.Models.PracticeConflict>(() => read);
        await outdated;
        await using (var db = bench.Database.Context())
            Assert.False(await db.PracticeDocuments.AnyAsync(d => d.Kind == "preview"));

        var ids = await Task.WhenAll(bench.Preview(version), bench.Preview(version), bench.Preview(version));
        Assert.Single(ids.Distinct());
        Assert.Equal(["Paper", "Paper 2"], bench.Stub.Runs);
        Assert.Single(bench.Objects);
    }
}
