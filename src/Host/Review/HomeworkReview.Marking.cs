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

    private sealed record ImageRef(Guid SourceId, int Position);
    private sealed record Attachment(Guid Id, string Kind, string? DisplayName, int SortOrder, string? Url);
    private sealed record SheetView(string Kind, Guid Id, Guid StudentId, int? Subject, string Title,
        string Snapshot, ImageRef[] Pages, Attachment[] Attachments, string? Instructions, string? SubmissionComments,
        string? GradingType, decimal? Maximum, object? Items, MarkedResult? Result);
    private sealed record MarkedResult(Question[] Questions, string? Comment, decimal? GradeValue, int Revision);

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
        var images = material.Pages.Select((p, i) => new ImageRef(Identity(scope.Student, b.Kind, b.Id, p.Key, i), i + 1)).ToArray();
        var pages = images.Select(p => p.SourceId).ToArray();
        var prior = material.Pages.Select(ReadPage).ToArray();
        var old = prior.OfType<MarkingPage>().SelectMany(p => p.Questions).ToArray();
        var receipts = prior[0]?.Receipts ?? [];
        var view = new SheetView(b.Kind, b.Id, scope.Student, material.Subject, material.Title, snapshot, images,
            (attachments ?? []).Select(a => new Attachment(a.Id, a.Kind, a.DisplayName, a.SortOrder, a.Url)).ToArray(),
            homework?.AssignmentInstructions ?? detail?.AssignmentInstructions, detail?.SubmissionComments, homework?.GradingType,
            homework?.GradingType switch { "Percentage" => 100m, "CommentOnly" => null, _ => homework?.MaxScore },
            paper?.Items.Select(i => new { i.Id, i.Number, i.Region }),
            old.Length == 0 ? null : new(old, detail?.ReviewComments ?? paper?.Comment ?? prior[0]?.Comment, detail?.GradeValue, receipts.Length));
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
        if (op == "marking-submit" && receipts.SingleOrDefault(r => r.RequestId == b.RequestId) is { } replay)
        {
            if (digest != replay.Digest) throw new ReviewConflict("Request ID reused with a different payload.");
            var pendingSync = await SyncAsync(scope, view, replay.Changed, ct);
            return Results.Json(new { b.Id, b.RequestId, verified = true, replayed = true, snapshot, view.Result, pendingSync });
        }
        if (b.Snapshot != snapshot) throw new ReviewConflict("Reload the current submission.");
        async Task<byte[]> Original(Guid sourceId)
        {
            var i = Array.IndexOf(pages, sourceId);
            if (i < 0)
            {
                var attachment = attachments?.SingleOrDefault(a => a.Id == sourceId && a.Kind == "image");
                if (attachment?.ImagePath == null) throw new ReviewConflict("Unknown source.");
                using var client = clients.CreateClient("review-images");
                return await client.GetByteArrayAsync("/api/oss/homework-image-content?objectPath=" +
                    Uri.EscapeDataString(attachment.ImagePath), ct);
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
        var revision = b.Mode == "revision";
        if (revision && material.Pages.Any(p => p.Document != null && ReadPage(p) == null))
            throw new ReviewConflict("Reload the complete reviewed source before editing.");
        if (b.CropRegions != null || b.Composition != null || b.RequestId == Guid.Empty || b.Mode is not (null or "initial" or "revision") ||
            revision != (old.Length != 0) || !revision && (material.Pages.Any(p => p.EditToken != null) || homework?.Status == 3))
            throw new ReviewConflict("Supply a request ID and explicitly revise existing marking results.");
        if (b.Questions == null || b.Questions.Any(q => q == null)) throw new ReviewConflict("Questions required.");
        var questions = revision ? old.Where(q => !b.Questions.Any(n => n.Id == q.Id)).Concat(b.Questions).ToArray() : b.Questions;
        var issues = ValidateMarking(questions, pages, scope.Subjects,
            view.Attachments.Where(a => a.Kind == "image").Select(a => a.Id).ToArray());
        if (issues.Count != 0) return Results.UnprocessableEntity(new { code = "MARKING_VALIDATION_FAILED", errors = issues });
        foreach (var q in questions)
        {
            if (q.Subject != null && material.Subject != null && q.Subject != material.Subject ||
                material.Subject == null && q.Subject == null)
                throw new ReviewConflict("Each question must have an authorized subject consistent with its source.");
            if (old.SingleOrDefault(o => o.Id == q.Id) is { } previous &&
                previous.Answers.Any(a => !q.Answers.Any(n => n.EvidenceId == a.EvidenceId && n.Ref == a.Ref)))
                throw new ReviewConflict("Do not drop or reidentify existing responses.");
        }
        var comment = b.Comment?.Trim() ?? (revision ? view.Result?.Comment : null) ?? "";
        var grade = b.GradeValue ?? (revision ? detail?.GradeValue : null);
        if (comment.Length > 80 || comment.Any(char.IsControl)) throw new ReviewConflict("Invalid overall comment.");
        if (homework != null)
        {
            if (!b.DeferGrade) HomeworkDomainService.ValidateReviewGrade(homework.GradingType, homework.MaxScore, grade);
            else if (grade != null || homework.GradingType == "CommentOnly")
                throw new ReviewConflict("Only ungraded numeric work may defer scoring.");
            if (grade != null && questions.Any(q => q.Answers.Any(a => a.Judgement == "unclear")))
                throw new ReviewConflict("Resolve uncertain answers before numeric grading.");
        }
        else if (grade != null || b.DeferGrade) throw new ReviewConflict("Only homework accepts grades.");
        if (revision && b.Work?.Category == "location" &&
            (old.Length != questions.Length || old.Any(q => SemanticDigest(q) != SemanticDigest(questions.Single(n => n.Id == q.Id))) ||
             grade != view.Result?.GradeValue || comment != (view.Result?.Comment ?? "")))
            throw new ReviewConflict("A placement fix cannot change the answer, grade or summary.");
        var all = questions.SelectMany(q => q.Answers.Select(a => (q, a, render: ToAnswer(q, a)))).ToArray();
        var changed = questions.Where(q => old.SingleOrDefault(o => o.Id == q.Id) is { } before &&
            SemanticDigest(q) != SemanticDigest(before)).Select(q => q.Id).ToArray();
        if (paper != null && (questions.Length != paper.Items.Count ||
            paper.Items.Any(i => questions.Count(q => q.Number == i.Number.ToString() && q.Answers.Length > 0) != 1)))
            throw new ReviewConflict("Cover each printed practice number with one question.");
        var next = new List<Preview>();
        for (var i = 0; i < pages.Length; i++)
        {
            var source = material.Pages[i];
            var rows = all.Where(r => r.render.Page == pages[i]).ToArray();
            // Unlocated answers remain in the logical result. Never invent a box for the renderer.
            var answers = rows.Where(r => r.a.Position != null).Select(r => r.render.Value).ToArray();
            var unlocated = rows.Where(r => r.a.Position == null).Select(r => r.render.Value).ToArray();
            var local = new MarkingPage(questions.Where(q => q.Regions[0].SourceId == pages[i]).ToArray(),
                i == 0 ? [.. receipts, new(b.RequestId, digest, changed)] : [], i == 0 ? comment : null);
            var saved = source.Document == null ? null : Stored(new Exercita.Domain.Models.HomeworkAnnotationModel
            { DocumentJson = source.Document }, i + 1);
            if (revision && saved != null && unlocated.Length == 0 && Fingerprint(prior[i]!) == Fingerprint(local) &&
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
            Preview preview = null!;
            await PreviewAsync(snapshot, i + 1, image, hash, page, b with
            {
                Answers = answers,
                NoAnswersReason = answers.Length == 0 ? "promptOnly" : null
            }, saved, source.Document, "", ct, p => preview = p);
            var json = JsonNode.Parse(preview.Document)!.AsObject();
            json["marking"] = JsonSerializer.SerializeToNode(local, MarkingJson);
            json["reviewMeta"]!["origin"] = "marking";
            var status = preview.Unclear.Length == 0 && unlocated.Length == 0 ? "checked" : "pending";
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
        var validation = new Validation([], comment, grade, revision ? "revision" : "initial",
            next.Where(p => !p.Keep).Select(p => p.Position).ToArray(), b.DeferGrade);
        await save(next.ToArray(), validation);
        var latest = await ReadSheetAsync(scope, ct);
        if (latest.Result == null || latest.Result.Revision < receipts.Length + 1)
            throw new ReviewConflict("Reload the committed result.");
        var remaining = await SyncAsync(scope, latest, changed, ct);
        return Results.Json(new { b.Id, b.RequestId, verified = true, replayed = false, latest.Snapshot, latest.Result, pendingSync = remaining });
    }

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
