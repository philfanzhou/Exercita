using System.Text.Json;
using Exercita.Database.Entities;
using Exercita.Domain.Models;
using Microsoft.EntityFrameworkCore;

namespace Exercita.Host.PhotoReviews;

public sealed partial class HomeworkReview
{
    private async Task<IResult> PracticeAsync(Scope scope, string operation, CancellationToken ct)
    {
        var input = scope.Body;
        // Normal homework filters hide practice records and their annotations. Re-establish
        // the complete tenant, subject, type and deletion predicate before reading either.
        var tasks = db.Homeworks.IgnoreQueryFilters().Where(t => t.DeletedAt == null &&
            t.HomeworkType == Practice.Kind && t.StudentId == scope.Student.ToString() && scope.Subjects.Contains(t.Subject));
        var query = db.PracticeDocuments.Where(d => d.StudentId == scope.Student.ToString() &&
            d.Kind == "paper" && tasks.Any(t => t.Id == d.Id && t.Subject == d.Subject) && scope.Subjects.Contains(d.Subject) &&
            (d.State == Practice.Submitted || d.State == Practice.Failed ||
             d.State == Practice.Review || d.State == Practice.Completed));
        if (operation == "list")
        {
            if (input.PendingOnly) query = query.Where(d => d.State == Practice.Submitted || d.State == Practice.Failed);
            var docs = await query.AsNoTracking().Where(d => input.Subject == null || d.Subject == input.Subject)
                .OrderBy(d => d.Id).Skip(input.Offset).Take(101).ToArrayAsync(ct);
            return Reply(new { candidates = docs.Take(100).Select(d =>
            {
                var p = d.Read<Practice.Paper>();
                return new { d.Id, p.Title, d.Subject, d.State, p.SubmittedAt };
            }), next = docs.Length > 100 ? input.Offset + 100 : (int?)null });
        }
        await using var tx = operation is "submit" or "marking-submit" ? await db.Database.BeginTransactionAsync(ct) : null;
        if (tx != null)
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM homework_practice WHERE id={input.Id} FOR UPDATE", ct);
        var doc = await query.SingleOrDefaultAsync(d => d.Id == input.Id, ct);
        if (doc == null) return Results.NotFound();
        var paper = doc.Read<Practice.Paper>();
        if (paper.Id != doc.Id || paper.StudentId != doc.StudentId || paper.Subject != doc.Subject ||
            paper.State != doc.State || paper.PageCount != paper.Pages.Count ||
            !Enumerable.Range(1,paper.PageCount).All(paper.Pages.ContainsKey)) throw new ReviewConflict("Incomplete practice paper.");
        var prior = await db.HomeworkAnnotations.IgnoreQueryFilters().Where(a => a.HomeworkId == input.Id)
            .ToDictionaryAsync(a => a.SourceImagePath, ct);
        var sources = paper.Pages.OrderBy(p => p.Key).Select(p =>
        {
            var key = $"uploads/homework/{paper.Id}/{paper.StudentId}/{p.Value.Part:N}.jpg";
            var annotation = prior.GetValueOrDefault(key);
            return new Source(key, p.Value.Digest, annotation?.EditToken, annotation?.DocumentJson);
        }).ToArray();
        var material = new Material(paper.Title, doc.Subject, sources, Fingerprint(new
        {
            doc.Version, pages = sources.Select(s => new { s.Key, s.Digest, s.EditToken })
        }));
        if (IsWork(operation))
        {
            if (operation == "feedback" && input.Work?.Question is Guid question &&
                !paper.Items.Any(i => i.Id == question))
                throw new ReviewConflict("Unknown practice item.");
            CheckTarget(input.Work, sources.Select(s => s.EditToken).ToArray());
            return Reply(await Queue(scope).Execute(operation, paper.Subject, material.Revision, ct,
                canStart: paper.State is Practice.Submitted or Practice.Failed));
        }
        async Task<IResult> Save(Preview[] pages, Validation validation)
        {
            var work = await CheckSubmissionAsync(scope, material.Revision, pages, ct);
            if (work != null && ReviewWork.ReviewQueueStore.Target(work).Question is Guid question &&
                !paper.Items.Any(i => i.Id == question && pages.Any(p => !p.Keep &&
                    p.Position >= i.Region.Start && p.Position <= i.Region.End)))
                throw new ReviewConflict("The disputed practice item was not revised.");
            ApplyResults(paper, pages);
            if (validation.Comment.Length > 0) paper.Comment = validation.Comment;
            if (paper.State != Practice.Completed) paper.State = Practice.Review;
            if (input.ConfirmPractice && paper.State == Practice.Review)
                paper.Confirm("agent:" + scope.Actor);
            if (work != null && input.Work?.Adopt == true && paper.State == Practice.Review)
            {
                paper.AutoAccepted = paper.Items.Where(i => i.Result?.Outcome is "correct" or "wrong" or "blank" &&
                    pages.Where(p => p.Position >= i.Region.Start && p.Position <= i.Region.End)
                        .All(p => p.CoverageStatus != "pending" && p.Complete)).Select(i => i.Id).ToArray();
                if (paper.AutoAccepted.Length == paper.Items.Count) paper.Confirm("agent:" + scope.Actor);
            }
            doc.State = paper.State;
            doc.Due = null;
            doc.Write(paper);
            var task = await tasks.SingleAsync(t => t.Id == paper.Id && t.Subject == doc.Subject, ct);
            task.UpdatedAt = DateTimeOffset.UtcNow;
            if (paper.State == Practice.Completed) task.Status = 3;
            foreach (var page in pages.Where(p => !p.Keep))
            {
                var path = sources[page.Position-1].Key;
                if (!prior.TryGetValue(path, out var annotation))
                {
                    annotation = new HomeworkAnnotationEntity { Id = Guid.NewGuid(), HomeworkId = doc.Id,
                        SourceImagePath = path, CreatedAt = task.UpdatedAt.Value };
                    db.HomeworkAnnotations.Add(annotation);
                }
                annotation.DocumentJson = page.Document;
                annotation.EditToken = Guid.NewGuid();
                annotation.UpdatedBy = scope.Actor;
                annotation.UpdatedAt = task.UpdatedAt.Value;
            }
            await db.SaveChangesAsync(ct);
            var persisted = await db.PracticeDocuments.AsNoTracking().SingleAsync(d => d.Id == doc.Id, ct);
            if (persisted.State != paper.State || persisted.Read<Practice.Paper>().State != persisted.State)
                throw new ReviewConflict("Practice state readback failed.");
            var saved = await db.HomeworkAnnotations.IgnoreQueryFilters().AsNoTracking().Where(a => a.HomeworkId == input.Id)
                .ToDictionaryAsync(a => a.SourceImagePath, ct);
            if (pages.Any(p => !saved.TryGetValue(sources[p.Position-1].Key, out var a) ||
                !JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(p.Document),
                    JsonSerializer.Deserialize<JsonElement>(a.DocumentJson))))
                throw new ReviewConflict("Practice annotation readback failed.");
            if (work != null) await FinishAsync(scope, work, validation, ct);
            else if (operation == "marking-submit") await CloseInitialAsync(scope,ct);
            await tx!.CommitAsync(ct);
            return Reply(new { verified = true, doc.Id, doc.Version, paper.State, paper.ConfirmedAt });
        }
        return await ReviewAsync(scope, operation, material, pos => practice
            .PhotoAsync(paper, paper.Pages[pos].Part, ct), Save, paper, ct);
    }

    private static void ApplyResults(Practice.Paper paper, Preview[] pages)
    {
        var mapped = new List<(Practice.Item Item, int Page, Reading Reading, string Verdict,
            string? Correction, string? Reason, string? Hint)>();
        foreach (var page in pages)
        {
            void Add(Reading r, string judgement, string? correction, string? reason, string? hint)
            {
                var item = paper.Items.SingleOrDefault(i => i.Number.ToString() == r.Question);
                if (item == null || page.Position < item.Region.Start || page.Position > item.Region.End)
                    throw new ReviewConflict("Use the printed practice number within the assigned page range.");
                mapped.Add((item, page.Position, r, judgement switch
                {
                    "missing" => "blank", "incomplete" => "wrong", "unclear" => "uncertain", _ => judgement
                }, correction, reason, hint));
            }
            foreach (var a in page.Answers)
            {
                var proof = a.Evidence ?? throw new ReviewConflict("Prepare all practice items before publishing.");
                Add(proof.Position.Reading, a.Judgement, a.Correction, a.Reason, a.Hint);
                foreach (var c in proof.Consequences)
                    Add(c.Position.Reading, c.Judgement, c.Correction, c.Reason, null);
            }
        }
        foreach (var item in paper.Items)
        {
            var rows = mapped.Where(t => t.Item == item).ToArray();
            if (rows.Length == 0 || rows.DistinctBy(r => r.Reading.Ref).Count() != rows.Length)
                throw new ReviewConflict($"Missing or repeated response for practice item {item.Number}.");
            if (item.Result != null && pages.All(p => p.Keep || p.Position < item.Region.Start || p.Position > item.Region.End))
                continue;
            static string Join(IEnumerable<string?> values) => string.Join(" / ", values.OfType<string>().Distinct());
            var result = new Practice.Result(rows.Select(r => new Practice.Part(r.Reading.Ref, r.Reading.Answer ?? "", r.Verdict)).ToArray(),
                rows.Select(r => new Practice.Crop(r.Page, r.Reading.Box.X, r.Reading.Box.Y,
                    r.Reading.Box.Width, r.Reading.Box.Height)).ToArray(),
                Join(rows.Select(r => r.Correction)), Join(rows.Select(r => r.Hint)), Join(rows.Select(r => r.Reason)), "");
            if (paper.State == Practice.Completed && (result.Outcome == "uncertain" ||
                pages.Any(p => p.CoverageStatus == "pending")))
                throw new ReviewConflict("Resolve uncertain judgements before revising confirmed practice.");
            item.Result = result;
        }
    }
}
