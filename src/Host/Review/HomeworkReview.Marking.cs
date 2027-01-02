using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exercita.Database.Entities;
using Exercita.Domain.Services;
using Exercita.Domain.Models;
using Microsoft.EntityFrameworkCore;

namespace Exercita.Host.PhotoReviews;

public sealed partial class HomeworkReview
{
    internal static Guid Identity(params object[] components) =>
        new(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(components)).AsSpan(0, 16));

    private sealed record ImageRef(Guid SourceId, int Position, bool Extra = false);
    private sealed record Attachment(Guid Id, string Kind, string? DisplayName, int SortOrder, string? Url);
    private sealed record SheetView(string Kind, Guid Id, Guid StudentId, int? Subject, string Title,
        string Snapshot, ImageRef[] Pages, Attachment[] Attachments, string? Instructions, string? SubmissionComments,
        string? GradingType, decimal? Maximum, object? Items, MarkedResult? Result);
    private sealed record MarkedResult(Question[] Questions, string? Comment, decimal? GradeValue, int Revision,
        MarkingStatus Status);
    private sealed record PageIssue(Guid SourceId, int Position, LayoutWarning[] Warnings);
    private sealed record MarkingStatus(bool AllKnownAnswersDecided, bool AnnotationsComplete,
        string[] UnclearRefs, Guid[] IncompleteQuestions, PageIssue[] Layout, Guid[] SyncCandidates,
        Guid[] CheckCrops, Guid LastRequestId, ImageRef[] UnreferencedPages, string? PracticeState);

    private static ImageRef[] Unreferenced(Question[] questions, ImageRef[] pages)
    {
        var referenced = questions.SelectMany(q => q.Regions.Concat(q.Answers.SelectMany(Areas))).Select(a => a.SourceId).ToHashSet();
        return pages.Where(p => !referenced.Contains(p.SourceId)).ToArray();
    }

    private static MarkingStatus StatusOf(Question[] questions, Receipt[] receipts, Material material, ImageRef[] pages,
        string? practiceState)
    {
        var unclear = questions.SelectMany(q => q.Answers).Where(a => a.Judgement == "unclear").Select(a => a.Ref).ToArray();
        var incomplete = questions.Where(q => q.ContextMissing == true || q.Answers.Length == 0).Select(q => q.Id).ToArray();
        var layout = new List<PageIssue>();
        for (var i = 0; i < material.Pages.Length; i++)
        {
            if (material.Pages[i].Document is not { } json) continue;
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("reviewMeta", out var meta) && meta.TryGetProperty("layoutWarnings", out var node))
                layout.Add(new(pages[i].SourceId, i + 1, node.Deserialize<LayoutWarning[]>(MarkingJson)!));
        }
        var annotated = !layout.SelectMany(p => p.Warnings).Any(w => w.Code is "MARK_OMITTED" or "NOTE_OMITTED");
        return new(unclear.Length == 0 && incomplete.Length == 0, annotated, unclear, incomplete, layout.ToArray(),
            practiceState == null ? receipts.SelectMany(r => r.Changed).Distinct().ToArray() : [],
            practiceState == null ? receipts.LastOrDefault()?.CheckCrops ?? [] : [],
            receipts.LastOrDefault()?.RequestId ?? Guid.Empty, Unreferenced(questions, pages), practiceState);
    }

    private Task CloseInitialAsync(Scope scope, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE review_task SET state='superseded', result=jsonb_build_object('verified',true)
            WHERE owner='exercita' AND student_id={scope.Student.ToString()} AND kind={scope.Body.Kind}
                AND source_id={scope.Body.Id} AND payload->>'category'='initial'
                AND state IN ('pending','retrying','waiting_evidence')
            """, ct);

    private static MarkingPage? ReadPage(Source page)
    {
        if (page.Document == null) return null;
        using var doc = JsonDocument.Parse(page.Document);
        return doc.RootElement.TryGetProperty("marking", out var m) ? m.Deserialize<MarkingPage>(MarkingJson) : null;
    }

    private async Task<IResult> MarkingAsync(Scope scope, string op, Material material, string snapshot,
        Func<int, Task<byte[]>> fetch, Func<Preview[], Validation, Task<IResult>> save, Practice.Paper? paper,
        CancellationToken ct, HomeworkEntity? homework = null, HomeworkDetailEntity? detail = null,
        HomeworkAttachmentEntity[]? attachments = null)
    {
        var b = scope.Body;
        var images = material.Pages.Select((p, i) => new ImageRef(Identity(scope.Student, b.Kind, b.Id, p.Key, i), i + 1, p.Extra)).ToArray();
        var pages = images.Select(p => p.SourceId).ToArray();
        var prior = material.Pages.Select(ReadPage).ToArray();
        var old = prior.OfType<MarkingPage>().SelectMany(p => p.Questions).ToArray();
        var receipts = prior[0]?.Receipts ?? [];
        var view = new SheetView(b.Kind, b.Id, scope.Student, material.Subject, material.Title, snapshot, images,
            (attachments ?? []).Select(a => new Attachment(a.Id, a.Kind, a.DisplayName, a.SortOrder, a.Url)).ToArray(),
            homework?.AssignmentInstructions ?? detail?.AssignmentInstructions, detail?.SubmissionComments, homework?.GradingType,
            homework?.GradingType switch { "Percentage" => 100m, "CommentOnly" => null, _ => homework?.MaxScore },
            paper?.Items.Select(i => new { i.Id, i.Number, i.Region }),
            old.Length == 0 ? null : new(old, detail?.ReviewComments ?? paper?.Comment ?? prior[0]?.Comment, detail?.GradeValue, receipts.Length,
                StatusOf(old, receipts, material, images, paper?.State)));
        if (material.Subject == null && old.Any(q => q.Subject == null || !scope.Subjects.Contains(q.Subject.Value)))
            return Results.StatusCode(403);
        if (op == "marking-context") return Results.Json(view);
        if (b.Work != null && op == "marking-submit")
            CheckTarget(b.Work, material.Pages.Select(p => p.EditToken).ToArray());
        var digest = Fingerprint(new
        {
            scope.Actor,
            scope.Grant,
            b.Id,
            b.Kind,
            b.Snapshot,
            b.Questions,
            b.Work,
            b.GradeValue,
            b.Comment,
            b.DeferGrade,
            b.Mode
        });
        // Retain receipt identity for all previously supported submissions.
        if (b.ConfirmPractice) digest = Fingerprint(new { digest, b.ConfirmPractice });
        if (op == "marking-submit" && receipts.SingleOrDefault(r => r.RequestId == b.RequestId) is { } replay)
        {
            if (digest != replay.Digest) throw new ReviewConflict("Request ID reused with a different payload.");
            var pendingSync = await SyncAsync(scope, view, replay.Changed, ct);
            return Results.Json(new { b.Id, b.RequestId, verified = true, replayed = true, snapshot, view.Result, pendingSync });
        }
        if (b.Snapshot != snapshot) throw new ReviewConflict("Reload the current submission.");
        if (op == "marking-reconcile")
        {
            if (view.Result == null || b.Work != null || b.Questions != null || b.CropRegions != null ||
                b.Composition != null || b.Kind == "repractice" || b.Comment != null || b.Mode != null ||
                b.GradeValue != null || b.DeferGrade || b.MarkingQuestionId != Guid.Empty || b.SourceId != Guid.Empty)
                throw new ReviewConflict("Select an existing marking revision without edits.");
            var candidates = b.RequestId == Guid.Empty ? view.Result.Status.SyncCandidates :
                receipts.SingleOrDefault(r => r.RequestId == b.RequestId)?.Changed ??
                throw new ReviewConflict("Unknown submission request.");
            var pendingSync = await SyncAsync(scope, view, candidates, ct);
            return Results.Json(new { b.Id, snapshot, view.Result.Revision, checkedQuestionIds = candidates,
                pendingSync, synchronized = pendingSync.Length == 0 });
        }
        async Task<byte[]> Original(Guid sourceId)
        {
            var i = Array.IndexOf(pages, sourceId);
            if (i < 0)
            {
                var attachment = attachments?.SingleOrDefault(a => a.Id == sourceId && a.Kind == "image");
                if (attachment?.ImagePath == null) throw new ReviewConflict("Unknown source.");
                return await practice.ReadImageAsync(attachment.ImagePath, ct);
            }
            var bytes = await fetch(i + 1);
            if (material.Pages[i].Digest is { Length: 64 } expected &&
                !string.Equals(expected, Convert.ToHexString(SHA256.HashData(bytes)), StringComparison.OrdinalIgnoreCase))
                throw new ReviewConflict("Original changed.");
            return bytes;
        }
        if (op == "marking-page")
        {
            var image = await Original(b.SourceId);
            var size = await RenderAsync(new { action = "homework-review", image, measure = true }, ct);
            var index = Array.IndexOf(pages, b.SourceId);
            return Results.Json(new
            {
                b.SourceId,
                size.Width,
                size.Height,
                image,
                annotation = index < 0 ? null : JsonNode.Parse(material.Pages[index].Document ?? "null")?["marks"]
            });
        }
        if (op is "marking-collect" or "marking-recrop")
            return await CollectQuestionAsync(scope, view, Original, op == "marking-recrop", ct);
        if (op != "marking-submit") return Results.NotFound();
        var placement = b.Mode == "placement";
        var revision = b.Mode == "revision" || placement;
        if (placement && (homework?.Status != 3 || b.Work != null || b.Comment != null ||
            b.GradeValue != null || b.DeferGrade || paper != null))
            throw new ReviewConflict("Only change evidence placement on reviewed homework.");
        var upgrade = b.Mode == "upgrade";
        var hasPrior = material.Pages.Any(p => p.EditToken != null) || homework?.Status == 3;
        // A teacher may annotate a submitted photo before publishing the first assessment.
        var annotatedSubmission = b.Mode == "initial" && homework?.Status == 2 && paper == null &&
            hasPrior && prior.All(p => p == null) &&
            material.Pages.All(p => p.Document == null || IsManualPage(p.Document));
        if (upgrade && (!hasPrior || prior.Any(p => p != null) || b.Work != null || b.Comment != null ||
            b.GradeValue != null || b.DeferGrade || paper != null || homework is { Status: not 3 } ||
            material.Pages.Any(p => p.Document != null && !IsManualPage(p.Document))))
            throw new ReviewConflict("Upgrade only unstructured manual reviews without changing the assessment.");
        if (revision && material.Pages.Any(p => p.Document != null && ReadPage(p) == null))
            throw new ReviewConflict("Reload the complete reviewed source before editing.");
        if (b.CropRegions != null || b.Composition != null || b.RequestId == Guid.Empty || b.Mode is not (null or "initial" or "revision" or "upgrade" or "placement") ||
            revision != (old.Length != 0) || !revision && !upgrade && hasPrior && !annotatedSubmission)
            throw new ReviewConflict("Supply a request ID and explicitly revise existing marking results.");
        if (b.Questions == null || b.Questions.Any(q => q == null)) throw new ReviewConflict("Questions required.");
        // An initial ticket for a new full submission replaces the previous automatic result.
        // Ordinary feedback still edits only the targeted questions.
        var resubmission = revision && homework != null && b.Work?.Category == "initial";
        var questions = revision && !resubmission
            ? old.Where(q => !b.Questions.Any(n => n.Id == q.Id)).Concat(b.Questions).ToArray()
            : b.Questions;
        var issues = ValidateMarking(questions, pages, scope.Subjects,
            view.Attachments.Where(a => a.Kind == "image").Select(a => a.Id).ToArray());
        if (issues.Count != 0) return Results.UnprocessableEntity(new { code = "MARKING_VALIDATION_FAILED", errors = issues });
        foreach (var q in questions)
        {
            if (q.Subject != null && material.Subject != null && q.Subject != material.Subject ||
                material.Subject == null && q.Subject == null)
                throw new ReviewConflict("Each question must have an authorized subject consistent with its source.");
            if (material.Subject == null && old.Any(o => o.Id == q.Id && o.Subject != q.Subject))
                throw new ReviewConflict("A revision cannot change a question's subject.");
            if (!resubmission && old.SingleOrDefault(o => o.Id == q.Id) is { } previous &&
                previous.Answers.Any(a => !q.Answers.Any(n => n.EvidenceId == a.EvidenceId && n.Ref == a.Ref)))
                throw new ReviewConflict("Do not drop or reidentify existing responses.");
        }
        var comment = placement ? prior[0]?.Comment ?? "" : b.Comment?.Trim() ?? (revision ? view.Result?.Comment : null) ?? "";
        var grade = placement ? null : b.GradeValue ?? (revision ? detail?.GradeValue : null);
        if (comment.Length > 80 || comment.Any(char.IsControl)) throw new ReviewConflict("Invalid overall comment.");
        if (homework != null && !upgrade && !placement)
        {
            if (!b.DeferGrade) HomeworkDomainService.ValidateReviewGrade(homework.GradingType, homework.MaxScore, grade);
            else if (grade != null || homework.GradingType == "CommentOnly")
                throw new ReviewConflict("Only ungraded numeric work may defer scoring.");
            if (grade != null && questions.Any(q => q.ContextMissing == true || q.Answers.Length == 0 || q.Answers.Any(a => a.Judgement == "unclear")))
                throw new ReviewConflict("Resolve uncertain answers before numeric grading.");
        }
        else if (grade != null || b.DeferGrade) throw new ReviewConflict("Only homework accepts grades.");
        if (placement && (old.Length != questions.Length || old.Any(previous =>
            !questions.Any(current => current.Id == previous.Id && SemanticDigest(previous) == SemanticDigest(current)))))
            throw new ReviewConflict("A placement fix cannot add, remove or change a response.");
        if (revision && b.Work?.Category == "location" &&
            (old.Length != questions.Length || old.Any(q => SemanticDigest(q) != SemanticDigest(questions.Single(n => n.Id == q.Id))) ||
             grade != view.Result?.GradeValue || comment != (view.Result?.Comment ?? "")))
            throw new ReviewConflict("A placement fix cannot change the answer, grade or summary.");
        var all = questions.SelectMany(q => q.Answers.Select(a => (q, a, render: ToAnswer(q, a)))).ToArray();
        var changed = questions.Where(q => old.SingleOrDefault(o => o.Id == q.Id) is { } before &&
            SemanticDigest(q) != SemanticDigest(before)).Select(q => q.Id).ToArray();
        var checkCrops = questions.Where(q => q.HasError && q.ContextMissing == false &&
            old.SingleOrDefault(o => o.Id == q.Id) is { HasError: true } before &&
            CropDigest(q) != CropDigest(before)).Select(q => q.Id).ToArray();
        if (paper != null && (questions.Length != paper.Items.Count ||
            paper.Items.Any(i => questions.Count(q => q.Number == i.Number.ToString() && q.Answers.Length > 0) != 1)))
            throw new ReviewConflict("Cover each printed practice number with one question.");
        if (b.ConfirmPractice && (paper == null || paper.Disputed.Count > 0 ||
            questions.Any(q => q.ContextMissing == true || q.Answers.Any(a => a.Judgement == "unclear")) ||
            Unreferenced(questions, images).Length > 0))
            return Results.UnprocessableEntity(new { code = "PRACTICE_NOT_READY",
                message = "Save without confirmPractice until every item and page is accounted for and disputes are resolved." });
        var next = new List<Preview>();
        for (var i = 0; i < pages.Length; i++)
        {
            var source = material.Pages[i];
            var rows = all.Where(r => r.render.Page == pages[i]).ToArray();
            // Unlocated answers remain in the logical result. Never invent a box for the renderer.
            var answers = rows.Where(r => r.a.Position != null).Select(r => r.render.Value).ToArray();
            var unlocated = rows.Where(r => r.a.Position == null).Select(r => r.render.Value).ToArray();
            var local = new MarkingPage(questions.Where(q => q.Regions[0].SourceId == pages[i]).ToArray(),
                i == 0 ? [.. receipts, new(b.RequestId, digest, changed, checkCrops)] : [], i == 0 ? comment : null);
            var saved = source.Document == null ? null : Stored(new Exercita.Domain.Models.HomeworkAnnotationModel
            { DocumentJson = source.Document }, i + 1);
            if (revision && saved != null && unlocated.Length == 0 &&
                rows.All(r => old.Any(o => o.Id == r.q.Id && o.ContextMissing == r.q.ContextMissing)) &&
                Fingerprint(prior[i]!) == Fingerprint(local) &&
                Fingerprint(saved.Answers) == Fingerprint(answers))
            {
                next.Add(saved);
                continue;
            }
            if (revision && source.Document != null &&
                JsonNode.Parse(source.Document)?["reviewMeta"]?["origin"]?.ToString() != "marking")
                throw new ReviewConflict("This page contains manual changes.");
            var image = await Original(pages[i]);
            var hash = Convert.ToHexString(SHA256.HashData(image));
            var size = await RenderAsync(new { action = "homework-review", image, measure = true }, ct);
            var page = new Page(i + 1, hash, size.Width, size.Height, []);
            foreach (var answer in answers.Where(a => a.Anchor != null))
            {
                try { Resolve(answer, (double)size.Height / size.Width); }
                catch (ReviewConflict ex)
                {
                    issues.Add(new("INVALID_INSERTION", rows.Single(r => r.a.Ref == answer.Ref).q.Id, answer.Ref, "anchor", ex.Message));
                }
            }
            if (issues.Count > 0) continue;
            Preview preview = null!;
            await PreviewAsync(snapshot, i + 1, image, hash, page, b with
            {
                Answers = answers,
                NoAnswersReason = answers.Length == 0 ? "promptOnly" : null
            }, saved, source.Document, "", ct, p => preview = p);
            var json = JsonNode.Parse(preview.Document)!.AsObject();
            // Recovery provenance belongs to the source, not to a model or a particular revision.
            if (source.Document != null && JsonNode.Parse(source.Document)?["recovery"] is JsonObject recovery)
                json["recovery"] = recovery.DeepClone();
            if ((upgrade || annotatedSubmission) && source.Document != null)
            {
                var before = JsonNode.Parse(source.Document)!["marks"]!.AsArray();
                var after = json["marks"]!.AsArray();
                if (after.Count < before.Count || before.Where((mark, n) => !JsonNode.DeepEquals(mark, after[n])).Any())
                    throw new ReviewConflict("Manual marks changed.");
            }
            json["marking"] = JsonSerializer.SerializeToNode(local, MarkingJson);
            json["reviewMeta"]!["origin"] = "marking";
            var status = preview.Unclear.Length == 0 && unlocated.Length == 0 &&
                !rows.Any(r => r.q.ContextMissing == true) ? "checked" : "pending";
            json["reviewMeta"]!["coverage"] = new JsonObject { ["status"] = status, ["gaps"] = new JsonArray() };
            foreach (var node in json["reviewEvidence"]!.AsArray().OfType<JsonObject>())
            {
                var row = rows.Single(r => r.a.Ref == node["ref"]!.ToString());
                node["evidenceId"] = row.a.EvidenceId;
                node["markingQuestionId"] = row.q.Id;
            }
            next.Add(preview with
            {
                Document = json.ToJsonString(),
                CoverageStatus = status,
                Answers = [.. answers, .. unlocated],
                Unclear = [.. preview.Unclear, .. unlocated.Select(a => a.Ref)]
            });
        }
        if (issues.Count > 0) return Results.UnprocessableEntity(new { code = "MARKING_VALIDATION_FAILED", errors = issues });
        var validation = new Validation([], comment, grade, b.Mode ?? "initial",
            next.Where(p => !p.Keep).Select(p => p.Position).ToArray(), b.DeferGrade);
        await save(next.ToArray(), validation);
        var latest = await ReadSheetAsync(scope, ct);
        if (latest.Result == null || latest.Result.Revision < receipts.Length + 1)
            throw new ReviewConflict("Reload the committed result.");
        var remaining = await SyncAsync(scope, latest, changed, ct);
        return Results.Json(new { b.Id, b.RequestId, verified = true, replayed = false, latest.Snapshot, latest.Result, pendingSync = remaining });
    }

    private static bool IsManualPage(string document)
    {
        using var source = JsonDocument.Parse(document);
        var root = source.RootElement;
        return root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.Number &&
            version.TryGetInt32(out var value) && value == 1 &&
            root.TryGetProperty("marks", out var marks) && marks.ValueKind == JsonValueKind.Array &&
            root.EnumerateObject().All(p => p.Name is "version" or "marks");
    }

    private static string CropDigest(Question q) => Fingerprint(new
    {
        q.Regions,
        answers = q.Answers.Select(a => new { a.Position, a.EvidenceRegions })
    });

    private static string SemanticDigest(Question q) => Fingerprint(new
    {
        q.Number,
        q.Statement,
        q.Subject,
        q.ContextMissing,
        answers = q.Answers.Select(a => new
        {
            a.EvidenceId,
            a.Ref,
            a.Judgement,
            a.StudentAnswer,
            a.ReferenceAnswer,
            a.Reason,
            a.Basis
        })
    });

    private async Task<Guid[]> SyncAsync(Scope scope, SheetView sheet, Guid[] changed, CancellationToken ct)
    {
        if (changed.Length == 0 || sheet.Kind == "repractice" || sheet.Result == null) return [];
        var remaining = new List<Guid>();
        foreach (var question in sheet.Result.Questions.Where(q => changed.Contains(q.Id)))
        {
            try
            {
                await AdmissionAsync(scope, "sync", new
                {
                    requestId = Identity(sheet.Id, question.Id, sheet.Result.Revision, "sync"),
                    sheet.Snapshot,
                    sheet.Result.Revision,
                    question,
                    subject = sheet.Subject ?? question.Subject
                }, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested &&
                ex is HttpRequestException or ReviewConflict or OperationCanceledException or JsonException)
            {
                remaining.Add(question.Id);
            }
        }
        return remaining.ToArray();
    }

    private async Task<SheetView> ReadSheetAsync(Scope scope, CancellationToken ct)
    {
        var read = await ExecuteAsync(scope with { Write = false, Body = new(scope.Body.Id, Kind: scope.Body.Kind) },
            "marking-context", ct);
        return (read as IValueHttpResult)?.Value as SheetView ?? throw new ReviewConflict("Reload material.");
    }
}
