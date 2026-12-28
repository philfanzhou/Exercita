using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Exercita.Domain.Services;
using Microsoft.EntityFrameworkCore;

namespace Exercita.Host.PhotoReviews;

public static class ReviewRoutes
{
    public static void AddHomeworkReview(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<ReviewDrafts>();
        services.AddScoped<HomeworkReview>();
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
        AllowDuplicateProperties = false, MaxDepth = 10
    };

    public static void MapHomeworkReview(this WebApplication app)
    {
        app.MapPost("/internal/homework-review/{operation}", async (string operation, HttpContext http,
            HomeworkReview service, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var key = app.Configuration["HomeworkReview:PortalKey"];
            if (key is not { Length: >= 32 } || string.IsNullOrWhiteSpace(key) ||
                !CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes("Bearer " + key)),
                    SHA256.HashData(Encoding.UTF8.GetBytes(http.Request.Headers.Authorization.ToString()))))
                return Results.Unauthorized();
            try
            {
                if (operation == "skill")
                    return Results.Json(new { skill = HomeworkReview.Skill, manifest = HomeworkReview.Manifest });
                var scope = await http.Request.ReadFromJsonAsync<HomeworkReview.Scope>(Options, ct);
                if (scope?.Body == null || scope.Student == Guid.Empty || scope.Actor == Guid.Empty ||
                    scope.Grant == Guid.Empty || scope.Subjects is not { Length: > 0 and <= 9 } ||
                    scope.Subjects.Any(s => s is < 1 or > 9) || scope.Write != (operation == "submit"))
                    return Results.StatusCode(403);
                return await service.ExecuteAsync(scope, operation, ct);
            }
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
