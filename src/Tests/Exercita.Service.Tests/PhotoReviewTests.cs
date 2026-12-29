using System.Net;
using System.Text.Json;
using Exercita.Database;
using Exercita.Database.Entities;
using Exercita.Database.Repositories;
using Exercita.Domain.Repositories;
using Exercita.Domain.Services;
using Exercita.Host.PhotoReviews;
using Exercita.Host.Worksheets;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using static Exercita.Host.PhotoReviews.HomeworkReview;

namespace Exercita.Service.Tests;

public sealed class PhotoReviewTests
{
    [Fact]
    public void EnforceAnswerAndGradingPolicy()
    {
        var a = new Answer("2a", "correct", .25, .5, .1, .1);
        ValidateAnswers([a], null);
        ValidateAnswers([a with { Judgement = "unclear" }], null);
        ValidateAnswers([], "promptOnly");
        var typo = a with { Judgement = "wrong", Hint = "Units", Target = new Target(.28, .52, .02, .03) };
        ValidateAnswers([typo], null);
        var gap = typo with { Judgement = "incomplete", Target = null, Anchor = typo.Target, Relation = "before" };
        ValidateAnswers([gap], null);
        Assert.Throws<ReviewConflict>(() => ValidateAnswers([gap with { Relation = null }], null));
        Assert.Throws<ReviewConflict>(() => ValidateAnswers([gap with { Target = typo.Target }], null));
        Assert.Throws<ReviewConflict>(() => ValidateAnswers([gap with { Targets = [] }], null));
        Assert.Throws<ReviewConflict>(() => ValidateAnswers([gap with { Relation = "left" }], null));
        Assert.Throws<ReviewConflict>(() => ValidateAnswers([gap with { Judgement = "wrong" }], null));
        ValidateAnswers([typo with { TargetKind = "word", Hint = new string('x', 60) }], null);
        Assert.Throws<ReviewConflict>(() => ValidateAnswers([typo with { TargetKind = "insertion" }], null));
        Assert.Throws<ReviewConflict>(() => ValidateAnswers([typo with { Hint = new string('x', 61) }], null));
        Assert.Throws<ReviewConflict>(() => ValidateAnswers([typo with { TargetKind = "word", Target = null }], null));
        Assert.Throws<ReviewConflict>(() => ValidateAnswers([typo with { Judgement = "missing" }], null));
        Assert.Throws<ReviewConflict>(() => ValidateAnswers([typo with { Target = new Target(.9, .9, .02, .01) }], null));
        Assert.Throws<ReviewConflict>(() => ValidateAnswers([typo, a], null));
        Assert.Throws<ReviewConflict>(() => ValidateAnswers([], null));
        Assert.Throws<ReviewConflict>(() => ValidateAnswers([a with { Hint = "great" }], null));
        Assert.Throws<ReviewConflict>(() => ValidateAnswers([a with { X = .95 }], null));
        foreach (var judgement in new[] { "wrong", "incomplete", "missing" })
        {
            Assert.Throws<ReviewConflict>(() => ValidateAnswers([a with { Judgement = judgement }], null));
            ValidateAnswers([a with { Judgement = judgement, Hint = "Check units" }], null);
        }
        HomeworkDomainService.ValidateReviewGrade("Points", 60, 59.5m);
        HomeworkDomainService.ValidateReviewGrade("Percentage", null, 100);
        HomeworkDomainService.ValidateReviewGrade("CommentOnly", null, null);
        Assert.Throws<HomeworkValidationException>(() => HomeworkDomainService.ValidateReviewGrade("CommentOnly", null, 0));
        Assert.Throws<HomeworkValidationException>(() => HomeworkDomainService.ValidateReviewGrade("Percentage", null, 101));
        Assert.Throws<HomeworkValidationException>(() => HomeworkDomainService.ValidateReviewGrade("Points", 60, 61));
    }

    [Fact]
    public void NewPreviewsInvalidateOldTokensAndCannotCrossGrants()
    {
        using var drafts = new ReviewDrafts();
        var old = drafts.SetPreview("original", 1, "old");
        var current = drafts.SetPreview("original", 1, "current");
        Assert.Throws<ReviewConflict>(() => drafts.Latest<string>("original", 1, old));
        Assert.Throws<ReviewConflict>(() => drafts.Latest<string>("other", 1, current));
        Assert.Equal("current", drafts.Latest<string>("original", 1, current));
    }

    public sealed class ReviewFactAttribute : FactAttribute
    {
        public ReviewFactAttribute()
        {
            if (new[] { PostgresFactAttribute.Variable, "PRACTICE_TEST_RENDERER" }
                .Any(k => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(k))))
                Skip = "Requires disposable PostgreSQL and the installed renderer.";
        }
    }

    private sealed class Photos : HttpMessageHandler, IHttpClientFactory
    {
        public byte[] Image { get; set; } = [];
        public HttpClient CreateClient(string name) => new(this, false) { BaseAddress = new Uri("http://photos.invalid") };
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Image) });
    }

    private sealed class RejectReview(HomeworkDbContext db) : IUnitOfWork
    {
        public async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            var saved = await db.SaveChangesAsync(cancellationToken);
            if (db.HomeworkProcessLogs.Local.Count > 0) throw new InvalidOperationException("Simulated failure.");
            return saved;
        }

        public Task LockDailySubmissionAsync(Guid homeworkId, Guid studentId, DateOnly day,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    [Fact]
    public void NearbyAnswerOrOneLargeBoxDoesNotCoverAnEntireColumn()
    {
        var run = new Signal("rows", new(.1, .5, .7, .48), [.6, .65, .7, .75, .8, .85]);
        Assert.False(run.IsRepresentedBy([new(.09, .51, .03, .04)]));
        Assert.False(run.IsRepresentedBy([new(.2, .55, .5, .4)]));
        Assert.False(run.IsRepresentedBy(Enumerable.Repeat(new Target(.2, .575, .1, .05), 6)));
        Assert.False(run.IsRepresentedBy(Enumerable.Range(0, 6).Select(i => new Target(.795, .59 + i * .05, .1, .02))));
        Assert.True(run.IsRepresentedBy(Enumerable.Range(0, 6).Select(i => new Target(.2, .59 + i * .05, .1, .02))));
    }

    [Fact]
    public void InspectTheWholeMissingColumnOnlyWhenTheOppositeColumnIsPopulated()
    {
        var run = new Signal("ruled", new(.2, .2, .22, .2), [.24, .28, .32, .36]);
        Target[] right = [new(.7, .1, .1, .02), new(.7, .2, .1, .02), new(.6, .3, .1, .02)];
        var left = new Target(.2, .8, .1, .02);
        Assert.Equal(new Target(0, 0, .5, 1), run.InspectionArea(right));
        Assert.True(run.InspectionArea([.. right, left]).Height < 1);
        Assert.True(run.InspectionArea(right[..2]).Height < 1);
        Assert.True((run with { Kind = "rows" }).InspectionArea(right).Height < 1);
        Assert.Equal(new Target(.5, 0, .5, 1), (run with { Box = right[0] })
            .InspectionArea([left, left with { Y = .3 }, left with { Y = .4 }]));
    }

    [ReviewFact]
    public async Task ValidateEveryPhotoAndRollbackBeforePublishingAsync()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        var student = Guid.NewGuid();
        var actor = Guid.NewGuid();
        var grant = Guid.NewGuid();
        var id = Guid.NewGuid();
        var paths = Enumerable.Range(1, 9).Select(_ => $"uploads/homework/{id}/{student}/{Guid.NewGuid():N}.jpg").ToList();
        await using (var db = database.Context())
        {
            await DatabaseInitializer.InitializeAsync(db, NullLoggerFactory.Instance);
            db.Homeworks.Add(new HomeworkEntity { Id = id, StudentId = student.ToString(), Status = 2, Subject = 5,
                TeacherId = actor, Title = "Test", GradingType = "CommentOnly" });
            db.HomeworkDetails.Add(new HomeworkDetailEntity { HomeworkId = id, ImagePaths = paths,
                SubmittedAt = DateTimeOffset.Parse("2026-01-01T16:01:00Z") });
            await db.SaveChangesAsync();
        }
        using var photos = new Photos();
        using var drafts = new ReviewDrafts();
        var renderer = new WorksheetRenderer(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Worksheets:RendererPath"] = Environment.GetEnvironmentVariable("PRACTICE_TEST_RENDERER") }).Build());
        async Task<JsonElement> Run(string operation, Input input, int subject = 5, bool fail = false)
        {
            await using var db = database.Context();
            var domain = new HomeworkDomainService(new HomeworkRepository(db), new HomeworkDetailRepository(db),
                new HomeworkProcessLogRepository(db), new HomeworkDailySubmissionRepository(db),
                fail ? new RejectReview(db) : new UnitOfWork(db),
                NullLogger<HomeworkDomainService>.Instance, new HomeworkAnnotationRepository(db));
            var service = new HomeworkReview(db, domain, renderer, drafts, photos);
            var result = await service.ExecuteAsync(new Scope(actor, student, grant, [subject], operation == "submit", input),
                operation, default);
            return result is IValueHttpResult response
                ? JsonSerializer.SerializeToElement(response.Value, JsonSerializerOptions.Web) : default;
        }
        Assert.Equal(JsonValueKind.Undefined, (await Run("context", new Input(id), 4)).ValueKind);
        var context = await Run("context", new Input(Subject: 5, SubmittedOn: new DateOnly(2026, 1, 2)));
        var data = context.GetProperty("data");
        Assert.Contains("ruoyu-homework-review", data.GetProperty("skill").GetString());
        photos.Image = context.GetProperty("images")[0].GetBytesFromBase64();
        var start = new Input(id, Snapshot: data.GetProperty("snapshot").GetString());
        var tokens = new List<Guid>();
        for (var i = 1; i <= paths.Count; i++)
        {
            var page = (await Run("page", start with { Position = i })).GetProperty("data");
            var input = start with { PageToken = page.GetProperty("pageToken").GetGuid(),
                Answers = data.GetProperty("example").Deserialize<Answer[]>(JsonSerializerOptions.Web) };
            if (i == 9)
            {
                var crop = await Run("page", start with { Position = i, Crop = new Target(.3, .3, .3, .5) });
                Assert.Single(crop.GetProperty("images").EnumerateArray());
                var other = (await Run("page", start with { Position = 8 })).GetProperty("data");
                var top = new Target(.44, .19, .08, .13);
                var bottom = new Target(.44, .65, .08, .13);
                Reading[] readings = [
                    new("1", "1", "attempted", top, "8"),
                    new("2", "2", "attempted", bottom, "10", Material: [other.GetProperty("pageToken").GetGuid()]),
                    new("work", "2", "attempted", bottom, "10"),
                    new("extra", "3", "excluded", top, ScopeProof: "Only 1 and 2")
                ];
                var line = new[] { 1, 2, 4, 5 }.Select(n => new Reading(n.ToString(), n.ToString(),
                    "attempted", new(.2, .1 * n, .08, .03), "A")).ToArray();
                var skipped = (await Run("preview", input with { CheckOnly = true, Readings = line,
                    Regions = [], Answers = line.Select(p => new Answer(p.Ref, "correct")).ToArray() })).GetProperty("data");
                Assert.Equal("3", skipped.GetProperty("coverage").GetProperty("gaps")[0].GetProperty("missing")[0].GetString());
                var inventory = input with { CheckOnly = true, Readings = [readings[0]],
                    Regions = [new("col", new(0, 0, 1, 1), "Two numbered rows", ["1", "2"])],
                    Answers = [new("1", "correct")] };
                var partial = (await Run("preview", inventory)).GetProperty("data");
                Assert.False(partial.GetProperty("ready").GetBoolean());
                var missing = partial.GetProperty("coverage").GetProperty("gaps")[0];
                Assert.Equal("2", missing.GetProperty("missing")[0].GetString());
                var delta = input with { DraftToken = partial.GetProperty("draftToken").GetGuid(),
                    CheckOnly = true, Repair = true, Readings = [readings[1]], Answers = [new("2", "correct")] };
                await Assert.ThrowsAsync<ReviewConflict>(() => Run("preview", delta with { Readings = [readings[0]] }));
                await Assert.ThrowsAsync<ReviewConflict>(() => Run("preview", delta with { Readings = [],
                    Answers = [], Resolutions = [new("col", "noResponse", "Ignore")] }));
                await Assert.ThrowsAsync<ReviewConflict>(() => Run("preview", delta with
                    { Readings = [readings[1] with { Box = top }] }));
                await Assert.ThrowsAsync<ReviewConflict>(() => Run("preview", input with { DraftToken = delta.DraftToken, Answers = [] }));
                var repaired = (await Run("preview", delta)).GetProperty("data");
                Assert.True(repaired.GetProperty("ready").GetBoolean());
                Assert.Equal("complete", repaired.GetProperty("coverage").GetProperty("status").GetString());
                var final = (await Run("preview", input with { DraftToken = repaired.GetProperty("draftToken").GetGuid(),
                    Answers = [] })).GetProperty("data");
                Assert.Equal(2, final.GetProperty("checks").GetInt32());
                var blank = (await Run("preview", input with { CheckOnly = true, Regions = [], Answers = [] })).GetProperty("data");
                Assert.False(blank.GetProperty("ready").GetBoolean());
                var emptyId = blank.GetProperty("coverage").GetProperty("gaps")[0].GetProperty("id").GetString()!;
                Assert.Equal("$page", emptyId);
                Assert.Equal(1, blank.GetProperty("coverage").GetProperty("gaps")[0].GetProperty("box").GetProperty("height").GetDouble());
                var unresolved = (await Run("preview", input with { Repair = true, CheckOnly = true, Answers = [],
                    DraftToken = blank.GetProperty("draftToken").GetGuid(), Resolutions = [new(emptyId, "pending", "Unreadable")] })).GetProperty("data");
                Assert.Equal("pending", unresolved.GetProperty("coverage").GetProperty("status").GetString());
                var prep = input with { Readings = readings, Answers = null };
                var draft = (await Run("prepare", prep)).GetProperty("data");
                var decision = new Answer("2", "wrong", Hint: "Check subtraction.", Correction: "4",
                    Reason: "Subtract.", Basis: new("quantity", "Subtract.", "7 minus 3", Calculation: new(7, "-", 3, 4)));
                var consequence = decision with { Ref = "work", Follows = "2", Hint = null };
                Answer good = new("1", "correct");
                var graded = input with { DraftToken = draft.GetProperty("draftToken").GetGuid(),
                    Answers = [good, decision, consequence] };
                await Assert.ThrowsAsync<ReviewConflict>(() => Run("preview", graded with
                    { PageToken = other.GetProperty("pageToken").GetGuid() }));
                await Assert.ThrowsAsync<ReviewConflict>(() => Run("preview", graded with { Answers = [good] }));
                await Assert.ThrowsAsync<ReviewConflict>(() => Run("preview", graded with
                    { Answers = [good, decision with { Follows = "work" }, consequence] }));
                var invalid = decision with { Correction = "10", Basis = new("quantity", "wrong",
                    Calculation: new(7, "-", 3, 5)) };
                var checkOnly = (await Run("preview", graded with { CheckOnly = true,
                    Answers = [good, invalid, consequence] })).GetProperty("data");
                Assert.False(checkOnly.GetProperty("ready").GetBoolean());
                Assert.Equal(3, checkOnly.GetProperty("issues").GetArrayLength());
                await Assert.ThrowsAsync<ReviewConflict>(() => Run("preview", prep with
                {
                    Readings = [new("2", "2", "attempted", bottom, "5 min")],
                    Answers = [decision with { Correction = "300 s" }]
                }));
                await Assert.ThrowsAsync<ReviewConflict>(() => Run("preview", prep with
                {
                    Readings = [new("2", "2", "required", bottom, State: "blank_answer_line")],
                    Answers = [decision with { Judgement = "missing" }]
                }));
                var pending = await Run("prepare", prep with
                {
                    Readings = [new("2", "2", "attempted", bottom, "met", Fragments: [new("insertion", bottom)])]
                });
                Assert.Equal("pending", pending.GetProperty("data").GetProperty("positions")[0]
                    .GetProperty("reading").GetProperty("state").GetString());
                input = graded;
            }
            var preview = (await Run("preview", input)).GetProperty("data");
            Assert.Equal(960, page.GetProperty("width").GetInt32());
            Assert.Equal(2, preview.GetProperty("placements").GetArrayLength());
            var first = preview.GetProperty("previewToken").GetGuid();
            if (i == 1)
            {
                var change = input.Answers![1] with { Hint = "Subtract", Target = new Target(.47, .68, .01, .04) };
                var patch = input with { BasePreviewToken = first, Answers = [change] };
                await Assert.ThrowsAsync<ReviewConflict>(() => Run("preview", patch with { Answers = [change with { Ref = "unknown" }] }));
                preview = (await Run("preview", patch)).GetProperty("data");
                Assert.Equal(1, preview.GetProperty("checks").GetInt32());
                Assert.Equal(1, preview.GetProperty("crosses").GetInt32());
                await Assert.ThrowsAsync<ReviewConflict>(() => Run("preview", patch));
            }
            if (i == 2)
            {
                var group = input.Answers![1] with
                {
                    Judgement = "incomplete", TargetKind = "insertion", Target = null,
                    Targets = [new(Anchor: new Target(.439, .67, .017, .04), Relation: "above"),
                               new(Anchor: new Target(.478, .68, .02, .06), Relation: "after")]
                };
                var patch = input with { BasePreviewToken = first, Answers = [group] };
                var result = await Run("preview", patch);
                preview = result.GetProperty("data");
                var placement = preview.GetProperty("placements")[1];
                Assert.Equal(2, placement.GetProperty("resolvedTargets").GetArrayLength());
                Assert.Contains("expanded", placement.GetProperty("flags").EnumerateArray().Select(f => f.GetString()));
                Assert.Equal(1, preview.GetProperty("crosses").GetInt32());
            }
            tokens.Add(preview.GetProperty("previewToken").GetGuid());
        }
        var ready = start with { PreviewTokens = tokens.ToArray(), Comment = "Check subtraction." };
        await Assert.ThrowsAsync<ReviewConflict>(() => Run("validate", ready with { PreviewTokens = tokens[..8].ToArray() }));
        await Assert.ThrowsAsync<ReviewConflict>(() => Run("validate", ready with { PreviewTokens = tokens.AsEnumerable().Reverse().ToArray() }));
        await Assert.ThrowsAsync<HomeworkValidationException>(() => Run("validate", ready with { GradeValue = 0 }));
        var valid = (await Run("validate", ready)).GetProperty("data");
        var publish = start with { ValidationToken = valid.GetProperty("validationToken").GetGuid() };
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Run("submit", publish, fail: true));
        Assert.Equal("Simulated failure.", failure.Message);
        Assert.Equal(0L, await database.ScalarAsync<long>("SELECT COUNT(*) FROM homework_annotation"));
        var receipt = (await Run("submit", publish)).GetProperty("data");
        Assert.True(receipt.GetProperty("verified").GetBoolean());
        Assert.Equal(9L, await database.ScalarAsync<long>("SELECT COUNT(*) FROM homework_annotation"));
        Assert.Equal(9L, await database.ScalarAsync<long>("SELECT COUNT(*) FROM homework_annotation WHERE document_json->'reviewEvidence'->1->>'correction' = '4'"));
        Assert.Equal(1L, await database.ScalarAsync<long>(
            "SELECT COUNT(*) FROM homework_annotation WHERE jsonb_array_length(document_json->'reviewEvidence'->1->'resolvedTargets') = 2"));
        Assert.Equal(3, await database.ScalarAsync<int>("SELECT status FROM homework"));
        var replay = (await Run("submit", publish)).GetProperty("data");
        Assert.True(replay.GetProperty("replayed").GetBoolean());
        var current = (await Run("context", new Input(id))).GetProperty("data");
        var baseline = current.GetProperty("pages");
        Assert.True(baseline[8].GetProperty("complete").GetBoolean());
        Assert.Equal(1L, await database.ScalarAsync<long>(
            "SELECT COUNT(*) FROM homework_annotation WHERE document_json->'reviewEvidence'->1->'evidence'->'consequences'->0->'position'->'reading'->>'ref'='work'"));
        var revision = new Input(id, Snapshot: current.GetProperty("snapshot").GetString(),
            Mode: "revision", ReplaceExisting: true, ConfirmSummary: true, ChangedPages: [2], Comment: "Correction.");
        var photo = (await Run("page", revision with { Position = 2 })).GetProperty("data");
        var items = data.GetProperty("example").Deserialize<Answer[]>(JsonSerializerOptions.Web)!;
        var changePage = revision with { BaseEditToken = baseline[1].GetProperty("editToken").GetGuid(),
            PageToken = photo.GetProperty("pageToken").GetGuid(), Answers = [items[1] with { Hint = "Check minus." }] };
        await Assert.ThrowsAsync<ReviewConflict>(() => Run("preview", changePage with { BaseEditToken = Guid.NewGuid() }));
        await Assert.ThrowsAsync<ReviewConflict>(() => Run("preview", changePage with { RemoveRefs = ["unknown"] }));
        var changed = (await Run("preview", changePage)).GetProperty("data");
        Assert.Equal(1, changed.GetProperty("frozenCount").GetInt32());
        var check = revision with { PreviewTokens = [changed.GetProperty("previewToken").GetGuid()] };
        await Assert.ThrowsAsync<ReviewConflict>(() => Run("validate", check with { ConfirmSummary = false }));
        await Assert.ThrowsAsync<ReviewConflict>(() => Run("validate", check with { ChangedPages = [1] }));
        var plan = (await Run("validate", check)).GetProperty("data");
        var apply = revision with { ValidationToken = plan.GetProperty("validationToken").GetGuid() };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run("submit", apply, fail: true));
        var committed = (await Run("submit", apply)).GetProperty("data");
        for (int i = 0; i < 9; i++)
        {
            var after = committed.GetProperty("pages")[i];
            Assert.Equal(i == 1 ? "replace" : "keep", after.GetProperty("action").GetString());
            Assert.Equal(i != 1, baseline[i].GetProperty("editToken").GetGuid() == after.GetProperty("editToken").GetGuid());
        }
        Assert.True((await Run("submit", apply)).GetProperty("data").GetProperty("replayed").GetBoolean());
        var refreshed = (await Run("context", new Input(id))).GetProperty("data");
        var feedback = revision with { Snapshot = refreshed.GetProperty("snapshot").GetString(), PreviewTokens = [],
            ChangedPages = [], Comment = "Updated feedback." };
        await Assert.ThrowsAsync<ReviewConflict>(() => Run("validate", check with { Snapshot = feedback.Snapshot }));
        // A preview bound to its source and version survives a concurrent summary-only edit.
        var samePage = (await Run("page", feedback with { Position = 2 })).GetProperty("data");
        var nextPreview = (await Run("preview", feedback with
        {
            PageToken = samePage.GetProperty("pageToken").GetGuid(),
            BaseEditToken = refreshed.GetProperty("pages")[1].GetProperty("editToken").GetGuid(),
            Answers = [items[0] with { Judgement = "unclear" }]
        })).GetProperty("data");
        var stale = feedback with { ChangedPages = [2], PreviewTokens = [nextPreview.GetProperty("previewToken").GetGuid()] };
        var stalePlan = (await Run("validate", stale)).GetProperty("data");
        var feedbackPlan = (await Run("validate", feedback)).GetProperty("data");
        var feedbackResult = (await Run("submit", feedback with {
            ValidationToken = feedbackPlan.GetProperty("validationToken").GetGuid() })).GetProperty("data");
        Assert.All(feedbackResult.GetProperty("pages").EnumerateArray(), p => Assert.Equal("keep", p.GetProperty("action").GetString()));
        await Assert.ThrowsAsync<ReviewConflict>(() => Run("submit", stale with
        {
            ValidationToken = stalePlan.GetProperty("validationToken").GetGuid()
        }));
        var snapshot = (await Run("context", new Input(id))).GetProperty("data").GetProperty("snapshot").GetString();
        var rebased = (await Run("validate", stale with { Snapshot = snapshot })).GetProperty("data");
        Assert.Equal("1", rebased.GetProperty("pages")[1].GetProperty("unclear")[0].GetString());
        var corrected = (await Run("submit", new Input(id, Snapshot: snapshot,
            ValidationToken: rebased.GetProperty("validationToken").GetGuid()))).GetProperty("data");
        Assert.True(corrected.GetProperty("verified").GetBoolean());
        Assert.Equal(4L, await database.ScalarAsync<long>("SELECT COUNT(*) FROM homework_process_log"));
    }
}
