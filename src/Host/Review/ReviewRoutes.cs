using System.Text.Json;
using System.Text.Json.Serialization;
using Exercita.Domain.Services;
using Microsoft.EntityFrameworkCore;

namespace Exercita.Host.PhotoReviews;

public static class ReviewRoutes
{
    // Human edits and MCP submissions take the same parent lock before loading any review data.
    internal static Task LockAsync(Exercita.Database.HomeworkDbContext db, Guid id, CancellationToken ct)
        => db.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM homework WHERE id={id} FOR UPDATE", ct);

    public static async ValueTask<object?> ConsistentReviewAsync(EndpointFilterInvocationContext call,
        EndpointFilterDelegate next)
    {
        var http = call.HttpContext;
        var db = http.RequestServices.GetRequiredService<Exercita.Database.HomeworkDbContext>();
        var read = HttpMethods.IsGet(http.Request.Method);
        var ct = http.RequestAborted;
        await using var tx = await db.Database.BeginTransactionAsync(read ?
            System.Data.IsolationLevel.RepeatableRead : System.Data.IsolationLevel.ReadCommitted, ct);
        if (!read) await LockAsync(db, call.GetArgument<Guid>(0), ct);
        var result = await next(call);
        if (!read && (result as IStatusCodeHttpResult)?.StatusCode is null or < 400)
            await tx.CommitAsync(ct);
        return result;
    }

    public static void AddHomeworkReview(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<ReviewDrafts>();
        services.AddScoped<HomeworkReview>();
        services.AddServiceMantleStaticApiKeys(PortalAccess.Catalog, configuration.GetSection("PortalAccess:Callers"));
        var target = new Uri(configuration["Repractice:EmendaUrl"] ?? "http://localhost:5007");
        if (configuration["MaterialReview:ApiKey"] is { } apiKey)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
            services.AddServiceMantleApiKeyClient("material-review", target, () => apiKey,
                    configuration.GetValue<bool>("MaterialReview:AllowIsolatedHttp"))
                .ConfigureHttpClient(client => client.MaxResponseContentBufferSize = 48 * 1024 * 1024)
                .RemoveAllLoggers();
        }
        else
        {
            services.AddHttpClient("material-review", client =>
            {
                client.BaseAddress = target;
                client.DefaultRequestHeaders.Add("X-Emenda-Api-Key", configuration["Repractice:EmendaKey"]);
                client.DefaultRequestHeaders.Add("X-Material-Review", configuration["MaterialReview:Key"]);
                client.MaxResponseContentBufferSize = 48 * 1024 * 1024;
            }).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() =>
                new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        }
        services.AddHttpClient("review-images", client =>
        {
            client.BaseAddress = new Uri(configuration["StudentService:Url"] ?? "http://localhost:5005");
            client.MaxResponseContentBufferSize = 16 * 1024 * 1024;
        }).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() =>
            new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
    }

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        MaxDepth = 18
    };

    private sealed record MarkingRequest(Guid Id, string Kind, string? Snapshot, Guid RequestId,
        HomeworkReview.Question[]? Questions, string? Comment, decimal? GradeValue, string? Mode,
        bool DeferGrade, ReviewWork.Ticket? Work, int Offset, int? Subject, Guid SourceId,
        Guid MarkingQuestionId, HomeworkReview.Area[]? Regions, HomeworkReview.Composition? Composition,
        bool IncludeIncomplete, bool PendingOnly, DateOnly? SubmittedOn, bool ConfirmPractice);
    private sealed record MarkingScope(Guid Actor, Guid Student, Guid Grant, int[] Subjects, bool Write, MarkingRequest Body)
    {
        public HomeworkReview.Scope ToScope() => new(Actor, Student, Grant, Subjects, Write,
            new(Body.Id, Kind: Body.Kind, Snapshot: Body.Snapshot, RequestId: Body.RequestId,
                Questions: Body.Questions, Comment: Body.Comment, GradeValue: Body.GradeValue, Mode: Body.Mode,
                DeferGrade: Body.DeferGrade, Work: Body.Work, Offset: Body.Offset, Subject: Body.Subject, SourceId: Body.SourceId,
                MarkingQuestionId: Body.MarkingQuestionId, CropRegions: Body.Regions, Composition: Body.Composition,
                ConfirmPractice: Body.ConfirmPractice, PendingOnly: Body.PendingOnly,
                SubmittedOn: Body.SubmittedOn, IncludeIncomplete: Body.IncludeIncomplete));
    }

    public static void MapHomeworkReview(this WebApplication app)
    {
        app.MapPost("/internal/material-review/{operation}", async (string operation, HttpContext http,
            HomeworkReview service, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var denial = await PortalAccess.CheckAsync(http, app.Configuration["HomeworkReview:PortalKey"],
                PortalAccess.Required(operation));
            if (denial != null) return denial;
            try
            {
                // Whole-submission requests carry the question inventory or validation receipts.
                if ((operation == "validate" || operation == "marking-submit") &&
                    http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                    limit.MaxRequestBodySize = 1152 * 1024;
                HomeworkReview.Scope? scope;
                if (operation.StartsWith("marking-", StringComparison.Ordinal))
                {
                    var request = await http.Request.ReadFromJsonAsync<MarkingScope>(Options, ct);
                    if (request?.Body == null) return Results.BadRequest();
                    scope = request.ToScope();
                }
                else
                {
                    scope = await http.Request.ReadFromJsonAsync<HomeworkReview.Scope>(Options, ct);
                    if (scope?.Body?.Questions != null || scope?.Body?.CropRegions != null) return Results.BadRequest();
                }
                if (scope?.Body == null || scope.Student == Guid.Empty || scope.Actor == Guid.Empty ||
                    scope.Grant == Guid.Empty || scope.Subjects is not { Length: > 0 and <= 9 } ||
                    scope.Subjects.Any(s => s is < 1 or > 9) || scope.Write != (operation is "submit" or "marking-submit" or "marking-collect" or "marking-recrop" or "marking-reconcile" || ReviewWork.ReviewQueueStore.Mutating(operation)))
                    return Results.StatusCode(403);
                return await service.ExecuteAsync(scope, operation, ct);
            }
            catch (ReviewWork.WorkConflict e) { return Results.Conflict(new { error = e.Message }); }
            catch (ReviewConflict e) { return Results.Conflict(new { error = e.Message }); }
            catch (HomeworkValidationException e) { return Results.BadRequest(new { error = e.Message }); }
            catch (JsonException) { return Results.BadRequest(new { error = "Invalid review fields." }); }
            catch (DbUpdateException) { return Results.Conflict(new { error = "Review changed. Reload context." }); }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                app.Logger.LogWarning("Homework review unavailable ({Category})", e.GetType().Name);
                return Results.StatusCode(503);
            }
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(65536));
    }
}
