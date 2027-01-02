using System.Text.Json;
using Exercita.Database;
using Exercita.Database.Entities;
using Exercita.Domain.Models;
using Exercita.Host.Worksheets;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;
using static Exercita.Domain.Models.Practice;
using static Exercita.Host.Repractice.PracticeProviders;

namespace Exercita.Host.Repractice;

public sealed record Scope(string StudentId, string ActorId, bool Teacher, int[] Subjects, Input Body)
{
    public string Actor => (Teacher ? "teacher:" : "account:") + ActorId;
    public string Owner => Teacher ? Actor : "learner:" + StudentId;
}

public sealed class Input
{
    public int Subject { get; init; }
    public Guid Id { get; init; }
    public Guid ItemId { get; init; }
    public Guid? ExamId { get; init; }
    public string? Token { get; init; }
    public string? Title { get; init; }
    public string? Comment { get; init; }
    public int Version { get; init; }
    public int Page { get; init; }
    public bool ReturnToList { get; init; } = true;
    public List<Choice> Items { get; init; } = [];
    public Guid[] Ids { get; init; } = [];
    public Guid[] Seen { get; init; } = [];
    public string[] Groups { get; init; } = ["wrong", "blank", "new"];
    public string? Order { get; init; }
    public int Count { get; init; } = 10;
    public DateTimeOffset? Deadline { get; init; }
    public byte[]? Photo { get; init; }
    public bool Replace { get; init; }
    /// <summary>Accept this photo without a page code, as an extra sheet of the return.</summary>
    public bool Extra { get; init; }
    public Result? Edit { get; init; }
    public string? Override { get; init; }
    public string? Proposal { get; init; }
}

public static class PracticeRoutes
{
    public static void AddPractice(this WebApplicationBuilder builder)
    {
        builder.Services.AddMemoryCache();
        builder.Services.AddSingleton<PracticePreviews>();
        builder.Services.AddScoped<PracticeProviders>();
        builder.Services.AddScoped<PracticeApi>();
        builder.Services.AddHostedService<PracticeWorker>();
        builder.Services.AddHttpClient("practice", c => c.Timeout = TimeSpan.FromSeconds(200))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
    }

    public static void MapPractice(this WebApplication app)
    {
        app.MapPost("/internal/repractice/{op}", async (HttpContext http, string op, PracticeApi api, CancellationToken ct) =>
        {
            // Images and PDFs are validated by ETag; other commands keep their responses uncached.
            http.Response.Headers.CacheControl = op is "file" or "photo" or "preview-page"
                ? "private, max-age=0, must-revalidate" : "no-store";
            var denial = await PhotoReviews.PortalAccess.CheckAsync(http, app.Configuration["Repractice:PortalKey"],
                "repractice.access");
            if (denial != null) return denial;
            if (op == "upload" && app.Configuration.GetValue<bool>("Orientation:Enabled")
                && http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly:false } limit)
                limit.MaxRequestBodySize = 42 * 1024 * 1024;
            try
            {
                var scope = await http.Request.ReadFromJsonAsync<Scope>(ct);
                if (scope?.Body == null || scope.Body.Items == null || scope.Body.Items.Any(i => i == null) ||
                    scope.Body.Groups == null || scope.Body.Seen == null || scope.Body.Ids == null || !Guid.TryParse(scope.StudentId, out var student) || student == Guid.Empty ||
                    string.IsNullOrWhiteSpace(scope.ActorId) || scope.Teacher && !Guid.TryParse(scope.ActorId, out _) ||
                    scope.Subjects is not { Length: > 0 and <= 50 } || scope.Subjects.Any(x => x <= 0)) return Results.StatusCode(403);
                return await api.ExecuteAsync(op, scope with { StudentId = student.ToString() }, ct, http);
            }
            catch (PracticeConflict e) { return Results.Conflict(new { message = e.Message }); }
            catch (DbUpdateConcurrencyException) { return Results.Conflict(new { message = "内容已变更，请刷新后重试" }); }
            catch (RendererBusyException)
            {
                http.Response.Headers.RetryAfter = "5";
                return Results.Json(new { message = "正在排版的试卷较多，请稍等片刻再试" }, statusCode: 429);
            }
            catch (ImageProcessing.PendingImageException) { return Results.StatusCode(503); }
            catch (InvalidDataException) when (op == "upload") { return Results.BadRequest(); }
            catch (JsonException) { return Results.BadRequest(); }
            catch (BadHttpRequestException e) { return Results.StatusCode(e.StatusCode); }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                app.Logger.LogWarning("Repractice command failed ({Category})", e.GetType().Name);
                return Results.Json(new { message = "操作失败，请稍后重试" }, statusCode: 502);
            }
        });
    }
}

public sealed partial class PracticeApi(HomeworkDbContext db, PracticeProviders providers, WorksheetRenderer renderer,
    IServiceProvider services, Microsoft.Extensions.Caching.Memory.IMemoryCache cache)
{
    /// <summary>Largest practice photo forwarded to a client, matching the upload size limit.</summary>
    public const int MaxPhotoBytes = 15 * 1024 * 1024;
    private PracticePreviews Previews => services.GetRequiredService<PracticePreviews>();
    private WorksheetFiles Files => services.GetRequiredService<WorksheetFiles>();
    private Scope scope = null!;
    private Input Body => scope.Body;
    private CancellationToken token;
    private HttpContext? http;
    private List<Source>? prefetchedSources;
    private Dictionary<Guid, Question>? prefetchedCatalog;
    private List<Source>? prefetchedCancelSources;
    private Dictionary<Guid, Question>? prefetchedCancelCatalog;
    private byte[]? prefetchedScan;
    private (Guid Id,byte[] Bytes)? preparedPhoto;
    private IQueryable<PracticeDocument> Visible => db.PracticeDocuments.Where(x =>
        x.StudentId == scope.StudentId && scope.Subjects.Contains(x.Subject));
    private IQueryable<PracticeDocument> Lists => Visible.Where(x => x.Kind == "list" && x.Owner == scope.Owner);
    private IQueryable<PracticeDocument> Papers => Visible.Where(x => x.Kind == "paper");
    private static IResult Ok(object data) => Results.Ok(data);
    private static IResult Forbidden() => Results.StatusCode(403);
    private static void CheckVersion(PracticeDocument doc, int version) =>
        Require(doc.Version == version, "内容已变更，请刷新后重试");

    private async Task<IResult> ExecuteCoreAsync(string op)
    {
        if (op == "tasks" || op == "resolve" || op == "history")
        {
            var docs = await Papers.AsNoTracking().ToListAsync(token);
            var rows = docs.Select(d => (doc:d, p:d.Read<Paper>())).OrderByDescending(x => x.p.AssignedAt);
            if (op == "resolve")
            {
                var match = rows.FirstOrDefault(x => x.p.Locators.Contains(Body.Token));
                return match.p == null ? Results.NotFound() : Ok(new { match.p.Id });
            }
            if (op == "history") return Ok(rows.Where(x => x.p.State == Completed && x.p.Items.Any(i => i.Id == Body.ItemId))
                .OrderByDescending(x => x.p.SubmittedAt).Select(x => new { x.p.Id, x.p.Title, x.p.SubmittedAt,
                    item = x.p.Items.Single(i => i.Id == Body.ItemId) }));
            return Ok(rows.Select(x => Summary(x.doc, x.p)));
        }
        if (op is "book" or "save" or "add" or "recommend" or "preview" or "publish")
            return await SelectionAsync(op);
        return await PaperAsync(op);
    }

    public async Task<IResult> ExecuteAsync(string op, Scope actor, CancellationToken ct, HttpContext? httpContext = null)
    {
        scope = actor;
        token = ct;
        http = httpContext;
        pendingLayout = null;
        plan = null;
        finished = null;
        prefetchedSources = null;
        prefetchedCatalog = null;
        prefetchedCancelSources = null;
        prefetchedCancelCatalog = null;
        prefetchedScan = null;
        preparedPhoto = null;
        if (op is "tasks" or "resolve" or "history" or "detail" or "file" or "photo" or "reanalyze" or "preview-page")
            return await ExecuteCoreAsync(op);
        if (op == "publish")
        {
            // The idempotent early return must keep the same subject-in-scope check as the
            // locked path in SelectionAsync.
            if (!scope.Subjects.Contains(Body.Subject)) return Forbidden();
            if (await Papers.AsNoTracking()
                .AnyAsync(x => x.Id == Body.Id && x.Owner == scope.Owner, ct))
                return Ok(new { Body.Id });
        }

        // External reads and the renderer scan run before the transaction, advisory lock and
        // pooled connection are taken; the locked section still re-checks every stored version.
        if (op is "book" or "add" or "recommend" or "preview" or "publish")
        {
            prefetchedSources = await providers.SourcesAsync(scope.StudentId, scope.Subjects, ct);
            prefetchedCatalog = await providers.CatalogAsync(prefetchedSources.Select(s => s.Key), ct);
        }
        else if (op == "cancel" && Body.ReturnToList)
        {
            var pending = await Visible.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == Body.Id && x.Kind == "paper", ct);
            if (pending != null)
            {
                var pendingPaper = pending.Read<Paper>();
                if (pendingPaper.State == Pending && pendingPaper.Creator == scope.Actor)
                {
                    prefetchedCancelCatalog = await providers.CatalogAsync(pendingPaper.Items.Select(i => i.Id), ct);
                    prefetchedCancelSources = await providers.SourcesAsync(
                        pendingPaper.StudentId, [pendingPaper.Subject], ct);
                }
            }
        }
        else if (op == "upload" && services.GetService<ImageProcessing.OrientationFiles>() is { } orientation)
        {
            if (scope.Teacher) return Forbidden();
            if (Body.Photo is not { Length: > 3 and <= 31457280 } raw) return Results.BadRequest();
            var doc = await Papers.AsNoTracking().SingleOrDefaultAsync(x => x.Id == Body.Id,ct);
            if (doc == null || !doc.Read<Paper>().CanUpload) return Forbidden();
            var mime = new[]{"image/jpeg","image/png","image/webp","image/bmp","image/heif"}
                .FirstOrDefault(type => ImageProcessing.InputFormats.Matches(raw,type));
            if (mime == null) return Results.BadRequest();
            var part = Guid.NewGuid();
            await orientation.SubmitAsync(part,raw,mime,ct);
            var key = await orientation.ResolveAsync(part,ct) ?? throw new InvalidDataException();
            var ready = await Files.ReadAsync(key,ct);
            if (ready.Length is <= 0 or > MaxPhotoBytes) return Results.BadRequest();
            preparedPhoto = (part,ready);
            prefetchedScan = await renderer.RunAsync(new { action = "scan", photo = ready },ct,quick:true);
        }
        else if (op == "upload" && Body.Photo is { Length: > 3 and <= 10485760 } photo &&
            photo[0] == 255 && photo[1] == 216)
        {
            prefetchedScan = await renderer.RunAsync(new { action = "scan", photo }, ct, quick: true);
        }

        var result = await CommitAsync(op, ct);
        if (plan is { } work)
        {
            // Laid out between two short transactions: neither a database connection nor the learner's lock
            // is held while Chromium runs. The second one checks the list version again.
            db.ChangeTracker.Clear();
            var output = await Previews.LayoutAsync($"{scope.StudentId}|{scope.Owner}|{Body.Subject}",
                work.Fingerprint, work.Version, work.Request, ct);
            finished = (work.Fingerprint, JsonSerializer.Deserialize<Rendered>(output, JsonSerializerOptions.Web)!);
            result = await CommitAsync(op, ct);
        }
        if (pendingLayout != null) await DeliverLayoutAsync(ct);
        return result;
    }

    private async Task<IResult> CommitAsync(string op, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({scope.StudentId},0))", ct);
        var result = await ExecuteCoreAsync(op);
        if (result is IStatusCodeHttpResult { StatusCode: >= 400 }) return result;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return result;
    }

    private async Task DeliverLayoutAsync(CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            await providers.SaveLayoutAsync(pendingLayout!.Read<LayoutEdit[]>(), timeout.Token);
            db.Remove(pendingLayout);
            await db.SaveChangesAsync(timeout.Token);
        }
        catch (Exception ex)
        {
            services.GetService<ILogger<PracticeApi>>()?.LogWarning(
                "Published layout queued for retry ({Category})", ex.GetType().Name);
        }
    }

    private object Summary(PracticeDocument doc, Paper p) => new
    {
        p.Id, p.Title, p.Subject, p.State, p.AssignedAt, p.Deadline, p.SubmittedAt, p.ConfirmedAt, p.PageCount,
        p.Comment, doc.Version, homeworkType = Kind, studentId = p.StudentId,
        canCancel = p.State == Pending && p.Creator == scope.Actor,
        todo = p.Open && (!scope.Teacher || p.SubmittedAt != null),
        late = p.SubmittedAt > p.Deadline, total = p.Items.Count,
        correct = p.Items.Count(i => i.Result?.Outcome == "correct"),
        wrong = p.Items.Count(i => i.Result?.Outcome == "wrong"),
        blank = p.Items.Count(i => i.Result?.Outcome == "blank")
    };
}
