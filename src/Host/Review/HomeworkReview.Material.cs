using System.Security.Cryptography;
using System.Text.Json;
using Exercita.Domain.Models;
using Microsoft.EntityFrameworkCore;

namespace Exercita.Host.PhotoReviews;

public sealed partial class HomeworkReview
{
    private sealed record Source(string Key, string? Digest, Guid? EditToken, string? Document, bool Extra = false);
    private sealed record Material(string Title, int? Subject, Source[] Pages, string Revision, string? QuestionId = null);

    private static string Fingerprint(object data) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(data)));

    private async Task<IResult> MaterialAsync(Scope scope, string operation, CancellationToken ct)
    {
        var input = scope.Body;
        if (input.Kind == "repractice") return await PracticeAsync(scope, operation, ct);
        if (input.Kind == "upload") return await UploadAsync(scope, operation, ct);
        if (input.Kind is not ("worksheet" or "mistake" or "exam")) throw new ReviewConflict("Unknown material.");
        using var client = clients.CreateClient("material-review");
        async Task<HttpContent> Call(string route, int position = 0, string? revision = null, object? changes = null)
        {
            var result = await client.PostAsJsonAsync("/api/repractice/review/" + route, new
            {
                scope.Student, scope.Actor, subjects = input.Subject is int s ? [s] : scope.Subjects,
                input.Kind, input.Id, input.Offset, position, revision, changes, scope.Grant, input.Work, input.PendingOnly
            }, ct);
            if (!result.IsSuccessStatusCode)
            {
                result.Dispose();
                throw new ReviewConflict($"Source {route} failed ({(int)result.StatusCode}). Check access and reload material.");
            }
            return result.Content;
        }
        if (operation == "tasks" || IsWork(operation))
        {
            using var response = await Call(operation, input.Position);
            var payload = await response.ReadFromJsonAsync<JsonElement>(ct);
            return operation == "tasks" ? Reply(payload) : Results.Json(payload);
        }
        if (operation == "list")
        {
            using var list = await Call("list");
            return Reply(await list.ReadFromJsonAsync<JsonElement>(ct));
        }
        using var info = await Call("context");
        var material = await info.ReadFromJsonAsync<Material>(ct) ?? throw new ReviewConflict("Invalid source.");
        async Task<byte[]> Fetch(int position)
        {
            using var content = await Call("page", position);
            return await content.ReadAsByteArrayAsync(ct);
        }
        async Task<IResult> Save(Preview[] pages, Validation validation)
        {
            using var result = await Call("save", revision: material.Revision,
                changes: pages.Where(p => !p.Keep).Select(p => new
                {
                    p.Position, material.Pages[p.Position - 1].EditToken,
                    document = JsonSerializer.Deserialize<JsonElement>(p.Document)
                }));
            return Reply(await result.ReadFromJsonAsync<JsonElement>(ct));
        }
        return await ReviewAsync(scope, operation, material, Fetch, Save, null, ct);
    }

    private async Task<IResult> UploadAsync(Scope scope, string operation, CancellationToken ct)
    {
        var input = scope.Body;
        if (operation == "submit") throw new ReviewConflict("Historical uploads are preview only.");
        using var client = clients.CreateClient("review-images");
        var path = $"/api/students/{scope.Student}/uploads";
        if (operation == "list")
        {
            const int size = 20;
            if (input.Offset % size != 0) throw new ReviewConflict("Use returned offset.");
            var envelope = await client.GetFromJsonAsync<JsonElement>($"{path}?page={input.Offset / size + 1}&pageSize={size}", ct);
            var data = envelope.GetProperty("data");
            var candidates = data.GetProperty("items").EnumerateArray().Select(row => new
            {
                id = row.GetProperty("id"), submitted = row.GetProperty("createdAt"),
                pages = row.GetProperty("imageEntries").GetArrayLength()
            }).ToArray();
            return Reply(new { candidates, next = data.GetProperty("totalCount").GetInt32() - input.Offset > size
                ? input.Offset + size : (int?)null });
        }
        path += "/" + input.Id;
        var upload = (await client.GetFromJsonAsync<JsonElement>(path, ct)).GetProperty("data");
        if (upload.GetProperty("studentId").GetGuid() != scope.Student || upload.GetProperty("id").GetGuid() != input.Id)
            return Results.NotFound();
        var pages = upload.GetProperty("imageEntries").EnumerateArray()
            .Select(e => new Source(Fingerprint(e), null, null, null)).ToArray();
        var material = new Material("Upload", null, pages, Fingerprint(upload));
        return await ReviewAsync(scope, operation, material, pos => client.GetByteArrayAsync($"{path}/pages/{pos}", ct),
            null, null, ct);
    }

    private async Task<IResult> ReviewAsync(Scope scope, string operation, Material material, Func<int,Task<byte[]>> fetch,
        Func<Preview[],Validation,Task<IResult>>? save, Practice.Paper? paper, CancellationToken ct)
    {
        var input = scope.Body;
        if (material.Pages.Length is < 1 or > 100 || material.Subject is int s && !scope.Subjects.Contains(s))
            throw new ReviewConflict("Invalid page count or subject.");
        var snapshot = Fingerprint(new { scope.Student, scope.Grant, scope.Actor, input.Id, input.Kind,
            material.Revision, material.Subject, Skill });
        if (operation.StartsWith("marking-", StringComparison.Ordinal))
            return await MarkingAsync(scope, operation, material, snapshot, fetch, save!, paper, ct);
        if (operation == "submit" && material.Pages.Any(p => ReadPage(p) != null))
            throw new ReviewConflict("Revise this structured result through marking-submit.");
        var bindings = material.Pages.Select((p,i) => Fingerprint(new { snapshot, i, p.Key, p.EditToken })).ToArray();
        var saved = material.Pages.Select((p,i) => p.Document == null ? null :
            Stored(new HomeworkAnnotationModel { DocumentJson = p.Document }, i + 1)).ToArray();
        var existing = material.Pages.Any(p => p.EditToken != null) || paper?.State is Practice.Completed or Practice.Review;
        if (operation == "context")
            return Reply(new
            {
                input.Kind, input.Id, snapshot, material.Title, material.Subject, material.QuestionId, existing,
                gradingType = "CommentOnly", state = paper?.State,
                items = paper?.Items.Select(i => new { i.Id, i.Number, i.Region }),
                reviewPolicy = new { version = "review-2", coverage = "coverage-1", visual = VisualReading.Version },
                pages = material.Pages.Select((p,i) => new { position = i+1, p.EditToken, extra = p.Extra,
                    reusable = saved[i] != null, complete = saved[i]?.Complete, coverageStatus = saved[i]?.CoverageStatus })
            });
        if (snapshot != input.Snapshot) throw new ReviewConflict("Source changed. Reload context.");
        if (operation is "page" or "preview" or "prepare")
            return await ProcessPageAsync(operation, input, snapshot, saved, bindings, material.Pages.Select(p => p.Document).ToArray(),
                async pos =>
                {
                    var bytes = await fetch(pos);
                    if (material.Pages[pos-1].Digest is { Length: 64 } digest &&
                        !Convert.ToHexString(SHA256.HashData(bytes)).Equals(digest, StringComparison.OrdinalIgnoreCase))
                        throw new ReviewConflict("Original changed. Reload context.");
                    return bytes;
                }, ct);
        if (operation == "validate")
        {
            var mode = input.Mode ?? (input.ReplaceExisting ? "regrade" : "initial");
            if (input.GradeValue != null || mode is not ("revision" or "initial" or "regrade") ||
                input.ReplaceExisting != (mode != "initial") || existing && !input.ReplaceExisting ||
                mode == "revision" && (!existing || !input.ConfirmSummary || input.ChangedPages is not { Length: > 0 }) ||
                mode != "revision" && input.ChangedPages != null)
                throw new ReviewConflict("Use comment-only mode. A replacement needs replaceExisting and a revision needs confirmSummary and changedPages.");
            var positions = input.ChangedPages ?? Enumerable.Range(1, saved.Length).ToArray();
            var pages = Collect(input.PreviewTokens, positions, saved, bindings, input.Audits);
            var comment = input.Comment?.Trim() ?? "";
            if (comment.Length > 80 || comment.Any(char.IsControl)) throw new ReviewConflict("Shorten the comment.");
            if (paper != null) ApplyResults(paper, pages);
            return Reply(new
            {
                validationToken = save == null ? (Guid?)null :
                    drafts.Put(snapshot, new Validation(input.PreviewTokens!, comment, null, mode, positions, Audits: input.Audits)),
                previewOnly = save == null, commentSavedOnSubmit = paper != null && comment.Length > 0,
                pages = pages.Select(p => new { p.Position, action = ActionOf(p), p.Checks, p.Crosses, p.Unclear,
                    p.NoAnswersReason, p.CoverageStatus, p.Complete, p.Changed })
            });
        }
        if (operation != "submit" || save == null) return Results.NotFound();
        var validation = drafts.Get<Validation>(input.ValidationToken, snapshot);
        return await save(Collect(validation.Tokens, validation.Positions, saved, bindings, validation.Audits), validation);
    }
}
