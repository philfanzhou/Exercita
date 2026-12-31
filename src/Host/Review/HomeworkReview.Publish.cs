using System.Text.Json;
using System.Text.Json.Nodes;
using Exercita.Database.Entities;
using Exercita.Domain.Models;
using Microsoft.EntityFrameworkCore;

namespace Exercita.Host.PhotoReviews;

public sealed partial class HomeworkReview
{
    public static void ValidateAnswers(Answer[]? answers, string? reason)
    {
        if (answers == null || answers.Length > 150 || (answers.Length == 0
            ? reason is not ("promptOnly" or "scratchOnly" or "unreadable") : reason != null))
            throw new ReviewConflict("Supply answer positions or explain a page with no answers.");
        var refs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var a in answers)
        {
            if (a == null || string.IsNullOrWhiteSpace(a.Ref) || a.Ref.Length > 60 ||
                !refs.Add(a.Ref) || a.Ref.Any(char.IsControl) || a.Ref != a.Ref.Trim() ||
                a.Judgement is not ("correct" or "wrong" or "missing" or "incomplete" or "unclear") ||
                a.X < 0 || a.Y < 0 || a.Width <= 0 || a.Height <= 0 || a.X + a.Width > 1.000000001 || a.Y + a.Height > 1.000000001)
                throw new ReviewConflict("Invalid answer reference, judgement or position.");
            ValidateSpots(a);
            if (a.TargetKind is not (null or "word" or "phrase" or "symbol" or "step" or "insertion") ||
                a.TargetKind != null && Spots(a).Length == 0 ||
                a.TargetKind == "insertion" && a.Judgement != "incomplete" ||
                new[] { a.TargetText, a.Correction, a.Reason }.Any(value => value != null &&
                    (value.Length > 120 || string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl))))
                throw new ReviewConflict("Use a supported target kind with a target and short evidence fields.");
            if (a.Judgement is "correct" or "unclear")
            {
                if (a.Correction != null || a.Reason != null || a.Hint != null || a.HintX != null || a.HintY != null)
                    throw new ReviewConflict("Correct and unclear answers take no note.");
            }
            else if (string.IsNullOrWhiteSpace(a.Hint) || a.Hint.Length > 60 || a.Hint.Any(char.IsControl) ||
                     a.HintX.HasValue != a.HintY.HasValue || a.HintX is < 0 or > 1 || a.HintY is < 0 or > 1)
                throw new ReviewConflict("Give each error a short hint and either both hint coordinates or neither.");
        }
    }

    private async Task<IResult> PreviewAsync(string snapshot, int position, byte[] image, string hash, Page source,
        Input input, Preview? saved, string? previous, string binding, CancellationToken ct, Action<Preview>? capture = null)
    {
        var aspect = (double)source.Height / source.Width;
        ValidateAnswers(input.Answers, input.NoAnswersReason);
        var answers = input.Answers!;
        var patch = saved is { Complete: true } && saved.ImageHash == hash && saved.Answers.Length > 0;
        var (changed, frozen) = patch ? Compare(saved!, answers) :
            (answers.Select(a => a.Ref).ToArray(), Array.Empty<object>());
        var old = previous == null ? null : JsonNode.Parse(previous);
        var automated = old?["reviewMeta"]?["origin"]?.ToString() is "mcp" or "marking"
            ? old["reviewEvidence"]?.AsArray().Select(e => e?["batchId"]?.ToString()).OfType<string>().ToHashSet() : null;
        var preserved = old?["marks"]?.AsArray()
            .Where(m => automated?.Contains(m?["batchId"]?.ToString() ?? "") != true).ToArray() ?? [];
        var geometry = answers.ToDictionary(a => a.Ref, a => Resolve(a, aspect));
        var rows = answers.Select(a => new
        {
            a.Ref, a.Judgement, a.X, a.Y, a.Width, a.Height, a.Hint, a.HintX, a.HintY, a.TargetKind,
            a.Anchor, a.Relation, a.Targets, ResolvedTargets = geometry[a.Ref].Boxes, geometry[a.Ref].Expanded
        });
        var detailRefs = SelectDetails(input, answers);
        var render = await RenderAsync(new { action = "homework-review", image, nativeMarking = capture != null, answers = rows, preserved, frozen, detailRefs,
            before = patch ? JsonNode.Parse(saved!.Document)!["marks"] : null }, ct);
        var checks = answers.Count(a => a.Judgement == "correct");
        var unclear = answers.Where(a => a.Judgement == "unclear").Select(a => a.Ref).ToArray();
        var crosses = answers.Length - checks - unclear.Length;
        var warnings = capture == null ? [] : render.Warnings ?? Array.Empty<LayoutWarning>();
        var omitted = warnings.Where(w => w.Code == "MARK_OMITTED").Select(w => w.AnswerRef).ToHashSet();
        VerifyLayout(render, answers.Where(a => !omitted.Contains(a.Ref)).ToArray(), geometry, aspect);
        var document = JsonNode.Parse(render.Document.GetRawText())!.AsObject();
        foreach (var mark in preserved.Reverse()) document["marks"]!.AsArray().Insert(0, mark?.DeepClone());
        var batches = render.Placements.ToDictionary(p => p.Ref, p => (Guid?)p.BatchId);
        document["reviewEvidence"] = JsonSerializer.SerializeToNode(answers.Select(a => new
        {
            a.Ref, a.Judgement, a.X, a.Y, a.Width, a.Height, a.Target, a.TargetKind, a.TargetText,
            a.Anchor, a.Relation, a.Targets, ResolvedTargets = geometry[a.Ref].Boxes,
            LayoutFlags = render.Placements.FirstOrDefault(p => p.Ref == a.Ref)?.Flags,
            a.Correction, a.Reason, a.Hint, a.Basis, a.Evidence, BatchId = batches.GetValueOrDefault(a.Ref)
        }), JsonSerializerOptions.Web);
        document["reviewMeta"] = JsonSerializer.SerializeToNode(new
        {
            schemaVersion = 1, skillVersion = Skill.Split('/')[1], source = new { input.Kind, input.Id, position }, origin = "mcp", evidenceState = "complete",
            sourceHash = hash, sourceWidth = source.Width, sourceHeight = source.Height, input.NoAnswersReason
        }, JsonSerializerOptions.Web);
        if (warnings.Length > 0)
            document["reviewMeta"]!["layoutWarnings"] = JsonSerializer.SerializeToNode(warnings, JsonSerializerOptions.Web);
        if (input.Coverage != null)
            document["reviewMeta"]!["coverage"] = JsonSerializer.SerializeToNode(input.Coverage, JsonSerializerOptions.Web);
        if (input.Excluded is { Length: > 0 })
            document["reviewMeta"]!["excluded"] = JsonSerializer.SerializeToNode(input.Excluded, JsonSerializerOptions.Web);
        if (answers.Any(a => a.Evidence != null))
        {
            document["reviewMeta"]!["policyVersion"] = "review-2";
            var refs = answers.Select(a => a.Ref).Concat(answers.SelectMany(a =>
                a.Evidence?.Consequences.Select(child => child.Position.Reading.Ref) ?? []));
            if (refs.Distinct().Count() != refs.Count())
                throw new ReviewConflict("Duplicate response in linked errors.");
        }
        var prior = old?["reviewMeta"]?["sourceHash"]?.ToString() == hash ? old?["reviewEvidence"]?.AsArray() : null;
        var run = Guid.NewGuid();
        document["reviewMeta"]!["reviewRunId"] = run;
        foreach (var node in document["reviewEvidence"]!.AsArray().OfType<JsonObject>())
        {
            var reference = node["ref"]!.ToString();
            var previousAnswer = prior?.OfType<JsonObject>().FirstOrDefault(x => x["ref"]?.ToString() == reference);
            if (previousAnswer != null && !changed.Contains(reference))
            {
                foreach (var name in new[] { "evidenceId", "revision", "quality", "reviewRunId", "audit", "markingQuestionId" })
                    if (previousAnswer.ContainsKey(name)) node[name] = previousAnswer[name]?.DeepClone();
                continue;
            }
            var same = previousAnswer != null && previousAnswer["evidenceId"] != null &&
                previousAnswer["evidence"]?["position"]?["reading"]?["question"]?.ToString() ==
                node["evidence"]?["position"]?["reading"]?["question"]?.ToString();
            node["evidenceId"] = same ? previousAnswer!["evidenceId"]!.DeepClone() : JsonValue.Create(Guid.NewGuid());
            var semanticChange = previousAnswer == null || new[] { "judgement", "correction", "basis", "evidence" }
                .Any(k => !JsonNode.DeepEquals(previousAnswer[k], node[k]));
            node["revision"] = same ? (previousAnswer!["revision"]?.GetValue<int>() ?? 1) + (semanticChange ? 1 : 0) : 1;
            node["quality"] = node["judgement"]!.ToString() == "unclear" ? "uncertain" : "valid";
            node["reviewRunId"] = run;
        }
        if (patch) VerifyPreserved(saved!, document, changed);
        var json = document.ToJsonString(JsonSerializerOptions.Web);
        if (json.Length > 1_000_000) throw new ReviewConflict("Review exceeds the annotation document size limit.");
        var page = new Preview(position, json, checks, crosses, unclear,
            input.NoAnswersReason, answers, hash, render.Placements, Changed: changed, Patched: patch, CoverageStatus: input.Coverage?.Status);
        if (capture != null)
        {
            capture(page);
            return Results.Ok();
        }
        var previewToken = drafts.SetPreview(snapshot, position, page, null, binding);
        return Reply(new { position, previewToken, previewHash = PreviewHash(page, previewToken), changed, coverage = input.Coverage, frozenCount = frozen.Length, checks, crosses, unclear, input.NoAnswersReason,
            render.Placements, warnings = render.Placements.Where(p => p.Flags.Length > 0)
                .Select(p => new { p.Ref, p.Flags, p.DetailIndex }) }, render.Images);
    }

    private static void VerifyPreserved(Preview prior, JsonObject document, string[] changed)
    {
        var old = JsonNode.Parse(prior.Document)!;
        foreach (var evidence in old["reviewEvidence"]?.AsArray() ?? new JsonArray())
        {
            var key = evidence!["ref"]!.GetValue<string>();
            if (changed.Contains(key)) continue;
            var item = document["reviewEvidence"]!.AsArray().SingleOrDefault(e => e!["ref"]!.GetValue<string>() == key);
            // Do not upgrade an untouched legacy batch during a mixed revision.
            foreach (var name in new[] { "basis", "evidence" })
                if (!evidence!.AsObject().ContainsKey(name) && item![name] == null) item.AsObject().Remove(name);
            if (!JsonNode.DeepEquals(evidence, item))
                throw new ReviewConflict("Frozen evidence changed.");
            if (evidence["batchId"] is not { } id) continue;
            JsonArray Group(JsonNode doc) => new(doc["marks"]!.AsArray()
                .Where(m => JsonNode.DeepEquals(m!["batchId"], id)).Select(m => m!.DeepClone()).ToArray());
            if (!JsonNode.DeepEquals(Group(old), Group(document)))
                throw new ReviewConflict("Frozen marks changed.");
        }
    }

    private async Task<IResult> PublishAsync(Scope scope, HomeworkEntity homework,
        Dictionary<string, HomeworkAnnotationModel> previous, List<string> paths, Preview[] pages,
        Validation validation, Guid requestId, CancellationToken ct)
    {
        var tokens = new List<Guid>();
        foreach (var page in pages)
        {
            var path = paths[page.Position - 1];
            if (page.Keep)
            {
                tokens.Add(previous[path].EditToken);
                continue;
            }
            var saved = await domain.SaveAnnotationAsync(homework.Id, path, page.Document, scope.Actor,
                previous.GetValueOrDefault(path)?.EditToken, ct, verifiedReview: true);
            tokens.Add(saved.EditToken);
        }
        var audit = " " + JsonSerializer.Serialize(new
        {
            source = scope.Body.Questions == null ? "mcp" : "marking", skill = Skill.Split('/')[1], validation.Deferred, validation.Mode, requestId, changedPages = validation.Positions,
            keptPages = pages.Where(p => p.Keep).Select(p => p.Position),
            editedAnswers = pages.Sum(p => p.Changed?.Length ?? 0)
        });
        var preserveAssessment = scope.Body.Questions != null && validation.Mode is "upgrade" or "placement";
        if (!preserveAssessment && !await domain.ReviewHomeworkAsync(homework.Id, scope.Actor.ToString(), validation.Comment,
            validation.Grade, homework.AssignmentVersion, ct, requestId, audit, validation.Deferred))
            throw new ReviewConflict("Homework unavailable.");

        // Read the actual JSONB and review back before committing the encompassing transaction.
        var savedPages = (await domain.GetAnnotationsAsync(homework.Id, ct)).ToDictionary(p => p.SourceImagePath);
        var savedDetail = await db.HomeworkDetails.AsNoTracking().SingleAsync(d => d.HomeworkId == homework.Id, ct);
        if ((!preserveAssessment && ((savedDetail.ReviewComments ?? string.Empty) != validation.Comment ||
            savedDetail.GradeValue != validation.Grade || savedDetail.ReviewedBy != scope.Actor)) ||
            !savedDetail.ImagePaths.SequenceEqual(paths) ||
            !await db.Homeworks.AsNoTracking().AnyAsync(h => h.Id == homework.Id && h.Status == 3, ct) ||
            paths.Where((path, i) => !savedPages.TryGetValue(path, out var saved) || saved.EditToken != tokens[i] ||
                (pages[i].Keep ? saved.UpdatedBy != previous[path].UpdatedBy ||
                    saved.UpdatedAt != previous[path].UpdatedAt || saved.Id != previous[path].Id : saved.UpdatedBy != scope.Actor) ||
                !JsonNode.DeepEquals(JsonNode.Parse(saved.DocumentJson), JsonNode.Parse(pages[i].Document))).Any())
            throw new ReviewConflict("Stored review did not match the preview.");
        return Reply(new { verified = true, requestId, homework.Id, savedDetail.ReviewedAt, savedDetail.ReviewComments,
            savedDetail.GradeValue, gradeDeferred = validation.Deferred, pages = pages.Select((p, i) => new { p.Position, action = ActionOf(p), p.Complete, p.Changed, p.Checks, p.Crosses,
                p.Unclear, p.NoAnswersReason, editToken = tokens[i] }) });
    }
}
