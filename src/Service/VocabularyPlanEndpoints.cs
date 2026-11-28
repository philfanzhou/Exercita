using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Exercita.Service;

/// <summary>Retired routes reject cached clients without accessing Homework persistence.</summary>
public static class VocabularyPlanEndpoints
{
    public static void MapVocabularyPlanEndpoints(this WebApplication app)
    {
        var admin = app.MapGroup("/api/admin/homework");
        admin.MapPost("/vocabulary-plan", Retired);
        admin.MapPost("/vocabulary-plan/by-plan-ids", Retired);
    }

    private static IResult Retired() => Results.Json(new
    {
        success = false,
        errorCode = "HOMEWORK_VOCABULARY_RETIRED",
        message = "Vocabulary is a daily routine, not homework.",
    }, statusCode: 410);
}
