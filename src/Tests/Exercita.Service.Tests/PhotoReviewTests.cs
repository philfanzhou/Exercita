using Microsoft.EntityFrameworkCore;
using System.Net;
using System.Text.Json;
using Exercita.Database;
using Exercita.Database.Entities;
using Exercita.Database.Repositories;
using Exercita.Domain.Models;
using Exercita.Domain.Repositories;
using PracticeProviders = Exercita.Host.Repractice.PracticeProviders;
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
    public void AuditWireSchemaRequiresExplicitVisualPolicy()
    {
        var input = new Input(Audits: [new(1, new string('a', 64), "v1", "skipped", false, [], [])]);
        var encoded = JsonSerializer.Serialize(input, JsonSerializerOptions.Web);
        var decoded = JsonSerializer.Deserialize<Input>(encoded, JsonSerializerOptions.Web);
        Assert.False(Assert.Single(decoded!.Audits!).VisualRequired);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Input>(
            encoded.Replace("\"visualRequired\":false,", ""), JsonSerializerOptions.Web));
    }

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
        public HashSet<Guid> Admitted { get; } = [];
        public bool SyncUnavailable { get; set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get) return new(HttpStatusCode.OK) { Content = new ByteArrayContent(Image) };
            var admission = JsonSerializer.Deserialize<JsonElement>((await request.Content!.ReadAsByteArrayAsync(ct)))
                .GetProperty("admission");
            if (request.RequestUri!.AbsolutePath.EndsWith("/sync",StringComparison.Ordinal) && SyncUnavailable)
                return new(HttpStatusCode.ServiceUnavailable);
            if (request.RequestUri.AbsolutePath.EndsWith("/admit",StringComparison.Ordinal))
            {
                var question = admission.GetProperty("question");
                Assert.Equal(3,question.GetProperty("answers").GetArrayLength());
                // Emenda compares the nested basis against the JSON stored in the native annotation.
                Assert.False(question.GetProperty("answers")[1].GetProperty("basis").TryGetProperty("options", out _));
                Assert.Equal(2,admission.GetProperty("images").GetArrayLength());
                Admitted.Add(question.GetProperty("id").GetGuid());
            }
            return new(HttpStatusCode.OK) { Content = System.Net.Http.Json.JsonContent.Create(new { ids = Admitted }) };
        }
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
    public async Task MarkingRoundTripsCrossPageQuestionsAsync()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        var student = Guid.NewGuid();
        var actor = Guid.NewGuid();
        var grant = Guid.NewGuid();
        var id = Guid.NewGuid();
        var paths = Enumerable.Range(1, 2).Select(_ => $"uploads/homework/{id}/{student}/{Guid.NewGuid():N}.jpg").ToList();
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
            var service = new HomeworkReview(db, domain, renderer, drafts, photos,
                new PracticeProviders(photos, new ConfigurationBuilder().AddInMemoryCollection(
                    new Dictionary<string, string?> { ["Repractice:StudentUrl"] = "http://photos.invalid",
                        ["Repractice:StudentKey"] = "test" }).Build(), renderer, new PhotoFixture(photos)));
            var result = await service.ExecuteAsync(new Scope(actor, student, grant, [subject], operation is "marking-submit" or "marking-reconcile", input),
                operation, default);
            return result is IValueHttpResult response
                ? JsonSerializer.SerializeToElement(response.Value, JsonSerializerOptions.Web) : default;
        }
        photos.Image = (await Run("context",new(id))).GetProperty("images")[0].GetBytesFromBase64();
        var listed = await Run("marking-list", new(PendingOnly:true));
        Assert.Contains(listed.GetProperty("items").EnumerateArray(), row => row.GetProperty("id").GetGuid() == id);
        var view = await Run("marking-context", new(id));
        var first = view.GetProperty("pages")[0].GetProperty("sourceId").GetGuid();
        var second = view.GetProperty("pages")[1].GetProperty("sourceId").GetGuid();
        var stem = new Area(first,.12,.12,.85,.34);
        var box = new Area(second,.44,.65,.52,.78);
        var wrong = new Response(Guid.NewGuid(),"3-2","wrong",box,"8","4","Subtract.",
            new("quantity","Subtract.","7 minus 3"),"Subtract.",box);
        var correct = new Response(Guid.NewGuid(),"3-1","correct",new(first,.44,.19,.52,.32),"4","4");
        var question = new Question(Guid.NewGuid(),false,[stem,box],[correct,wrong],"3","Calculate.");
        var uncertain = new Response(Guid.NewGuid(),"3-3","unclear",null,Reason:"Blurred ink.");
        question = question with { Answers = [correct,wrong,uncertain] };
        var partial = new Question(Guid.NewGuid(),true,[stem],
            [new(Guid.NewGuid(),"4-1","missing",correct.Position,Basis:new("other","Visible blank line."),Hint:"Finish the answer.")]);
        var input = new Input(id,Snapshot:view.GetProperty("snapshot").GetString(),
            Questions:[question,partial],RequestId:Guid.NewGuid());
        var invalid = await Run("marking-submit",input with { Questions = [question with
            { Answers = [correct with { Hint = "Good" }, wrong with { Hint = null }] }] });
        Assert.Equal(2,invalid.GetProperty("errors").GetArrayLength());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run("marking-submit",input,fail:true));
        var result = await Run("marking-submit",input);
        Assert.True(result.GetProperty("verified").GetBoolean());
        var reloaded = await Run("marking-context",new(id));
        var status = reloaded.GetProperty("result").GetProperty("status");
        Assert.False(status.GetProperty("allKnownAnswersDecided").GetBoolean());
        Assert.True(status.GetProperty("annotationsComplete").GetBoolean());
        Assert.Equal(partial.Id, status.GetProperty("incompleteQuestions")[0].GetGuid());
        Assert.Equal("3-3", status.GetProperty("unclearRefs")[0].GetString());
        Assert.Equal("OVERLAP", status.GetProperty("layout")[0].GetProperty("warnings")[0].GetProperty("code").GetString());
        var stored = reloaded.GetProperty("result").GetProperty("questions")[0];
        Assert.Equal(3,stored.GetProperty("answers").GetArrayLength());
        Assert.Equal(second,stored.GetProperty("regions")[1].GetProperty("sourceId").GetGuid());
        Assert.True((await Run("marking-submit",input)).GetProperty("replayed").GetBoolean());
        await Assert.ThrowsAsync<ReviewConflict>(() => Run("marking-submit",input with { Comment = "Changed" }));
        await Assert.ThrowsAsync<ReviewConflict>(() => Run("marking-submit",input with { RequestId = Guid.NewGuid() }));
        var pending = await Run("marking-pending",new(id));
        var candidate = Assert.Single(pending.GetProperty("items").EnumerateArray()).GetProperty("question");
        Assert.Equal(question.Id,candidate.GetProperty("id").GetGuid());
        Assert.Equal(3,candidate.GetProperty("answers").GetArrayLength());
        Assert.Equal(2,(await Run("marking-pending",new(id,IncludeIncomplete:true))).GetProperty("items").GetArrayLength());
        Assert.Single((await Run("marking-pending",new())).GetProperty("items").EnumerateArray());
        await Assert.ThrowsAsync<ReviewConflict>(() => Run("marking-collect",input with {
            Snapshot = result.GetProperty("snapshot").GetString(), MarkingQuestionId = partial.Id, CropRegions = [stem] }));
        Assert.Empty((await Run("marking-pending",new(Kind:"repractice"))).GetProperty("items").EnumerateArray());
        var collect = new Input(id,Snapshot:result.GetProperty("snapshot").GetString(),
            RequestId:Guid.NewGuid(),MarkingQuestionId:question.Id,CropRegions:[stem,box],Composition:new([[0],[1]]));
        await Assert.ThrowsAsync<ReviewConflict>(() => Run("marking-collect",collect with { Composition = new([[0,0]]) }));
        await Assert.ThrowsAsync<ReviewConflict>(() => Run("marking-collect",collect with {
            CropRegions = [stem,box with { SourceId = Guid.NewGuid() }] }));
        await Run("marking-collect",collect);
        Assert.Empty((await Run("marking-pending",new(id))).GetProperty("items").EnumerateArray());
        var revision = input with { Snapshot = result.GetProperty("snapshot").GetString(), Mode = "revision",
            RequestId = Guid.NewGuid(), Questions = [question with { Answers = [correct,wrong with {
                Judgement = "correct", Reason = null, Hint = null, Target = null, Basis = null },uncertain] }] };
        photos.SyncUnavailable = true;
        var savedRevision = await Run("marking-submit",revision);
        Assert.True(savedRevision.GetProperty("verified").GetBoolean());
        Assert.Equal(question.Id,Assert.Single(savedRevision.GetProperty("pendingSync").EnumerateArray()).GetGuid());
        photos.SyncUnavailable = false;
        var reconcile = new Input(id, Snapshot:savedRevision.GetProperty("snapshot").GetString(), RequestId:revision.RequestId);
        Assert.True((await Run("marking-reconcile", reconcile)).GetProperty("synchronized").GetBoolean());
        await Assert.ThrowsAsync<ReviewConflict>(() => Run("marking-reconcile", reconcile with { Snapshot = input.Snapshot }));
        var replay = await Run("marking-submit",revision);
        Assert.True(replay.GetProperty("replayed").GetBoolean());
        Assert.Empty(replay.GetProperty("pendingSync").EnumerateArray());
        photos.Admitted.Clear();
        Assert.Empty((await Run("marking-pending",new(id))).GetProperty("items").EnumerateArray());
        // A teacher has already reviewed a separate submission outside structured marking.
        var existing = Guid.NewGuid();
        var teacher = Guid.NewGuid();
        var oldMark = new { id = Guid.NewGuid(), batchId = Guid.NewGuid(), type = "text", color = "#dc2626",
            width = 0, x = .1, y = .1, text = "Teacher", fontSize = .035, createdAt = "2026-01-02T00:00:00Z" };
        var legacyPath = $"uploads/homework/{existing}/{student}/{Guid.NewGuid():N}.jpg";
        await using (var db = database.Context())
        {
            db.Homeworks.Add(new HomeworkEntity { Id = existing, StudentId = student.ToString(), Status = 3,
                Subject = 5, TeacherId = teacher, Title = "Reviewed", GradingType = "Percentage" });
            db.HomeworkDetails.Add(new HomeworkDetailEntity { HomeworkId = existing, ImagePaths = [legacyPath],
                GradeValue = 92, ReviewedBy = teacher, ReviewComments = "Teacher comment",
                SubmittedAt = DateTimeOffset.UtcNow, ReviewedAt = DateTimeOffset.UtcNow });
            db.HomeworkAnnotations.Add(new HomeworkAnnotationEntity { Id = Guid.NewGuid(), HomeworkId = existing,
                EditToken = Guid.NewGuid(), UpdatedBy = teacher, SourceImagePath = legacyPath,
                DocumentJson = JsonSerializer.Serialize(new { version = 1, marks = new[] { oldMark } }),
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        var manual = await Run("marking-context", new(existing));
        var source = manual.GetProperty("pages")[0].GetProperty("sourceId").GetGuid();
        var imported = new Input(existing, Snapshot: manual.GetProperty("snapshot").GetString(),
            Questions: [question with { Regions = [stem with { SourceId = source }],
                Answers = [correct with { Position = box with { SourceId = source } }] }], RequestId: Guid.NewGuid());
        await Assert.ThrowsAsync<ReviewConflict>(() => Run("marking-submit", imported));
        await Assert.ThrowsAsync<ReviewConflict>(() => Run("marking-submit", imported with { Mode = "initial", DeferGrade = true }));
        imported = imported with { Mode = "upgrade" };
        await Assert.ThrowsAsync<ReviewConflict>(() => Run("marking-submit", imported with { GradeValue = 88 }));
        Assert.True((await Run("marking-submit", imported)).GetProperty("verified").GetBoolean());
        var current = await Run("marking-submit", imported);
        Assert.True(current.GetProperty("replayed").GetBoolean());
        var moved = imported.Questions![0] with
        {
            Answers = [correct with { Position = new Area(source, .52, .30, .64, .37) }]
        };
        var fix = imported with { RequestId = Guid.NewGuid(), Snapshot = current.GetProperty("snapshot").GetString(),
            Mode = "placement", Questions = [moved] };
        await Assert.ThrowsAsync<ReviewConflict>(() => Run("marking-submit", fix with { GradeValue = 1 }));
        await Assert.ThrowsAsync<ReviewConflict>(() => Run("marking-submit", fix with
        {
            Questions = [moved with { Answers = [moved.Answers[0] with { StudentAnswer = "changed" }] }]
        }));
        var placed = await Run("marking-submit", fix);
        Assert.True(placed.GetProperty("verified").GetBoolean());
        Assert.Equal(.52, placed.GetProperty("result").GetProperty("questions")[0].GetProperty("answers")[0]
            .GetProperty("position").GetProperty("x0").GetDouble());
        await using (var db = database.Context())
        {
            var kept = await db.HomeworkDetails.SingleAsync(d => d.HomeworkId == existing);
            Assert.Equal(teacher, kept.ReviewedBy);
            Assert.Equal(92, kept.GradeValue);
            Assert.Equal("Teacher comment", kept.ReviewComments);
            var annotation = await db.HomeworkAnnotations.SingleAsync(a => a.HomeworkId == existing);
            using var doc = JsonDocument.Parse(annotation.DocumentJson);
            Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(oldMark),
                doc.RootElement.GetProperty("marks")[0]));
        }

        var submittedId = Guid.NewGuid();
        var pendingPaths = Enumerable.Range(0, 2).Select(_ =>
            $"uploads/homework/{submittedId}/{student}/{Guid.NewGuid():N}.jpg").ToList();
        await using (var db = database.Context())
        {
            db.Homeworks.Add(new HomeworkEntity { Id = submittedId, StudentId = student.ToString(), Status = 2,
                Subject = 5, TeacherId = teacher, Title = "Submitted", GradingType = "Points", MaxScore = 100 });
            db.HomeworkDetails.Add(new HomeworkDetailEntity { HomeworkId = submittedId, ImagePaths = pendingPaths,
                SubmittedAt = DateTimeOffset.UtcNow });
            db.HomeworkAnnotations.Add(new HomeworkAnnotationEntity { Id = Guid.NewGuid(), HomeworkId = submittedId,
                EditToken = Guid.NewGuid(), UpdatedBy = teacher, SourceImagePath = pendingPaths[0],
                DocumentJson = JsonSerializer.Serialize(new { version = 1, marks = new[] { oldMark } }),
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        var pendingView = await Run("marking-context", new(submittedId));
        var pendingSources = pendingView.GetProperty("pages").EnumerateArray()
            .Select(p => p.GetProperty("sourceId").GetGuid()).ToArray();
        var publish = new Input(submittedId, Snapshot: pendingView.GetProperty("snapshot").GetString(),
            Questions: [question with { Regions = [stem with { SourceId = pendingSources[0] }],
                Answers = [correct with { Position = box with { SourceId = pendingSources[1] } }] }],
            RequestId: Guid.NewGuid(), Mode: "initial", DeferGrade: true);
        await Assert.ThrowsAsync<ReviewConflict>(() => Run("marking-submit", publish with { Mode = null }));
        await Assert.ThrowsAsync<ReviewConflict>(() => Run("marking-submit", publish with { Mode = "upgrade", DeferGrade = false }));
        Assert.True((await Run("marking-submit", publish)).GetProperty("verified").GetBoolean());
        Assert.True((await Run("marking-submit", publish)).GetProperty("replayed").GetBoolean());
        await using (var db = database.Context())
        {
            var reviewed = await db.HomeworkDetails.SingleAsync(d => d.HomeworkId == submittedId);
            Assert.Equal(actor, reviewed.ReviewedBy);
            Assert.Null(reviewed.GradeValue);
            Assert.Equal(3, (await db.Homeworks.SingleAsync(h => h.Id == submittedId)).Status);
            var saved = await db.HomeworkAnnotations.Where(a => a.HomeworkId == submittedId).ToListAsync();
            Assert.Equal(2, saved.Count);
            using var doc = JsonDocument.Parse(saved.Single(a => a.SourceImagePath == pendingPaths[0]).DocumentJson);
            Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(oldMark),
                doc.RootElement.GetProperty("marks")[0]));
        }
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
            var service = new HomeworkReview(db, domain, renderer, drafts, photos,
                new PracticeProviders(photos, new ConfigurationBuilder().AddInMemoryCollection(
                    new Dictionary<string, string?> { ["Repractice:StudentUrl"] = "http://photos.invalid",
                        ["Repractice:StudentKey"] = "test" }).Build(), renderer, new PhotoFixture(photos)));
            var result = await service.ExecuteAsync(new Scope(actor, student, grant, [subject], operation == "submit", input),
                operation, default);
            return result is IValueHttpResult response
                ? JsonSerializer.SerializeToElement(response.Value, JsonSerializerOptions.Web) : default;
        }
        Assert.Equal(JsonValueKind.Undefined, (await Run("context", new Input(id), 4)).ValueKind);
        var list = await Run("list", new Input(Subject: 5, SubmittedOn: new DateOnly(2026, 1, 2)));
        Assert.Equal(id, list.GetProperty("data").GetProperty("candidates")[0].GetProperty("id").GetGuid());
        var context = await Run("context", new Input(id));
        var data = context.GetProperty("data");
        Assert.Equal("homework", data.GetProperty("kind").GetString());
        photos.Image = context.GetProperty("images")[0].GetBytesFromBase64();
        var start = new Input(id, Snapshot: data.GetProperty("snapshot").GetString());
        var tokens = new List<Guid>();
        var audits = new List<PageAudit>();
        async Task<JsonElement> Preview(Input value, string[]? details = null, bool allCrosses = false)
        {
            var check = (await Run("prepare", value)).GetProperty("data");
            Assert.True(check.GetProperty("ready").GetBoolean(), check.GetRawText());
            return await Run("preview", new Input(value.Id, Kind: value.Kind, Snapshot: value.Snapshot, PageToken: value.PageToken,
                DraftToken: check.GetProperty("draftToken").GetGuid(), DetailRefs: details, AllCrosses: allCrosses));
        }
        Input Sample(Input value, JsonElement photo) => value with
        {
            PageToken = photo.GetProperty("pageToken").GetGuid(), Regions = [],
            Readings = [new("1", "1", "attempted", new(.44, .19, .08, .13), "8"),
                new("2", "2", "attempted", new(.44, .65, .08, .13), "10")],
            Answers = [new("1", "correct"), new("2", "wrong", Hint: "Subtract.", Correction: "4",
                Reason: "Subtract.", Basis: new("quantity", "Subtract.", "7 minus 3", Calculation: new(7, "-", 3, 4)))]
        };
        for (var i = 1; i <= paths.Count; i++)
        {
            var page = (await Run("page", start with { Position = i })).GetProperty("data");
            Assert.Equal(JsonValueKind.Array, page.GetProperty("redInk").ValueKind);
            var input = Sample(start, page);
            if (i == 1)
            {
                await Assert.ThrowsAsync<ReviewConflict>(() => Run("preview", input));
                await Assert.ThrowsAsync<ReviewConflict>(() => Run("prepare", input with { Regions = null }));
            }
            if (i == 9)
            {
                var crop = await Run("page", start with { Position = i, Crop = new Target(.3, .3, .3, .5) });
                Assert.Single(crop.GetProperty("images").EnumerateArray());
                var other = (await Run("page", start with { Position = 8 })).GetProperty("data");
                async Task<string[]> CheckBoxes(Target left, Target right)
                {
                    var check = await Run("prepare", input with
                    {
                        Readings = [new("1", "1", "attempted", left, "8"), new("2", "2", "attempted", right, "10")]
                    });
                    return check.GetProperty("data").GetProperty("issues").Deserialize<string[]>()!;
                }
                var one = new Target(.337, .54, .275, .028);
                var two = new Target(.471, .568, .163, .029);
                Assert.Empty(await CheckBoxes(one, two));
                Assert.Contains("OVERLAP:1:2", await CheckBoxes(one, two with { Y = .567 }));
                var table = new Target(.584, .367, .297, .456);
                var otherSide = new Target(.14, .31, .1, .06);
                Assert.Empty(await CheckBoxes(table, otherSide));
                Assert.Contains("INVALID_BOX:1", await CheckBoxes(table with { Y = .01, Height = .95 }, otherSide));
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
                var skipped = (await Run("prepare", input with { Readings = line,
                    Regions = [], Answers = line.Select(p => new Answer(p.Ref, "correct")).ToArray() })).GetProperty("data");
                Assert.Equal("3", skipped.GetProperty("coverage").GetProperty("gaps")[0].GetProperty("missing")[0].GetString());
                var inventory = input with { Readings = [readings[0]],
                    Regions = [new("col", new(0, 0, 1, 1), "Two numbered rows", ["1", "2"])],
                    Answers = [new("1", "correct")] };
                var partial = (await Run("prepare", inventory)).GetProperty("data");
                Assert.False(partial.GetProperty("ready").GetBoolean());
                var missing = partial.GetProperty("coverage").GetProperty("gaps")[0];
                Assert.Equal("2", missing.GetProperty("missing")[0].GetString());
                var delta = input with { Regions = null, DraftToken = partial.GetProperty("draftToken").GetGuid(),
                    Repair = true, Readings = [readings[1]], Answers = [new("2", "correct")] };
                await Assert.ThrowsAsync<ReviewConflict>(() => Run("prepare", delta with { Readings = [readings[0]] }));
                await Assert.ThrowsAsync<ReviewConflict>(() => Run("prepare", delta with { Readings = [],
                    Answers = [], Resolutions = [new("col", "noResponse", "Ignore")] }));
                await Assert.ThrowsAsync<ReviewConflict>(() => Run("prepare", delta with
                    { Readings = [readings[1] with { Box = top }] }));
                await Assert.ThrowsAsync<ReviewConflict>(() => Run("preview", input with { DraftToken = delta.DraftToken, Answers = [] }));
                var repaired = (await Run("prepare", delta)).GetProperty("data");
                Assert.True(repaired.GetProperty("ready").GetBoolean());
                Assert.Equal("complete", repaired.GetProperty("coverage").GetProperty("status").GetString());
                var final = (await Run("preview", new Input(id, Snapshot: start.Snapshot, PageToken: input.PageToken,
                    DraftToken: repaired.GetProperty("draftToken").GetGuid()))).GetProperty("data");
                Assert.Equal(2, final.GetProperty("checks").GetInt32());
                var blank = (await Run("prepare", input with { Regions = [], Readings = [], Answers = [] })).GetProperty("data");
                Assert.False(blank.GetProperty("ready").GetBoolean());
                var emptyId = blank.GetProperty("coverage").GetProperty("gaps")[0].GetProperty("id").GetString()!;
                Assert.Equal("$page", emptyId);
                Assert.Equal(1, blank.GetProperty("coverage").GetProperty("gaps")[0].GetProperty("box").GetProperty("height").GetDouble());
                var unresolved = (await Run("prepare", input with { Repair = true, Readings = [], Regions = null, Answers = [],
                    DraftToken = blank.GetProperty("draftToken").GetGuid(), Resolutions = [new(emptyId, "pending", "Unreadable")] })).GetProperty("data");
                Assert.Equal("pending", unresolved.GetProperty("coverage").GetProperty("status").GetString());
                var prep = input with { Readings = readings, Answers = null };
                var draft = (await Run("prepare", prep)).GetProperty("data");
                var decision = new Answer("2", "wrong", Hint: "Check subtraction.", Correction: "4",
                    Reason: "Subtract.", Basis: new("quantity", "Subtract.", "7 minus 3", Calculation: new(7, "-", 3, 4)));
                var consequence = decision with { Ref = "work", Follows = "2", Hint = null };
                Answer good = new("1", "correct");
                var graded = input with { Regions = null, Readings = null, DraftToken = draft.GetProperty("draftToken").GetGuid(),
                    Answers = [good, decision, consequence] };
                await Assert.ThrowsAsync<ReviewConflict>(() => Run("prepare", graded with
                    { PageToken = other.GetProperty("pageToken").GetGuid() }));
                await Assert.ThrowsAsync<ReviewConflict>(() => Run("prepare", graded with { Answers = [good] }));
                var cycle = (await Run("prepare", graded with
                    { Answers = [good, decision with { Follows = "work" }, consequence] })).GetProperty("data");
                Assert.False(cycle.GetProperty("ready").GetBoolean());
                var invalid = decision with { Correction = "10", Basis = new("quantity", "wrong",
                    Calculation: new(7, "-", 3, 5)) };
                var checkOnly = (await Run("prepare", graded with {
                    Answers = [good, invalid, consequence] })).GetProperty("data");
                Assert.False(checkOnly.GetProperty("ready").GetBoolean());
                Assert.Equal(3, checkOnly.GetProperty("issues").GetArrayLength());
                Assert.False((await Run("prepare", prep with
                {
                    Readings = [new("2", "2", "attempted", bottom, "5 min")],
                    Answers = [decision with { Correction = "300 s" }]
                })).GetProperty("data").GetProperty("ready").GetBoolean());
                Assert.False((await Run("prepare", prep with
                {
                    Readings = [new("2", "2", "required", bottom, State: "blank_answer_line")],
                    Answers = [decision with { Judgement = "missing" }]
                })).GetProperty("data").GetProperty("ready").GetBoolean());
                var pending = await Run("prepare", prep with
                {
                    Readings = [new("2", "2", "attempted", bottom, "met", Fragments: [new("insertion", bottom)])]
                });
                Assert.Equal("pending", pending.GetProperty("data").GetProperty("positions")[0]
                    .GetProperty("reading").GetProperty("state").GetString());
                input = graded;
            }
            var preview = (await Preview(input)).GetProperty("data");
            Assert.Equal(960, page.GetProperty("width").GetInt32());
            Assert.Equal(2, preview.GetProperty("placements").GetArrayLength());
            var first = preview.GetProperty("previewToken").GetGuid();
            if (i == 1)
            {
                var change = input.Answers![1] with { Hint = "Subtract", Target = new Target(.47, .68, .01, .04) };
                var patch = input with { Answers = [input.Answers![0], change] };
                await Assert.ThrowsAsync<ReviewConflict>(() => Run("prepare", patch with { Answers = [change with { Ref = "unknown" }] }));
                await Assert.ThrowsAsync<ReviewConflict>(() => Preview(patch, ["unknown"]));
                await Assert.ThrowsAsync<ReviewConflict>(() => Preview(patch, ["2", "2"]));
                await Assert.ThrowsAsync<ReviewConflict>(() => Preview(patch, [], true));
                var result = await Preview(patch, allCrosses: true);
                var hash = preview.GetProperty("previewHash").GetString();
                preview = result.GetProperty("data");
                Assert.NotEqual(hash, preview.GetProperty("previewHash").GetString());
                Assert.Equal(2, result.GetProperty("images").GetArrayLength());
                Assert.Equal(1, preview.GetProperty("placements").EnumerateArray()
                    .Single(p => p.GetProperty("ref").GetString() == "2").GetProperty("detailIndex").GetInt32());
                Assert.Equal(1, preview.GetProperty("checks").GetInt32());
                Assert.Equal(1, preview.GetProperty("crosses").GetInt32());
                Assert.NotEqual(first, preview.GetProperty("previewToken").GetGuid());
            }
            if (i == 2)
            {
                var group = input.Answers![1] with
                {
                    Judgement = "incomplete", TargetKind = "insertion", Target = null,
                    Targets = [new(Anchor: new Target(.439, .67, .017, .04), Relation: "above"),
                               new(Anchor: new Target(.478, .68, .02, .06), Relation: "after")]
                };
                var patch = input with { Answers = [input.Answers![0], group] };
                var result = await Preview(patch);
                preview = result.GetProperty("data");
                var placement = preview.GetProperty("placements")[1];
                Assert.Equal(2, placement.GetProperty("resolvedTargets").GetArrayLength());
                Assert.Contains("expanded", placement.GetProperty("flags").EnumerateArray().Select(f => f.GetString()));
                Assert.Equal(1, preview.GetProperty("crosses").GetInt32());
            }
            tokens.Add(preview.GetProperty("previewToken").GetGuid());
            var previewHash = preview.GetProperty("previewHash").GetString()!;
            Assert.Matches("^[0-9a-f]{64}$", previewHash);
            audits.Add(new PageAudit(i, previewHash, "test-v1", "passed", true, ["1", "2"],
                [new("1", "confirmed", "independent"), new("2", "corrected", "arbiter", ["symbol"], "correct", "Sign")],
                "visual", 1));
        }
        var ready = start with { PreviewTokens = tokens.ToArray(), Comment = "Check subtraction." };
        await Assert.ThrowsAsync<ReviewConflict>(() => Run("validate", ready with { PreviewTokens = tokens[..8].ToArray() }));
        await Assert.ThrowsAsync<ReviewConflict>(() => Run("validate", ready with { PreviewTokens = tokens.AsEnumerable().Reverse().ToArray() }));
        await Assert.ThrowsAsync<HomeworkValidationException>(() => Run("validate", ready with { GradeValue = 0 }));
        var audited = ready with { Audits = audits.ToArray() };
        async Task InvalidAudit(PageAudit first) => await Assert.ThrowsAsync<ReviewConflict>(() =>
            Run("validate", audited with { Audits = [first, .. audits.Skip(1)] }));
        var audit = audits[0];
        await InvalidAudit(audits[1]);
        await InvalidAudit(audit with { PreviewHash = audits[1].PreviewHash });
        await InvalidAudit(audit with { Visual = "skipped", VisualModel = null });
        await InvalidAudit(audit with { Items = [audit.Items[0]] });
        await InvalidAudit(audit with { Items = [audit.Items[0], audit.Items[0]] });
        await InvalidAudit(audit with { RequiredRefs = ["2", "absent"] });
        await InvalidAudit(audit with { Items = [audit.Items[0] with { Decision = "unclear" }, audit.Items[1]] });
        await InvalidAudit(audit with { Items = [audit.Items[0] with { Model = "bad\nname" }, audit.Items[1]] });
        await Assert.ThrowsAsync<ReviewConflict>(() => Run("validate", audited with { Audits = [] }));
        var valid = (await Run("validate", audited)).GetProperty("data");
        // A plain or differently audited validation cannot alter the already issued receipt.
        await Run("validate", ready);
        await Run("validate", audited with { Audits = audits.Select(a => a with { PolicyVersion = "alternate" }).ToArray() });
        Assert.Equal(1L, await database.ScalarAsync<long>("SELECT count(*) FROM review_task WHERE state='pending' AND payload->>'category'='initial'"));
        await using (var rollback = database.Context())
        {
            await using var tx = await rollback.Database.BeginTransactionAsync();
            await rollback.Database.ExecuteSqlRawAsync("DELETE FROM review_task; UPDATE homework SET status=2; UPDATE homework SET status=2");
            Assert.Equal(1L, await rollback.Database.SqlQueryRaw<long>("SELECT count(*) AS \"Value\" FROM review_task").SingleAsync());
            await tx.RollbackAsync();
        }
        var claim = (await Run("claim", new Input(id))).GetProperty("data");
        var lease = new ReviewWork.Ticket(TaskId: claim.GetProperty("taskId").GetGuid(),
            Lease: claim.GetProperty("lease").GetGuid());
        var publish = start with { ValidationToken = valid.GetProperty("validationToken").GetGuid(), Work = lease };
        await Assert.ThrowsAsync<ReviewWork.WorkConflict>(() => Run("submit", publish with { Work = lease with { Lease = Guid.NewGuid() } }));
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Run("submit", publish, fail: true));
        Assert.Equal("Simulated failure.", failure.Message);
        Assert.Equal(1L, await database.ScalarAsync<long>("SELECT count(*) FROM review_task WHERE state='processing'"));
        Assert.Equal(0L, await database.ScalarAsync<long>("SELECT COUNT(*) FROM homework_annotation"));
        var receipt = (await Run("submit", publish)).GetProperty("data");
        Assert.Equal(1L, await database.ScalarAsync<long>("SELECT count(*) FROM review_task WHERE state='completed'"));
        Assert.Equal(9L, await database.ScalarAsync<long>("SELECT count(*) FROM homework_annotation WHERE document_json->'reviewEvidence'->0 ? 'evidenceId'"));
        Assert.Equal(9L, await database.ScalarAsync<long>("SELECT count(*) FROM homework_annotation WHERE document_json#>>'{reviewMeta,audit,policyVersion}'='test-v1' AND document_json#>>'{reviewEvidence,1,audit,decision}'='corrected'"));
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
        var changePage = Sample(revision, photo);
        var items = changePage.Answers!;
        changePage = changePage with { Answers = [items[0], items[1] with { Hint = "Check minus." }] };
        await Assert.ThrowsAsync<ReviewConflict>(() => Run("preview", changePage));
        var changed = (await Preview(changePage)).GetProperty("data");
        Assert.Equal(1, changed.GetProperty("frozenCount").GetInt32());
        var check = revision with { PreviewTokens = [changed.GetProperty("previewToken").GetGuid()] };
        await Assert.ThrowsAsync<ReviewConflict>(() => Run("validate", check with { ConfirmSummary = false }));
        await Assert.ThrowsAsync<ReviewConflict>(() => Run("validate", check with { ChangedPages = [1] }));
        var plan = (await Run("validate", check)).GetProperty("data");
        var apply = revision with { ValidationToken = plan.GetProperty("validationToken").GetGuid() };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run("submit", apply, fail: true));
        var committed = (await Run("submit", apply)).GetProperty("data");
        Assert.Equal(8L, await database.ScalarAsync<long>("SELECT count(*) FROM homework_annotation WHERE document_json->'reviewMeta' ? 'audit'"));
        Assert.Equal(9L, await database.ScalarAsync<long>("SELECT count(*) FROM homework_annotation WHERE document_json->'reviewEvidence'->0 ? 'audit'"));
        Assert.Equal(8L, await database.ScalarAsync<long>("SELECT count(*) FROM homework_annotation WHERE document_json->'reviewEvidence'->1 ? 'audit'"));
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
        var next = Sample(feedback, samePage);
        var nextPreview = (await Preview(next with
        {
            Readings = [next.Readings![0] with { Contested = true }, next.Readings[1]],
            Answers = [items[0] with { Judgement = "unclear" }, items[1]]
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

        await using (var setScheme = database.Context())
        {
            var scored = setScheme.Homeworks.Single(h => h.Id == id);
            scored.GradingType = "Points";
            scored.MaxScore = 100;
            await setScheme.SaveChangesAsync();
        }
        var scoredContext = (await Run("context", new Input(id))).GetProperty("data");
        var missingGrade = feedback with { Snapshot = scoredContext.GetProperty("snapshot").GetString(),
            Comment = "Review draft." };
        var diagnostic = (await Run("validate", missingGrade)).GetProperty("data");
        Assert.False(diagnostic.GetProperty("ready").GetBoolean());
        Assert.Equal(JsonValueKind.Null, diagnostic.GetProperty("validationToken").ValueKind);
        Assert.Equal(9, diagnostic.GetProperty("pages").GetArrayLength());
        Assert.Equal(new[] { "gradeRequired", "unresolvedEvidence" },
            diagnostic.GetProperty("blockers").Deserialize<string[]>());
        await Assert.ThrowsAsync<ReviewConflict>(() => Run("submit", missingGrade));
        await Assert.ThrowsAsync<ReviewConflict>(() => Run("validate", missingGrade with { GradeValue = 85 }));
        var deferred = (await Run("validate", missingGrade with { DeferGrade = true })).GetProperty("data");
        var unscored = (await Run("submit", missingGrade with {
            ValidationToken = deferred.GetProperty("validationToken").GetGuid() })).GetProperty("data");
        Assert.True(unscored.GetProperty("gradeDeferred").GetBoolean());
        Assert.Equal(1L, await database.ScalarAsync<long>("SELECT count(*) FROM homework_detail WHERE grade_value IS NULL AND score IS NULL"));

        foreach (var adopt in new[] { false, true })
        {
            var pid = Guid.NewGuid();
            var paper = new Practice.Paper { Id = pid, StudentId = student.ToString(), Subject = 5,
                Title = "Repractice", State = Practice.Submitted, SubmittedAt = DateTimeOffset.UtcNow, Locators = ["a"],
                Items = [new(Guid.NewGuid(), 1, [], new(1, 1)), new(Guid.NewGuid(), 2, [], new(1, 1))],
                Pages = { [1] = new(Guid.NewGuid(), PracticeProviders.Digest(photos.Image)) } };
            await using (var db = database.Context())
            {
                var doc = new PracticeDocument { Id = pid, Kind = "paper", State = paper.State, StudentId = paper.StudentId, Subject = 5 };
                doc.Write(paper);
                db.PracticeDocuments.Add(doc);
                db.Homeworks.Add(new HomeworkEntity { Id = pid, StudentId = paper.StudentId, Status = 2, Subject = 5,
                    HomeworkType = Practice.Kind, TeacherId = actor, Title = paper.Title });
                await db.SaveChangesAsync();
            }
            var request = new Input(pid, Kind: "repractice");
            var info = (await Run("context", request)).GetProperty("data");
            request = request with { Snapshot = info.GetProperty("snapshot").GetString() };
            var practicePage = (await Run("page", request with { Position = 1 })).GetProperty("data");
            var prepared = Sample(request, practicePage);
            var wrongQuestion = (await Preview(prepared with
            {
                Readings = [prepared.Readings![0], prepared.Readings[1] with { Question = "3" }]
            })).GetProperty("data");
            await Assert.ThrowsAsync<ReviewConflict>(() => Run("validate", request with
                { PreviewTokens = [wrongQuestion.GetProperty("previewToken").GetGuid()] }));
            var review = (await Preview(prepared)).GetProperty("data");
            var accepted = (await Run("validate", request with
                { PreviewTokens = [review.GetProperty("previewToken").GetGuid()],
                  Audits = adopt ? [audit with { PreviewHash = review.GetProperty("previewHash").GetString()! }] : null
                })).GetProperty("data");
            var save = request with { ValidationToken = accepted.GetProperty("validationToken").GetGuid() };
            if (adopt)
            {
                var ticket = (await Run("claim", request)).GetProperty("data");
                save = save with { Work = new ReviewWork.Ticket(TaskId: ticket.GetProperty("taskId").GetGuid(),
                    Lease: ticket.GetProperty("lease").GetGuid(), Adopt: true) };
            }
            var receipt2 = (await Run("submit", save)).GetProperty("data");
            Assert.Equal(adopt ? Practice.Completed : Practice.Review, receipt2.GetProperty("state").GetString());
            await Assert.ThrowsAsync<ReviewConflict>(() => Run("submit", save));
            await using var verify = database.Context();
            var persisted = verify.PracticeDocuments.Single(d => d.Id == pid).Read<Practice.Paper>();
            Assert.Equal(adopt, persisted.ConfirmedAt.HasValue);
            var reloaded = (await Run("context", new Input(pid, Kind: "repractice"))).GetProperty("data");
            Assert.Equal(persisted.State, reloaded.GetProperty("state").GetString());
            Assert.Equal("correct", persisted.Items[0].Result!.Outcome);
            Assert.Equal("wrong", persisted.Items[1].Result!.Outcome);
            var annotation = Assert.Single(verify.HomeworkAnnotations.IgnoreQueryFilters().Where(a => a.HomeworkId == pid));
            using var savedDoc = JsonDocument.Parse(annotation.DocumentJson);
            Assert.Equal(adopt, savedDoc.RootElement.GetProperty("reviewMeta").TryGetProperty("audit", out _));
        }
    }
}
