using System.Net.Http.Json;
using System.Text.Json;

namespace Exercita.Host.PhotoReviews;

public sealed partial class HomeworkReview
{
    private async Task<JsonElement> AdmissionAsync(Scope scope, string operation, object admission, CancellationToken ct)
    {
        using var client = clients.CreateClient("material-review");
        using var reply = await client.PostAsJsonAsync("/api/repractice/review/" + operation, new
        {
            scope.Student,
            scope.Actor,
            scope.Grant,
            scope.Subjects,
            scope.Body.Kind,
            scope.Body.Id,
            admission
        }, MarkingJson, ct);
        if (!reply.IsSuccessStatusCode)
            throw new ReviewConflict($"Mistake operation failed ({(int)reply.StatusCode}). Reload the source before retrying.");
        return await reply.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    public static IEnumerable<Question> Candidates(string kind, IEnumerable<Question> questions,
        IReadOnlySet<Guid> collected, bool includeIncomplete) =>
        questions.Where(q => kind is "exam" or "worksheet" or "homework" && q.HasError &&
            (includeIncomplete || q.ContextMissing == false) && !collected.Contains(q.Id));

    private async Task<IResult> PendingAsync(Scope scope, CancellationToken ct)
    {
        var b = scope.Body;
        if (b.Kind == "repractice") return Results.Json(new { items = Array.Empty<object>(), next = (int?)null });
        Guid[] ids;
        int? next = null;
        if (b.Id != Guid.Empty) ids = [b.Id];
        else
        {
            var result = await ExecuteAsync(scope with { Body = new(Kind: b.Kind, Offset: b.Offset, Subject: b.Subject) }, "list", ct);
            var data = JsonSerializer.SerializeToElement(((IValueHttpResult)result).Value, JsonSerializerOptions.Web).GetProperty("data");
            ids = data.GetProperty("candidates").EnumerateArray().Select(c => c.GetProperty("id").GetGuid()).ToArray();
            next = data.GetProperty("next").Deserialize<int?>();
        }
        var items = new List<object>();
        foreach (var id in ids)
        {
            var current = scope with { Body = b with { Id = id } };
            var sheet = await ReadSheetAsync(current, ct);
            if (sheet.Result == null) continue;
            var questions = sheet.Result.Questions.Where(q => q.HasError).ToArray();
            if (questions.Length == 0) continue;
            var status = await AdmissionAsync(current, "admitted", new { ids = questions.Select(q => q.Id) }, ct);
            var collected = status.GetProperty("ids").Deserialize<HashSet<Guid>>()!;
            foreach (var question in Candidates(b.Kind, questions, collected, b.IncludeIncomplete))
                items.Add(new
                {
                    sheet.Kind,
                    sheet.Id,
                    sheet.Snapshot,
                    sheet.StudentId,
                    subject = sheet.Subject ?? question.Subject,
                    question,
                    sheet.Pages,
                    sheet.Attachments
                });
        }
        return Results.Json(new { items, next });
    }

    private async Task<IResult> CollectQuestionAsync(Scope scope, SheetView sheet, Func<Guid, Task<byte[]>> read,
        bool recrop, CancellationToken ct)
    {
        var b = scope.Body;
        var question = sheet.Result?.Questions.SingleOrDefault(q => q.Id == b.MarkingQuestionId);
        if (b.Questions != null || b.GradeValue != null || b.Comment != null || b.Work != null)
            throw new ReviewConflict("Collection takes an existing question and a crop plan only.");
        if (b.Kind == "repractice" || b.RequestId == Guid.Empty || question is not { HasError: true, ContextMissing: false })
            throw new ReviewConflict("Select a complete eligible question outside re-practice.");
        if (b.CropRegions is not { Length: >= 1 and <= 12 } regions ||
            regions.Any(r => r is not { Valid: true } || !sheet.Pages.Any(p => p.SourceId == r.SourceId) &&
                !sheet.Attachments.Any(a => a.Id == r.SourceId && a.Kind == "image")) || regions.Distinct().Count() != regions.Length ||
            b.Composition != null && (b.Composition.Rows == null || b.Composition.Rows.Any(r => r is not { Length: > 0 }) ||
                !b.Composition.Rows.SelectMany(r => r).Order().SequenceEqual(Enumerable.Range(0, regions.Length))))
            throw new ReviewConflict("Use unique authorized regions and each region index exactly once.");
        var images = new List<object>();
        foreach (var sourceId in regions.Select(r => r.SourceId).Distinct())
        {
            var bytes = await read(sourceId);
            images.Add(new { sourceId, bytes });
        }
        var response = await AdmissionAsync(scope, recrop ? "recrop" : "admit", new
        {
            b.RequestId,
            b.Snapshot,
            sheet.Result!.Revision,
            subject = sheet.Subject ?? question.Subject,
            question,
            regions,
            b.Composition,
            images
        }, ct);
        return Results.Json(response);
    }
}
