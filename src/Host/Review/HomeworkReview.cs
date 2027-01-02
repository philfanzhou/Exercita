using System.Data;
using ReviewWork;
using System.Security.Cryptography;
using System.Text.Json;
using Exercita.Database;
using Exercita.Domain.Models;
using Exercita.Domain.Services;
using Exercita.Host.Worksheets;
using Microsoft.EntityFrameworkCore;

namespace Exercita.Host.PhotoReviews;

public sealed partial class HomeworkReview(HomeworkDbContext db, HomeworkDomainService domain,
    WorksheetRenderer renderer, ReviewDrafts drafts, IHttpClientFactory clients, Exercita.Host.Repractice.PracticeProviders practice)
{
    public sealed record Scope(Guid Actor, Guid Student, Guid Grant, int[] Subjects, bool Write, Input Body);
    public sealed record Input(Guid Id = default, int? Subject = null, DateOnly? SubmittedOn = null,
        string? Snapshot = null, int Position = 0, Guid PageToken = default, Answer[]? Answers = null,
        string? NoAnswersReason = null, Guid[]? PreviewTokens = null, string? Comment = null,
        decimal? GradeValue = null, bool ReplaceExisting = false, Guid ValidationToken = default,
        string? Mode = null, bool ConfirmSummary = false, int[]? ChangedPages = null,
        Reading[]? Readings = null, Guid? DraftToken = null, Target? Crop = null,
        Region[]? Regions = null, bool Repair = false, Resolution[]? Resolutions = null, string Kind = "homework", int Offset = 0, Ticket? Work = null, bool DeferGrade = false, bool PendingOnly = false,
        string[]? DetailRefs = null, bool AllCrosses = false, PageAudit[]? Audits = null,
        Guid RequestId = default, Question[]? Questions = null, Guid MarkingQuestionId = default,
        Area[]? CropRegions = null, Composition? Composition = null, bool IncludeIncomplete = false,
        Guid SourceId = default, bool ConfirmPractice = false)
    {
        [System.Text.Json.Serialization.JsonIgnore]
        public Inventory? Coverage { get; internal init; }
        [System.Text.Json.Serialization.JsonIgnore]
        public Observation[]? Excluded { get; internal init; }
    }
    public sealed record Target(double X, double Y, double Width, double Height);
    public sealed record Spot(Target? Target = null, Target? Anchor = null, string? Relation = null);
    public sealed record Answer(string Ref, string Judgement, double X = 0, double Y = 0, double Width = 0, double Height = 0,
        string? Hint = null, double? HintX = null, double? HintY = null, Target? Target = null,
        string? TargetKind = null, string? TargetText = null, string? Correction = null, string? Reason = null,
        Target? Anchor = null, string? Relation = null, Spot[]? Targets = null, Basis? Basis = null, string? Follows = null)
    {
        [System.Text.Json.Serialization.JsonInclude]
        public Proof? Evidence { get; internal init; }
    }

    private sealed record Page(int Position, string Hash, int Width, int Height, Signal[] Signals);
    private sealed record Preview(int Position, string Document, int Checks, int Crosses, string[] Unclear,
        string? NoAnswersReason, Answer[] Answers, string ImageHash, Placement[] Placements,
        bool Keep = false, bool Complete = true, string[]? Changed = null, bool Patched = false, string? CoverageStatus = null);
    private sealed record Placement(string Ref, Guid BatchId, double X, double Y, double Size,
        string[] Flags, int? DetailIndex, Target[]? ResolvedTargets);
    private sealed record Validation(Guid[] Tokens, string Comment, decimal? Grade, string Mode, int[] Positions,
        bool Deferred = false, PageAudit[]? Audits = null);
    private sealed record Rendered(string? Error, JsonElement Document, string[] Images, Answer[]? Example, Placement[] Placements, double Aspect,
        int Width, int Height, Signal[]? Signals = null, Target[]? RedInk = null, LayoutWarning[]? Warnings = null);
    private sealed record LayoutWarning(string Code, string AnswerRef, string? ConflictingRef = null, Target? Intersection = null);
    private const string Skill = "ruoyu-review/2.2.0";

    private async Task<Rendered> RenderAsync(object request, CancellationToken ct)
    {
        var bytes = await renderer.RunAsync(request, ct, quick: true);
        var result = JsonSerializer.Deserialize<Rendered>(bytes, JsonSerializerOptions.Web)!;
        if (result.Error != null) throw new ReviewConflict(result.Error);
        return result;
    }

    private static IResult Reply(object data, params string[] images) => Results.Json(new { data, images });

    public async Task<IResult> ExecuteAsync(Scope scope, string operation, CancellationToken ct)
    {
        var input = scope.Body;
        if (input.ConfirmPractice && (operation != "marking-submit" || input.Kind != "repractice" || input.Work != null))
            throw new ReviewConflict("Direct practice confirmation requires a native practice submission without a work ticket.");
        if (operation != "validate" && input.Audits != null ||
            operation != "preview" && (input.DetailRefs != null || input.AllCrosses))
            throw new ReviewConflict("Use detail selection only at preview and audits only at validation.");
        if (input.Offset < 0 || input.Subject.HasValue && !scope.Subjects.Contains(input.Subject.Value))
            throw new ReviewConflict("Invalid search scope.");
        if (operation.StartsWith("marking-", StringComparison.Ordinal))
        {
            if (input.Kind is not ("homework" or "repractice" or "exam" or "worksheet"))
                throw new ReviewConflict("Select a native marking source.");
            if (operation == "marking-list")
            {
                if (input.SubmittedOn != null && input.Kind != "homework")
                    throw new ReviewConflict("Only homework supports a submission date filter.");
                var result = await ExecuteAsync(scope with { Body = new(Kind: input.Kind, Offset: input.Offset,
                    Subject: input.Subject, PendingOnly: input.PendingOnly, SubmittedOn: input.SubmittedOn) }, "list", ct);
                if (result is not IValueHttpResult reply) return result;
                var data = JsonSerializer.SerializeToElement(reply.Value, JsonSerializerOptions.Web).GetProperty("data");
                return Results.Json(new { items = data.GetProperty("candidates"), next = data.GetProperty("next") });
            }
            if (operation == "marking-pending") return await PendingAsync(scope, ct);
        }
        if (operation == "tasks" && input.Kind is "homework" or "repractice")
            return Reply(await Queue(scope).List(input.Offset, ct));
        if (operation is not ("list" or "tasks") && input.Id == Guid.Empty) throw new ReviewConflict("Select a material first.");
        if (input.Kind != "homework") return await MaterialAsync(scope, operation, ct);
        var submissions = from h in db.Homeworks.AsNoTracking()
                          join d in db.HomeworkDetails.AsNoTracking() on h.Id equals d.HomeworkId
                          where h.StudentId == scope.Student.ToString() && scope.Subjects.Contains(h.Subject)
                              && h.HomeworkType == HomeworkTypeConstants.Normal && (h.Status == 2 || h.Status == 3)
                              && d.SubmittedAt != null
                          select new { h, d };
        if (operation == "list")
        {
            if (input.PendingOnly)
                submissions = submissions.Where(s => s.h.Status == 2 &&
                    !db.HomeworkAnnotations.Any(a => a.HomeworkId == s.h.Id));
            if (input.SubmittedOn is {} day)
            {
                if (day == DateOnly.MinValue || day == DateOnly.MaxValue) throw new ReviewConflict("Invalid date.");
                var start = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(8)).ToUniversalTime();
                var end = start.AddDays(1);
                submissions = submissions.Where(s => s.d.SubmittedAt >= start && s.d.SubmittedAt < end);
            }
            var candidates = await submissions.Where(s => input.Subject == null || s.h.Subject == input.Subject)
                .OrderByDescending(s => s.d.SubmittedAt).ThenBy(s => s.h.Id).Skip(input.Offset).Take(101)
                .Select(s => new { s.h.Id, s.h.Subject, s.h.Title, s.h.Status, s.d.SubmittedAt }).ToArrayAsync(ct);
            return Reply(new { candidates = candidates.Take(100), next = candidates.Length > 100 ? input.Offset + 100 : (int?)null });
        }

        await using var tx = operation is "submit" or "marking-submit" or "marking-collect" or "marking-recrop"
            ? await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct) : null;
        if (tx != null) await ReviewRoutes.LockAsync(db, input.Id, ct);
        var row = await submissions.SingleOrDefaultAsync(s => s.h.Id == input.Id, ct);
        if (row == null) return Results.NotFound();
        var homework = row.h;
        var detail = row.d;
        var paths = detail.ImagePaths;
        var requestId = new Guid(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            scope.Actor, scope.Student, scope.Grant, input.Id, input.Snapshot, input.ValidationToken
        })).AsSpan(0, 16));
        if (tx != null && input.ValidationToken != Guid.Empty)
        {
            var prior = await db.HomeworkProcessLogs.AsNoTracking()
                .SingleOrDefaultAsync(l => l.Id == requestId && l.HomeworkId == input.Id, ct);
            if (prior != null)
                return Reply(new { verified = true, replayed = true, requestId, homework.Id,
                    committedAt = prior.CreatedAt, reloadCurrent = true });
        }
        var prefix = $"uploads/homework/{input.Id:D}/{scope.Student:D}/";
        if (paths.Count is < 1 or > 30 || paths.Distinct().Count() != paths.Count ||
            paths.Any(path => path == null || !path.StartsWith(prefix, StringComparison.Ordinal) ||
                path.Length != prefix.Length + 36 || !path.EndsWith(".jpg", StringComparison.Ordinal) ||
                !Guid.TryParseExact(path.AsSpan(prefix.Length, 32), "N", out _)))
            throw new ReviewConflict("A complete set of original submission photos is required.");

        var gate = await db.Database.SqlQuery<Admission>($"""
            SELECT homework_ready({input.Id}) AS "Ready",coalesce(r.automatic,false) AS "Automatic",
                coalesce(r.protected,false) AS "Protected",r.ticket AS "Ticket"
            FROM (SELECT 1) seed LEFT JOIN submission_readiness r ON r.homework_id={input.Id}
            """).SingleAsync(ct);
        if (!gate.Ready && operation is not ("withdraw" or "status"))
            throw new ReviewConflict("The submitted pages are not ready.");
        var previous = (await domain.GetAnnotationsAsync(input.Id, ct)).ToDictionary(a => a.SourceImagePath);
        if (operation == "submit" && previous.Values.Any(a =>
            System.Text.Json.Nodes.JsonNode.Parse(a.DocumentJson)?["marking"] != null))
            throw new ReviewConflict("Revise this structured result through marking-submit.");
        var saved = paths.Select((path, index) => Stored(previous.GetValueOrDefault(path), index + 1)).ToArray();
        var bindings = paths.Select((path, index) => Convert.ToHexString(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new
            {
                scope.Actor, scope.Student, scope.Grant, homework.Id, homework.Subject, homework.AssignmentVersion,
                homework.GradingType, homework.MaxScore, detail.SubmittedAt, detail.SubmissionComments,
                index, path, previous.GetValueOrDefault(path)?.EditToken, Skill
            })))).ToArray();
        var pages = paths.Select((path, index) => new { position = index + 1,
            editToken = previous.GetValueOrDefault(path)?.EditToken, reusable = saved[index] != null && homework.Status == 3,
            complete = saved[index]?.Complete, checks = saved[index]?.Checks, crosses = saved[index]?.Crosses,
            unclear = saved[index]?.Unclear, refs = saved[index]?.Answers.Select(a => a.Ref) }).ToArray();
        var snapshot = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            scope.Actor, scope.Student, scope.Grant, homework.Id, homework.Subject, homework.AssignmentVersion,
            homework.UpdatedAt, homework.Status, homework.GradingType, homework.MaxScore, detail.SubmittedAt,
            detail.ReviewedAt, detail.ReviewComments, detail.GradeValue, detail.Score, detail.ReviewedBy, detail.SubmissionComments, paths, pages, Skill
        })));
        var version = Fingerprint(new { homework.AssignmentVersion, homework.Status, homework.UpdatedAt,
            detail.SubmittedAt, detail.ReviewedAt, paths, pages });
        if (IsWork(operation))
        {
            CheckTarget(input.Work, paths.Select(p => previous.GetValueOrDefault(p)?.EditToken).ToArray());
            return Reply(await Queue(scope).Execute(operation, homework.Subject, version, ct,
                canStart: !gate.Protected && ((homework.Status == 2 && previous.Count == 0) ||
                    (gate.Automatic && gate.Ticket != null && gate.Ticket == input.Work?.TaskId))));
        }
        if (operation.StartsWith("marking-", StringComparison.Ordinal))
        {
            var attachments = await db.HomeworkAttachments.AsNoTracking().Where(a => a.HomeworkId == input.Id)
                .OrderBy(a => a.SortOrder).ThenBy(a => a.Id).ToArrayAsync(ct);
            var material = new Material(homework.Title ?? "Homework", homework.Subject, paths.Select(path =>
                new Source(path, null, previous.GetValueOrDefault(path)?.EditToken,
                    previous.GetValueOrDefault(path)?.DocumentJson)).ToArray(), version);
            async Task<IResult> SaveMarking(Preview[] rendered, Validation validation)
            {
                var taskRow = await CheckSubmissionAsync(scope, version, rendered, ct);
                if (taskRow != null) await AuthorizeAutomaticAsync(input.Id,taskRow,ct);
                var receiptId = Identity(scope.Student, input.Kind, input.Id, input.RequestId);
                var result = await PublishAsync(scope, homework, previous, paths, rendered, validation, receiptId, ct);
                if (taskRow != null) await FinishAsync(scope, taskRow, validation, ct);
                else await CloseInitialAsync(scope,ct);
                await tx!.CommitAsync(ct);
                return result;
            }
            return await MarkingAsync(scope, operation, material, Fingerprint(new { snapshot, attachments }),
                pos => practice.ReadImageAsync(paths[pos - 1], ct), SaveMarking, null, ct, homework, detail, attachments);
        }
        if (operation == "context")
        {
            var sample = await RenderAsync(new { action = "homework-review", example = true }, ct);
            return Reply(new
            {
                input.Kind, sample.Example,
                reviewPolicy = new { version = "review-2", coverage = "coverage-1", visual = VisualReading.Version,
                    assignmentVersion = homework.AssignmentVersion, pageOrder = "submission",
                    scopes = new[] { "required", "attempted", "excluded", "uncertain" },
                    material = new { homework.Title, instructions = homework.AssignmentInstructions ?? detail.AssignmentInstructions,
                        detail.SubmissionComments, pages = paths.Count } }, snapshot, homework.Id, homework.Subject, homework.Title,
                homework.Status, instructions = homework.AssignmentInstructions ?? detail.AssignmentInstructions,
                gradingType = homework.GradingType ?? "Points",
                maximum = homework.GradingType switch { "CommentOnly" => (decimal?)null, "Percentage" => 100m,
                    _ => homework.MaxScore ?? 100m },
                detail.SubmittedAt, detail.SubmissionComments, detail.ReviewedAt, detail.ReviewComments,
                gradeValue = detail.GradeValue ?? detail.Score, pages
            }, sample.Images);
        }
        if (snapshot != input.Snapshot) throw new ReviewConflict("Submission changed. Reload review context.");
        if (operation is "page" or "preview" or "prepare")
        {
            return await ProcessPageAsync(operation, input, snapshot, saved, bindings,
                paths.Select(path => previous.GetValueOrDefault(path)?.DocumentJson).ToArray(),
                position => practice.ReadImageAsync(paths[position - 1], ct), ct);
        }
        if (operation == "validate")
        {
            var mode = input.Mode ?? (input.ReplaceExisting ? "regrade" : "initial");
            if (mode == "regrade" && !input.ReplaceExisting || mode is not ("revision" or "initial" or "regrade") ||
                mode == "revision" && (homework.Status != 3 || !input.ReplaceExisting || !input.ConfirmSummary) ||
                mode == "initial" && input.ReplaceExisting)
                throw new ReviewConflict("For revision of reviewed work set replaceExisting and confirmSummary after checking feedback and grade.");
            var positions = mode == "revision" ? input.ChangedPages ??
                throw new ReviewConflict("List changedPages explicitly, even when empty.") : Enumerable.Range(1, paths.Count).ToArray();
            if (mode != "revision" && input.ChangedPages != null)
                throw new ReviewConflict("Only revision accepts changedPages.");
            var previews = Collect(input.PreviewTokens, positions, saved, bindings, input.Audits);
            if (!input.ReplaceExisting && (homework.Status == 3 || pages.Any(p => p.editToken != null) ||
                !string.IsNullOrWhiteSpace(detail.ReviewComments)))
                throw new ReviewConflict("This replaces prior work. Set replaceExisting only for an intended revision.");
            var comment = input.Comment?.Trim();
            if (string.IsNullOrEmpty(comment) || comment.Length > 80 || comment.Any(char.IsControl) ||
                comment.Count(c => "。！？!?".Contains(c)) > 2)
                throw new ReviewConflict("Use a short overall comment of one or two sentences.");
            var missingGrade = homework.GradingType != "CommentOnly" && !input.GradeValue.HasValue;
            if (input.DeferGrade && (!missingGrade || detail.GradeValue.HasValue || detail.Score.HasValue))
                throw new ReviewConflict("Only ungraded numeric work supports deferred scoring.");
            var needsGrade = missingGrade && !input.DeferGrade;
            if (!missingGrade)
                HomeworkDomainService.ValidateReviewGrade(homework.GradingType, homework.MaxScore, input.GradeValue);
            if (previews.Any(p => !p.Keep && p.CoverageStatus == null))
                throw new ReviewConflict("Prepare coverage for each changed page.");
            var unresolved = previews.Any(p => p.CoverageStatus == "pending" || !p.Complete ||
                p.Unclear.Length > 0 || p.NoAnswersReason == "unreadable");
            if (input.GradeValue.HasValue && unresolved)
                throw new ReviewConflict("Resolve unreadable work before grading numerically.");
            var validation = new Validation(input.PreviewTokens!, comment, input.GradeValue, mode, positions, input.DeferGrade, input.Audits);
            if (!needsGrade && positions.Length == 0 && comment == detail.ReviewComments && input.GradeValue == (detail.GradeValue ?? detail.Score))
                throw new ReviewConflict("Nothing changed.");
            // A teacher can inspect a page-by-page diagnostic without fabricating a score.
            // Only a fully validated grade may mint a publishable token.
            string[] blockers = !needsGrade ? [] : unresolved ? ["gradeRequired", "unresolvedEvidence"] : ["gradeRequired"];
            return Reply(new { ready = !needsGrade, blockers, gradeDeferred = input.DeferGrade,
                validationToken = needsGrade ? (Guid?)null : drafts.Put(snapshot, validation), comment, input.GradeValue,
                pages = previews.Select(p => new { p.Position, action = ActionOf(p), p.Complete, p.CoverageStatus, p.Changed, p.Checks, p.Crosses, p.Unclear, p.NoAnswersReason,
                    warnings = p.Placements.Where(m => m.Flags.Length > 0).Select(m => new { m.Ref, m.Flags }) }) });
        }
        if (operation != "submit") return Results.NotFound();
        var valid = drafts.Get<Validation>(input.ValidationToken, snapshot);
        var ready = Collect(valid.Tokens, valid.Positions, saved, bindings, valid.Audits);
        var task = await CheckSubmissionAsync(scope, version, ready, ct);
        if (task != null) await AuthorizeAutomaticAsync(input.Id,task,ct);
        var receipt = await PublishAsync(scope, homework, previous, paths, ready, valid, requestId, ct);
        if (task != null) await FinishAsync(scope, task, valid, ct);
        await tx!.CommitAsync(ct);
        return receipt;
    }

    private async Task<IResult> ProcessPageAsync(string operation, Input input, string snapshot, Preview?[] saved,
        string[] bindings, string?[] documents, Func<int, Task<byte[]>> fetch, CancellationToken ct)
    {
        var page = operation != "page" ? drafts.Get<Page>(input.PageToken, snapshot) : null;
        var position = page?.Position ?? input.Position;
        if (position < 1 || position > documents.Length) throw new ReviewConflict("Invalid page.");
        var image = await fetch(position);
        if (image is not ([255, 216, ..] or [137, 80, 78, 71, ..]) || image.Length > 16 * 1024 * 1024)
            throw new ReviewConflict("Unreadable original.");
        var hash = Convert.ToHexString(SHA256.HashData(image));
        if (page == null)
        {
            if (input.Crop != null && !ValidBox(input.Crop)) throw new ReviewConflict("Invalid crop.");
            var size = await RenderAsync(new { action = "homework-review", image, measure = true, input.Crop }, ct);
            if (input.Crop != null)
                return Reply(new { position, input.Crop, size.Width, size.Height,
                    coordinates = "map local fractions through crop to upright page" }, size.Images);
            return Reply(new { position, pageToken = drafts.Put(snapshot, new Page(position, hash, size.Width, size.Height, size.Signals ?? [])), size.Signals,
                size.Width, size.Height, size.RedInk, coordinates = "upright-image-fractions-top-left",
                previousDocument = documents[position - 1] }, Convert.ToBase64String(image));
        }
        if (hash != page.Hash) throw new ReviewConflict("Original changed. Read page again.");
        if (operation == "preview" && (input.DraftToken == null || input.Readings != null || input.Answers != null ||
            input.Regions != null || input.Repair || input.Resolutions != null || input.NoAnswersReason != null))
            throw new ReviewConflict("Preview only a prepared draft.");
        var result = Prepare(operation, snapshot, input, page, documents.Length);
        if (result.Reply != null) return result.Reply;
        return await PreviewAsync(snapshot, position, image, hash, page, result.Input,
            saved[position - 1], documents[position - 1], bindings[position - 1], ct);
    }
}
