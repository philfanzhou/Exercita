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
                a.X < 0 || a.Y < 0 || a.Width <= 0 || a.Height <= 0 || a.X + a.Width > 1 || a.Y + a.Height > 1)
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

    private async Task<IResult> PreviewAsync(string snapshot, int position, byte[] image, string hash, double aspect,
        Input input, CancellationToken ct)
    {
        ValidateAnswers(input.Answers, input.NoAnswersReason);
        var answers = input.Answers!;
        Placement[] preferred = [];
        if (input.BasePreviewToken is Guid token)
        {
            var prior = drafts.Latest<Preview>(snapshot, position, token);
            var updates = answers.ToDictionary(a => a.Ref);
            if (hash != prior.ImageHash || answers.Length == 0 ||
                updates.Keys.Except(prior.Answers.Select(a => a.Ref)).Any())
                throw new ReviewConflict("Patch existing refs on the same photo or preview the full page.");
            preferred = prior.Placements.Where(p => !updates.ContainsKey(p.Ref)).ToArray();
            answers = prior.Answers.Select(a => updates.GetValueOrDefault(a.Ref, a)).ToArray();
        }
        var geometry = answers.ToDictionary(a => a.Ref, a => Resolve(a, aspect));
        var rows = answers.Select(a => new
        {
            a.Ref, a.Judgement, a.X, a.Y, a.Width, a.Height, a.Hint, a.HintX, a.HintY, a.TargetKind,
            a.Anchor, a.Relation, a.Targets, ResolvedTargets = geometry[a.Ref].Boxes, geometry[a.Ref].Expanded
        });
        var render = await RenderAsync(new { action = "homework-review", image, answers = rows, preferred }, ct);
        var checks = answers.Count(a => a.Judgement == "correct");
        var unclear = answers.Where(a => a.Judgement == "unclear").Select(a => a.Ref).ToArray();
        var crosses = answers.Length - checks - unclear.Length;
        VerifyLayout(render, answers, geometry, aspect);
        var document = JsonNode.Parse(render.Document.GetRawText())!.AsObject();
        var batches = render.Placements.ToDictionary(p => p.Ref, p => (Guid?)p.BatchId);
        document["reviewEvidence"] = JsonSerializer.SerializeToNode(answers.Select(a => new
        {
            a.Ref, a.Judgement, a.X, a.Y, a.Width, a.Height, a.Target, a.TargetKind, a.TargetText,
            a.Anchor, a.Relation, a.Targets, ResolvedTargets = geometry[a.Ref].Boxes,
            LayoutFlags = render.Placements.FirstOrDefault(p => p.Ref == a.Ref)?.Flags,
            a.Correction, a.Reason, a.Hint, BatchId = batches.GetValueOrDefault(a.Ref)
        }), JsonSerializerOptions.Web);
        var json = document.ToJsonString(JsonSerializerOptions.Web);
        if (json.Length > 1_000_000) throw new ReviewConflict("Review exceeds the annotation document size limit.");
        var page = new Preview(position, json, checks, crosses, unclear,
            input.NoAnswersReason, answers, hash, render.Placements);
        var previewToken = drafts.SetPreview(snapshot, position, page, input.BasePreviewToken);
        return Reply(new { position, previewToken, checks, crosses, unclear, input.NoAnswersReason,
            render.Placements, warnings = render.Placements.Where(p => p.Flags.Length > 0)
                .Select(p => new { p.Ref, p.Flags, p.DetailIndex }) }, render.Images);
    }

    private Preview[] Collect(Guid[]? tokens, int count, string snapshot)
    {
        if (tokens == null || tokens.Length != count) throw new ReviewConflict("Preview every submission page.");
        var pages = tokens.Select((token, i) => drafts.Latest<Preview>(snapshot, i + 1, token)).ToArray();
        if (pages.Where((p, i) => p.Position != i + 1).Any())
            throw new ReviewConflict("Use exactly one preview per page in submission order.");
        if (pages.All(p => p.Checks + p.Crosses == 0))
            throw new ReviewConflict("No gradable answer positions. Do not publish a comment alone.");
        return pages;
    }

    private async Task<IResult> PublishAsync(Scope scope, HomeworkEntity homework,
        Dictionary<string, HomeworkAnnotationModel> previous, List<string> paths, Preview[] pages,
        Validation validation, CancellationToken ct)
    {
        var tokens = new List<Guid>();
        foreach (var page in pages)
        {
            var path = paths[page.Position - 1];
            var saved = await domain.SaveAnnotationAsync(homework.Id, path, page.Document, scope.Actor,
                previous.GetValueOrDefault(path)?.EditToken, ct, verifiedReview: true);
            tokens.Add(saved.EditToken);
        }
        if (!await domain.ReviewHomeworkAsync(homework.Id, scope.Actor.ToString(), validation.Comment,
            validation.Grade, homework.AssignmentVersion, ct))
            throw new ReviewConflict("Homework unavailable.");

        // Read the actual JSONB and review back before committing the encompassing transaction.
        var savedPages = (await domain.GetAnnotationsAsync(homework.Id, ct)).ToDictionary(p => p.SourceImagePath);
        var savedDetail = await db.HomeworkDetails.AsNoTracking().SingleAsync(d => d.HomeworkId == homework.Id, ct);
        if (savedDetail.ReviewComments != validation.Comment || savedDetail.GradeValue != validation.Grade ||
            savedDetail.ReviewedBy != scope.Actor || !savedDetail.ImagePaths.SequenceEqual(paths) ||
            !await db.Homeworks.AsNoTracking().AnyAsync(h => h.Id == homework.Id && h.Status == 3, ct) ||
            paths.Where((path, i) => !savedPages.TryGetValue(path, out var saved) || saved.EditToken != tokens[i] ||
                saved.UpdatedBy != scope.Actor ||
                !JsonNode.DeepEquals(JsonNode.Parse(saved.DocumentJson), JsonNode.Parse(pages[i].Document))).Any())
            throw new ReviewConflict("Stored review did not match the preview.");
        return Reply(new { verified = true, homework.Id, savedDetail.ReviewedAt, savedDetail.ReviewComments,
            savedDetail.GradeValue, pages = pages.Select((p, i) => new { p.Position, p.Checks, p.Crosses,
                p.Unclear, p.NoAnswersReason, editToken = tokens[i] }) });
    }
}
