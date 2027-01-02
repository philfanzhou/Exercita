using System.Text.Json;
using Exercita.Database.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Net.Http.Headers;
using static Exercita.Domain.Models.Practice;
using static Exercita.Host.Repractice.PracticeProviders;

namespace Exercita.Host.Repractice;

public sealed partial class PracticeApi
{
    private sealed record Proposal(string Actor, Guid Paper, Guid Item, int Version, Result Result);

    private async Task<IResult> PaperAsync(string op)
    {
        var input = Body;
        if (op == "preview-page")
        {
            var preview = await Visible.AsNoTracking().SingleOrDefaultAsync(x => x.Kind == "preview" && x.State == "" &&
                x.Owner == scope.Owner && x.Id == input.Id && x.Due > DateTimeOffset.UtcNow, token);
            if (preview == null) return Results.NotFound();
            var snap = preview.Read<Preview>();
            if (snap.Creator != scope.Actor || input.Page < 1 || input.Page > snap.Count) return Forbidden();
            var previewTag = new EntityTagHeaderValue($"\"{snap.Digest}-{input.Page}\"");
            if (IsNotModified(previewTag)) return NotModified(previewTag);
            // Drawing is shared with other readers, so it must not use this request's scope or token.
            var files = Files;
            var image = await Previews.PageAsync(snap.Digest, input.Page, snap.Count, async () =>
            {
                var pdf = await files.ReadAsync(PreviewKey(preview.Id), CancellationToken.None);
                Require(Digest(pdf) == snap.Digest, "预览已失效");
                return pdf;
            }, token);
            http?.Response.Headers.ETag = previewTag.ToString();
            return Ok(new { image });
        }
        var doc = await Papers.SingleOrDefaultAsync(x => x.Id == input.Id, token);
        if (doc == null) return Results.NotFound();
        var paper = doc.Read<Paper>();
        if (op == "detail") return Ok(new { summary = Summary(doc, paper), pages = paper.Pages.Keys,
            photos = paper.Pages.OrderBy(p => p.Key).Select(p => new { page = p.Key, id = p.Value.Part, p.Value.Extra }),
            paper.Items, paper.Confirmer });
        if (op == "file")
        {
            var fileTag = new EntityTagHeaderValue($"\"{paper.Digest}\"");
            if (IsNotModified(fileTag)) return NotModified(fileTag);
            // Digest verification needs the complete file, so this route keeps the buffered read.
            var pdf = await Files.ReadAsync(FileKey(paper.Id), token);
            Require(Digest(pdf) == paper.Digest, "试卷校验失败");
            return Results.File(pdf, "application/pdf", "practice.pdf",
                enableRangeProcessing: false, lastModified: null, entityTag: fileTag);
        }
        if (op == "photo")
        {
            if (!paper.Pages.TryGetValue(input.Page, out var page)) return Results.NotFound();
            var photoTag = new EntityTagHeaderValue($"\"{page.Digest}\"");
            if (IsNotModified(photoTag)) return NotModified(photoTag);
            return new PhotoStreamResult(await providers.OpenPhotoAsync(paper, page.Part, token), photoTag,
                providers.PhotoCopyTimeout);
        }
        if (op == "confirm" && paper.State == Completed) return Ok(Summary(doc, paper));
        CheckVersion(doc, input.Version);
        switch (op)
        {
            case "cancel":
                if (paper.State != Pending || paper.Creator != scope.Actor) return Forbidden();
                if (input.ReturnToList)
                {
                    var saved = await Lists.SingleOrDefaultAsync(x => x.Subject == paper.Subject, token) ?? New("list", paper.Subject);
                    var draft = saved.Read<Draft>();
                    var valid = prefetchedCancelCatalog ?? await providers.CatalogAsync(paper.Items.Select(i => i.Id), token);
                    var linked = prefetchedCancelSources ?? await providers.SourcesAsync(paper.StudentId, [paper.Subject], token);
                    draft.Add(paper.Items.Select(i => i.Id).Where(id => valid.GetValueOrDefault(id)?.Subject == paper.Subject &&
                        linked.Any(s => s.Key == id)));
                    saved.Write(draft);
                }
                paper.State = Canceled;
                break;
            case "upload":
                if (scope.Teacher || !paper.CanUpload) return Forbidden();
                var bytes = preparedPhoto?.Bytes ?? input.Photo;
                if (bytes == null || (preparedPhoto == null && (bytes.Length is <= 3 or > 10485760 || bytes[0] != 255 || bytes[1] != 216)))
                    return Results.BadRequest();
                var scan = prefetchedScan ?? await renderer.RunAsync(new { action = "scan", photo = bytes }, token, quick: true);
                var url = JsonSerializer.Deserialize<JsonElement>(scan).GetProperty("url").GetString();
                var slot = url == null ? input.Page : Array.FindIndex(paper.Locators, x => providers.Link(x) == url)+1;
                if (url == null && slot == 0 && !input.Extra) return Ok(new { needsPage = true });
                Require(url == null && slot == 0 || slot > 0 && slot <= paper.PageCount, "二维码与本次作业不匹配");
                var digest = Digest(bytes);
                var uploadDigest = Digest(input.Photo ?? bytes);
                Require(!paper.Pages.Any(x => (x.Value.UploadDigest ?? x.Value.Digest) == uploadDigest), "此照片已经上传");
                var taken = paper.Pages.TryGetValue(slot, out var current) && !current.Extra;
                if (taken && (input.Page != slot || !input.Replace && !input.Extra))
                    return Ok(new { duplicatePage = slot });
                var extra = slot == 0 || taken && !input.Replace;
                Guid part;
                if (preparedPhoto is { } ready)
                {
                    part = ready.Id;
                    if (await services.GetRequiredService<HomeworkImages>().PromoteAsync(paper.Id,paper.StudentId,[part],false,token) == null)
                        throw new InvalidDataException();
                }
                else part = await providers.PromoteAsync(paper, bytes, token);
                var photo = new Photo(part, digest, uploadDigest);
                if (extra) paper.AddExtra(photo);
                else if (paper.Place(slot, photo) is { } replaced) ScheduleDelete(paper, replaced.Part);
                if (paper.SubmittedAt != null) paper.Submit();
                break;
            case "remove-photo":
                if (scope.Teacher || !paper.CanUpload) return Forbidden();
                if (paper.Remove(input.Page) is not { } dropped) return Results.NotFound();
                if (paper.SubmittedAt != null) paper.Submit();
                ScheduleDelete(paper, dropped.Part);
                break;
            case "submit":
                if (scope.Teacher || paper.State != Pending) return Forbidden();
                paper.Submit();
                break;
            case "grade":
                paper.Start();
                doc.Due = DateTimeOffset.UtcNow;
                break;
            case "confirm":
                paper.Confirm(scope.Actor);
                break;
            case "comment":
                if (!scope.Teacher || paper.State is Pending or Canceled or Grading) return Forbidden();
                Require(input.Comment?.Length <= 2000, "评语过长");
                paper.Comment = input.Comment!;
                break;
            case "edit":
            case "reanalyze":
            case "adopt":
                if (paper.State != Review && !(scope.Teacher && paper.State == Completed)) return Forbidden();
                var item = paper.Items.SingleOrDefault(x => x.Id == input.ItemId);
                if (item?.Result == null) return Results.NotFound();
                if (op == "edit")
                {
                    var edit = input.Edit;
                    if (edit?.Parts == null || edit.Parts.Length != item.Result.Parts.Length ||
                        edit.Parts.Any(p => p is null || p.Response == null || p.Response.Length > 12000 || p.Verdict is not ("wrong" or "correct" or "blank")) ||
                        new[] { edit.Answer, edit.Solution, edit.Cause, edit.Trend }.Any(t => t == null || t.Length > 12000))
                        return Results.BadRequest();
                    item.Result = edit with { Crops = item.Result.Crops,
                        Parts = edit.Parts.Select((p,i) => p with { Label = item.Result.Parts[i].Label }).ToArray() };
                }
                else if (op == "reanalyze")
                {
                    var pdf = await Files.ReadAsync(FileKey(paper.Id), token);
                    Require(paper.Digest == Digest(pdf), "试卷校验失败");
                    var images = await providers.ImagesAsync(pdf,
                        Enumerable.Range(item.Region.Start, item.Region.End-item.Region.Start+1), token);
                    var past = (await Papers.AsNoTracking().Where(x => x.Subject == paper.Subject && x.State == Completed)
                        .ToListAsync(token)).Select(x => x.Read<Paper>()).ToList();
                    var result = await providers.AnalyzeAsync(paper, item, Guid.NewGuid(), doc.Version, images, past, true, token);
                    var id = Guid.NewGuid().ToString("N");
                    cache.Set(id, new Proposal(scope.Actor, paper.Id, item.Id, doc.Version, result), TimeSpan.FromMinutes(10));
                    return Ok(new { proposal = id, result });
                }
                else
                {
                    var proposed = cache.Get<Proposal>(input.Proposal ?? "");
                    if (proposed == null || proposed.Actor != scope.Actor || proposed.Paper != paper.Id ||
                        proposed.Item != item.Id || proposed.Version != doc.Version)
                        return Results.Conflict(new { message = "分析建议已过期" });
                    item.Result = proposed.Result;
                    cache.Remove(input.Proposal!);
                }
                break;
            default: return Results.NotFound();
        }
        doc.State = paper.State;
        doc.Write(paper);
        var task = await db.Homeworks.IgnoreQueryFilters().SingleAsync(x => x.Id == paper.Id && x.HomeworkType == Kind, token);
        task.Status = paper.State == Completed ? 3 : paper.SubmittedAt.HasValue ? 2 : 1;
        task.UpdatedAt = DateTimeOffset.UtcNow;
        return Ok(Summary(doc, paper));
    }

    private bool IsNotModified(EntityTagHeaderValue entityTag)
    {
        if (http == null) return false;
        var ifNoneMatch = http.Request.GetTypedHeaders().IfNoneMatch;
        return ifNoneMatch.Any(tag => tag.Tag == "*" || tag.Tag == entityTag.Tag);
    }

    private IResult NotModified(EntityTagHeaderValue entityTag)
    {
        if (http != null) http.Response.Headers.ETag = entityTag.ToString();
        return Results.StatusCode(StatusCodes.Status304NotModified);
    }

    private sealed class PhotoStreamResult(HttpResponseMessage response, EntityTagHeaderValue entityTag,
        TimeSpan timeout) : IResult
    {
        public async Task ExecuteAsync(HttpContext context)
        {
            using (response)
            {
                response.EnsureSuccessStatusCode();
                var length = response.Content.Headers.ContentLength;
                if (length > MaxPhotoBytes)
                    throw new InvalidDataException("Practice photo exceeds the size limit.");
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                deadline.CancelAfter(timeout);
                var ct = deadline.Token;
                context.Response.StatusCode = StatusCodes.Status200OK;
                context.Response.ContentType = response.Content.Headers.ContentType?.MediaType == "image/png" ? "image/png" : "image/jpeg";
                context.Response.Headers.ETag = entityTag.ToString();
                context.Response.Headers.CacheControl = "private, max-age=0, must-revalidate";
                if (length is { } known && known >= 0)
                    context.Response.ContentLength = known;
                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                var buffer = new byte[64 * 1024];
                long copied = 0;
                while (true)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(), ct);
                    if (read == 0) break;
                    copied += read;
                    if (copied > MaxPhotoBytes)
                        throw new InvalidDataException("Practice photo exceeds the size limit.");
                    await context.Response.Body.WriteAsync(buffer.AsMemory(0, read), ct);
                }
            }
        }
    }

    private void ScheduleDelete(Paper paper, Guid part)
    {
        var cleanup = New("cleanup", paper.Subject);
        cleanup.Due = DateTimeOffset.UtcNow.AddMinutes(5);
        cleanup.Write(new { homeworkId = paper.Id, paper.StudentId,
            imagePaths = new[] { $"uploads/homework/{paper.Id}/{paper.StudentId}/{part:N}.jpg" } });
    }
}
