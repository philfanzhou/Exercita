using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Exercita.Database;
using Exercita.Database.Entities;
using Exercita.Host.Repractice;
using Exercita.Host.Worksheets;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static Exercita.Domain.Models.Practice;

namespace Exercita.Service.Tests;

public class RepracticeFlowTests
{
    public class FlowFactAttribute : FactAttribute
    {
        public FlowFactAttribute()
        {
            if (new[] { PostgresFactAttribute.Variable, "PRACTICE_TEST_RENDERER", "PRACTICE_TEST_S3" }
                .Any(k => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(k))))
                Skip = "Requires disposable PostgreSQL, a local practice bucket and the installed renderer.";
        }
    }

    private sealed class Partners(string student, Guid question) : HttpMessageHandler, IHttpClientFactory
    {
        private readonly Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        public bool Withdrawn;
        public List<LayoutEdit> LayoutAttempts { get; } = [];
        public List<(int Page, string Paper, string Photo)[]> Assessed { get; } = [];
        public HttpClient CreateClient(string name) => new(this, false);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
            if (path.EndsWith("/sources"))
                return Json(new { items = new[] { first, second }.Select(id => new Source(id, student, 2, 6,
                    question.ToString(), DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow, "addition")) });
            if (path.EndsWith("/printable"))
                return Json(new { success = true, data = new[] { new { id = question, question = Withdrawn ? null :
                    new Question(question, 2, 6, "2+2=?", "plain", [], [], 40, "v1", LayoutRevision: 123, Grade: 6) } } });
            if (path.EndsWith("/questions/print-layout"))
            {
                Assert.False(request.Headers.Contains("X-Worksheet-Reader"));
                Assert.Equal(new string('w', 32), request.Headers.GetValues("X-Worksheet-Layout").Single());
                var payload = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                var edit = Assert.Single(payload.EnumerateArray());
                Assert.Equal(new[] { "answerSpaceMm", "id", "layoutRevision", "pictureWidthsMm" },
                    edit.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
                LayoutAttempts.Add(edit.Deserialize<LayoutEdit>(JsonSerializerOptions.Web)!);
                if (LayoutAttempts.Count == 1) return new(HttpStatusCode.ServiceUnavailable);
                return Json(new { success = true, skipped = Array.Empty<Guid>() });
            }
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Assert.EndsWith("/assess", path);
            Assert.Equal(2, body.GetProperty("history").GetArrayLength());
            Assert.StartsWith("data:image/jpeg", body.GetProperty("pages")[0].GetProperty("paper").GetString());
            var pages = body.GetProperty("pages").EnumerateArray().Select(p => (p.GetProperty("page").GetInt32(),
                p.GetProperty("paper").GetString()!, p.GetProperty("photo").GetString()!)).ToArray();
            Assessed.Add(pages);
            return Json(new { runId = body.GetProperty("runId"), itemId = question, version = body.GetProperty("version"),
                parts = new[] { new Part("1", "3", "wrong") }, crops = new[] { new Crop(pages[^1].Item1, .1, .1, .2, .2) },
                answer = "4", solution = "2+2=4", cause = "addition", trend = "recurring" });
        }
    }

    [Fact]
    public async Task WorkerRetriesOnlyThePublishedLayoutFields()
    {
        var id = Guid.NewGuid();
        var key = new string('B', 64);
        using var partners = new Partners(Guid.NewGuid().ToString(), id);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["Repractice:PortalKey"] = new string('p', 32),
            ["Repractice:CatalogUrl"] = "https://fixture.invalid",
            ["Repractice:CatalogLayoutKey"] = new string('w', 32)
        }).Build();
        var name = Guid.NewGuid().ToString();
        await using var services = new ServiceCollection().AddSingleton<IConfiguration>(config)
            .AddSingleton<IHttpClientFactory>(partners).AddSingleton<WorksheetRenderer>()
            .AddScoped<Exercita.Host.IHomeworkPhotos, PhotoFixture>().AddScoped<PracticeProviders>().AddDbContext<HomeworkDbContext>(o => o.UseInMemoryDatabase(name))
            .BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomeworkDbContext>();
        var doc = new PracticeDocument { Kind = "layout", Due = DateTimeOffset.UtcNow };
        LayoutEdit[] edits = [new(id, 123, 0, new() { [key] = 34.5m })];
        doc.Write(edits);
        db.Add(doc);
        await db.SaveChangesAsync();
        var providers = scope.ServiceProvider.GetRequiredService<PracticeProviders>();
        Assert.True(providers.LayoutEnabled);
        await Assert.ThrowsAsync<HttpRequestException>(() => providers.SaveLayoutAsync(edits, default));
        using var worker = new PracticeWorker(services.GetRequiredService<IServiceScopeFactory>(), config, NullLogger<PracticeWorker>.Instance);
        await worker.StartAsync(default);
        try
        {
            for (var i = 0; i < 100 && await db.PracticeDocuments.AnyAsync(); i++) await Task.Delay(50);
            Assert.False(await db.PracticeDocuments.AnyAsync());
        }
        finally { await worker.StopAsync(default); }
        Assert.Equal(2, partners.LayoutAttempts.Count);
        Assert.All(partners.LayoutAttempts, edit =>
        {
            Assert.Equal(id, edit.Id);
            Assert.Equal(123, edit.LayoutRevision);
            Assert.Equal(0m, edit.AnswerSpaceMm);
            Assert.Equal(34.5m, edit.PictureWidthsMm[key]);
        });
    }

    [FlowFact]
    public async Task IndependentListsImmutablePaperQrReturnAndSharedReview()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        await using (var init = database.Context())
        {
            await DatabaseInitializer.InitializeAsync(init, Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);
        }
        var student = Guid.NewGuid().ToString();
        var q = Guid.NewGuid();
        using var partners = new Partners(student, q);
        var values = new Dictionary<string,string?> {
            ["Repractice:CatalogLayoutKey"] = new string('w', 32),
            ["Worksheets:Storage:Endpoint"] = Environment.GetEnvironmentVariable("PRACTICE_TEST_S3"),
            ["Worksheets:Storage:Bucket"] = "practice", ["Worksheets:Storage:AccessKey"] = "S3RVER",
            ["Worksheets:Storage:SecretKey"] = "S3RVER",
            ["Worksheets:RendererPath"] = Environment.GetEnvironmentVariable("PRACTICE_TEST_RENDERER")
        };
        foreach (var name in new[] { "Emenda","Portal","Tutor","Catalog" })
        {
            values["Repractice:" + name + "Url"] = "https://fixture.invalid";
            values["Repractice:" + name + "Key"] = new string('k',32);
        }
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        await using var services = new ServiceCollection().AddSingleton<IConfiguration>(config).AddMemoryCache()
            .AddSingleton<IHttpClientFactory>(partners).AddSingleton<WorksheetRenderer>().AddSingleton<PracticePreviews>().AddSingleton<WorksheetFiles>()
            .AddScoped<PracticeApi>().AddScoped<Exercita.Host.IHomeworkPhotos, Exercita.Host.HomeworkImages>().AddLogging().AddScoped<PracticeProviders>().AddScoped(_ => database.Context()).BuildServiceProvider();
        Scope actor = new(student, Guid.NewGuid().ToString(), true, [2], new());
        var other = actor with { ActorId = Guid.NewGuid().ToString() };
        var learner = actor with { Teacher = false, ActorId = "family" };
        async Task<JsonElement> Call(Scope who, string op, Input? input = null, int status = 200)
        {
            await using var lifetime = services.CreateAsyncScope();
            var result = await lifetime.ServiceProvider.GetRequiredService<PracticeApi>()
                .ExecuteAsync(op, who with { Body = input ?? new() }, default);
            Assert.Equal(status, ((IStatusCodeHttpResult)result).StatusCode);
            return JsonSerializer.SerializeToElement((result as IValueHttpResult)?.Value, JsonSerializerOptions.Web);
        }
        await Call(actor, "add", new() { Ids = [q,q] });
        Assert.Empty((await Call(other, "book")).GetProperty("lists").EnumerateArray());
        Assert.Empty((await Call(learner, "book")).GetProperty("lists").EnumerateArray());
        await Call(other, "add", new() { Ids = [q] });
        var saved = await Call(actor, "save", new() { Subject = 2, Version = 1, Items = [new(q,true,0)], Title = "Paper" });
        var version = saved.GetProperty("version").GetInt32();
        var preview = await Call(actor, "preview", new() { Subject = 2, Version = version });
        var id = preview.GetProperty("id").GetGuid();
        Assert.Equal(new[] { "count", "id", "questions" }, preview.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        var place = Assert.Single(preview.GetProperty("questions").EnumerateArray());
        Assert.Equal((q, 1, 1), (place.GetProperty("id").GetGuid(), place.GetProperty("start").GetInt32(), place.GetProperty("end").GetInt32()));
        Assert.Equal(id, (await Call(actor, "preview", new() { Subject = 2, Version = version })).GetProperty("id").GetGuid());
        Assert.Empty(partners.LayoutAttempts);
        var pagePreview = await Call(actor, "preview-page", new() { Id = id, Page = 1 });
        Assert.StartsWith("data:image/jpeg;base64,", pagePreview.GetProperty("image").GetString());
        var publish = new Input { Id = id, Subject = 2, Version = version };
        await Call(actor, "publish", publish);
        await Call(actor, "publish", publish);
        var edit = Assert.Single(partners.LayoutAttempts);
        Assert.Equal(q, edit.Id);
        Assert.Equal(0m, edit.AnswerSpaceMm);
        await using (var retry = database.Context())
        {
            var queued = await retry.PracticeDocuments.SingleAsync(x => x.Kind == "layout");
            queued.Due = DateTimeOffset.UtcNow;
            await retry.SaveChangesAsync();
        }
        Assert.Single((await Call(other, "book")).GetProperty("lists")[0].GetProperty("draft").GetProperty("items").EnumerateArray());
        Assert.Empty((await Call(learner, "recommend", new() { Subject = 2 })).EnumerateArray());
        // A second creator can explicitly accept the same overlap, then return the
        // canceled items to their own list without consuming the original assignment.
        await Call(other, "save", new() { Subject = 2, Version = 1, Items = [new(q,true,10)], Title = "Repeat" });
        var second = (await Call(other, "preview", new() { Subject = 2, Version = 2 })).GetProperty("id").GetGuid();
        var overlap = await Call(other, "publish", new() { Subject = 2, Version = 2, Id = second });
        Assert.Equal(q, overlap.GetProperty("duplicates")[0].GetGuid());
        Assert.Single(partners.LayoutAttempts);
        Assert.Single((await Call(learner, "tasks")).EnumerateArray());
        await Call(other, "publish", new() { Subject = 2, Version = 2, Id = second,
            Override = overlap.GetProperty("challenge").GetString() });
        Assert.Equal(10m, partners.LayoutAttempts[1].AnswerSpaceMm);
        var duplicate = (await Call(other, "tasks")).EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == second);
        await Call(other, "cancel", new() { Id = second, Version = duplicate.GetProperty("version").GetInt32() });
        Assert.Single((await Call(other, "book")).GetProperty("lists")[0].GetProperty("draft").GetProperty("items").EnumerateArray());
        await using (var check = database.Context())
        {
            var token = (await check.PracticeDocuments.SingleAsync(d => d.Id == id)).Read<Paper>().Locators[0];
            Assert.Equal(id, (await Call(learner, "resolve", new() { Token = token })).GetProperty("id").GetGuid());
            await Call(learner with { StudentId = Guid.NewGuid().ToString() }, "resolve", new() { Token = token }, 404);
        }
        partners.Withdrawn = true;
        var task = (await Call(learner, "detail", new() { Id = id })).GetProperty("summary");
        Assert.True(task.GetProperty("todo").GetBoolean());
        var before = task.GetProperty("version").GetInt32();
        await Call(other, "cancel", new() { Id = id, Version = before }, 403);
        await Call(learner with { StudentId = Guid.NewGuid().ToString() }, "detail", new() { Id = id }, 404);
        var files = services.GetRequiredService<WorksheetFiles>();
        try
        {
            var pdf = await files.ReadAsync(PracticeProviders.FileKey(id), default);
            var page = await services.GetRequiredService<WorksheetRenderer>().RunAsync(new { action = "pages", pdf, pages = new[] { 1 } }, default);
            var photo = Convert.FromBase64String(JsonSerializer.Deserialize<string[]>(page)![0].Split(',')[1]);
            // Blank sheets carry no page code: an added sheet, and one uploaded by mistake.
            async Task<byte[]> Sheet(int width) => await services.GetRequiredService<WorksheetRenderer>().RunAsync(
                new { action = "thumbnail", bytes = photo, width }, default);
            var sheet = await Sheet(60);
            var upload = await Call(learner, "upload", new() { Id = id, Version = before, Photo = sheet });
            Assert.True(upload.GetProperty("needsPage").GetBoolean());
            async Task<JsonElement> Send(Input input) => upload = await Call(learner, "upload", input);
            int Version() => upload.GetProperty("version").GetInt32();
            before = (await Call(learner, "detail", new() { Id = id })).GetProperty("summary").GetProperty("version").GetInt32();
            await Send(new() { Id = id, Version = before, Photo = sheet, Extra = true });
            await Send(new() { Id = id, Version = Version(), Photo = photo, Extra = true });
            await Send(new() { Id = id, Version = Version(), Photo = await Sheet(70), Extra = true });
            var photos = (await Call(learner, "detail", new() { Id = id })).GetProperty("photos").EnumerateArray()
                .Select(p => (p.GetProperty("page").GetInt32(), p.GetProperty("extra").GetBoolean())).ToArray();
            Assert.Equal([(1, false), (2, true), (3, true)], photos);
            await Call(actor, "remove-photo", new() { Id = id, Version = Version(), Page = 3 }, 403);
            await Call(learner, "remove-photo", new() { Id = id, Version = Version(), Page = 9 }, 404);
            upload = await Call(learner, "remove-photo", new() { Id = id, Version = Version(), Page = 3 });
            var submitted = await Call(learner, "submit", new() { Id = id, Version = upload.GetProperty("version").GetInt32() });
            Assert.True((await Call(other, "detail", new() { Id = id })).GetProperty("summary").GetProperty("todo").GetBoolean());
            await Call(other, "grade", new() { Id = id, Version = submitted.GetProperty("version").GetInt32() });
            using var worker = new PracticeWorker(services.GetRequiredService<IServiceScopeFactory>(), config, NullLogger<PracticeWorker>.Instance);
            await worker.StartAsync(default);
            for (int i=0; i<120; i++)
            {
                task = (await Call(actor, "detail", new() { Id = id })).GetProperty("summary");
                if (task.GetProperty("state").GetString() != Grading) break;
                await Task.Delay(250);
            }
            await worker.StopAsync(default);
            Assert.Equal(3, partners.LayoutAttempts.Count);
            Assert.Equal(0m, partners.LayoutAttempts[2].AnswerSpaceMm);
            await using (var check = database.Context())
                Assert.False(await check.PracticeDocuments.AnyAsync(x => x.Kind == "layout"));
            Assert.Equal(Review, task.GetProperty("state").GetString());
            // The added sheet is graded beside the page the question is printed on.
            var graded = partners.Assessed[0];
            Assert.Equal([1, 2], graded.Select(p => p.Page));
            Assert.Equal(graded[0].Paper, graded[1].Paper);
            Assert.NotEqual(graded[0].Photo, graded[1].Photo);
            var confirm = new Input { Id = id, Version = task.GetProperty("version").GetInt32() };
            var result = await Call(other, "confirm", confirm);
            await Call(learner, "confirm", confirm);
            Assert.All((await Call(actor, "tasks")).EnumerateArray(), x => Assert.False(x.GetProperty("todo").GetBoolean()));
            var historical = (await Call(learner, "book")).GetProperty("records")[0];
            Assert.False(historical.GetProperty("linked").GetBoolean());
            Assert.Equal(1, historical.GetProperty("stats").GetProperty("attempts").GetInt32());
            partners.Withdrawn = false;
            var stats = (await Call(learner, "book")).GetProperty("records")[0].GetProperty("stats");
            Assert.Equal(2, stats.GetProperty("original").GetInt32());
            Assert.Equal(1, stats.GetProperty("wrong").GetInt32());
            var correction = new Input { Id = id, ItemId = q, Version = result.GetProperty("version").GetInt32(),
                Edit = new Result([new("1","4","correct")], [], "4","addition","","") };
            await Call(learner, "edit", correction, 403);
            var edited = await Call(actor, "edit", correction);
            var current = edited.GetProperty("version").GetInt32();
            var proposal = (await Call(actor, "reanalyze", new() { Id = id, ItemId = q, Version = current }))
                .GetProperty("proposal").GetString();
            var adopt = new Input { Id = id, ItemId = q, Version = current, Proposal = proposal };
            await Call(other, "adopt", adopt, 409);
            await Call(actor, "adopt", adopt);
            var item = (await Call(learner, "history", new() { ItemId = q }))[0].GetProperty("item").GetProperty("result");
            Assert.Equal("correct", item.GetProperty("outcome").GetString());
            Assert.Equal("4", item.GetProperty("parts")[0].GetProperty("response").GetString());
            Assert.Empty((await Call(learner, "recommend", new() { Subject = 2 })).EnumerateArray());
        }
        finally
        {
            await files.DeleteAsync(PracticeProviders.FileKey(id), default);
            await files.DeleteAsync(PracticeProviders.FileKey(second), default);
        }
    }
}
