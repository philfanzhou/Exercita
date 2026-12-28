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
        foreach (var a in answers)
        {
            if (a == null || string.IsNullOrWhiteSpace(a.Ref) || a.Ref.Length > 60 ||
                a.Judgement is not ("correct" or "wrong" or "missing" or "incomplete" or "unclear") ||
                a.X < 0 || a.Y < 0 || a.Width <= 0 || a.Height <= 0 || a.X + a.Width > 1 || a.Y + a.Height > 1)
                throw new ReviewConflict("Invalid answer reference, judgement or position.");
            if (a.Judgement is "correct" or "unclear")
            {
                if (a.Hint != null || a.HintX != null || a.HintY != null)
                    throw new ReviewConflict("Correct and unclear answers take no note.");
            }
            else if (string.IsNullOrWhiteSpace(a.Hint) || a.Hint.Length > 24 || a.Hint.Any(char.IsControl) ||
                     a.HintX.HasValue != a.HintY.HasValue || a.HintX is < 0 or > 1 || a.HintY is < 0 or > 1)
                throw new ReviewConflict("Give each error a short hint and either both hint coordinates or neither.");
        }
    }

    private async Task<IResult> PreviewAsync(string snapshot, int position, byte[] image, Input input, CancellationToken ct)
    {
        ValidateAnswers(input.Answers, input.NoAnswersReason);
        var answers = input.Answers!;
        var render = await RenderAsync(new { action = "homework-review", image, answers }, ct);
        var checks = answers.Count(a => a.Judgement == "correct");
        var unclear = answers.Where(a => a.Judgement == "unclear").Select(a => a.Ref).ToArray();
        var crosses = answers.Length - checks - unclear.Length;
        if (render.Document.GetProperty("marks").GetArrayLength() != checks + 3 * crosses)
            throw new ReviewConflict("Inconsistent annotation count.");
        var page = new Preview(position, render.Document.GetRawText(), checks, crosses, unclear, input.NoAnswersReason);
        return Reply(new { position, previewToken = drafts.SetPreview(snapshot, position, page), checks, crosses, unclear,
            input.NoAnswersReason }, render.Images);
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
                previous.GetValueOrDefault(path)?.EditToken, ct);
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
