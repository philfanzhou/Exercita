using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using ServiceMantle.ApiKey;
using ServiceMantle.ApiKey.Http;

namespace Exercita.Host.PhotoReviews;

/// <summary>Only trusted portal adapters may assert a verified student grant in the request body.</summary>
public static class PortalAccess
{
    public static readonly ScopeCatalog Catalog = new(["marking.read", "marking.write", "mistake.pending.read",
        "mistake.collect", "mistake.recrop", "repractice.access"]);

    public static string? Required(string operation) => operation switch
    {
        "marking-list" or "marking-context" or "marking-page" => "marking.read",
        "marking-submit" or "marking-reconcile" => "marking.write",
        "marking-pending" => "mistake.pending.read",
        "marking-collect" => "mistake.collect",
        "marking-recrop" => "mistake.recrop",
        _ => null
    };

    public static async Task<IResult?> CheckAsync(HttpContext http, string? legacyKey, string? required)
    {
        var headers = http.Request.Headers;
        if (!headers.ContainsKey(ApiKeyHandler.Header))
        {
            return legacyKey is { Length: >= 32 } && !string.IsNullOrWhiteSpace(legacyKey) &&
                headers.Authorization.Count == 1 &&
                CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes("Bearer " + legacyKey)),
                    SHA256.HashData(Encoding.UTF8.GetBytes(headers.Authorization.ToString())))
                ? null : Results.Unauthorized();
        }
        if (headers.ContainsKey("Authorization")) return Results.Unauthorized();
        var result = await http.AuthenticateAsync(ApiKeyHandler.SchemeName);
        if (!result.Succeeded || result.Principal == null)
            return Results.Challenge(authenticationSchemes: [ApiKeyHandler.SchemeName]);
        http.User = result.Principal;
        var allowed = required != null && ApiKeyHandler.HasScope(http.User, required);
        http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(PortalAccess))
            .LogInformation("Portal {AppId} requested {Scope}: allowed={Allowed}", ApiKeyHandler.GetAppId(http.User), required, allowed);
        return allowed ? null : Results.StatusCode(StatusCodes.Status403Forbidden);
    }
}
