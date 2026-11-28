using System.Net;
using Microsoft.AspNetCore.Http;

namespace Exercita.Service;

/// <summary>
/// 统一 HTTP 响应信封 helper（按 06-CONVENTIONS §响应信封 + 02-SPEC §3 错误码表）。
/// 所有 NormalHttpEndpoints / PeriodicCheckInEndpoints 的返回必须走此 helper。
/// </summary>
public static class HomeworkHttpResponse
{
    /// <summary>
    /// 成功响应：{ "success": true, "data": { ... } }
    /// </summary>
    public static IResult Ok<T>(T data) => Results.Ok(new { success = true, data });

    /// <summary>
    /// 成功响应（无 data，仅 success=true）。
    /// </summary>
    public static IResult Ok() => Results.Ok(new { success = true });

    /// <summary>
    /// 400 Bad Request：{ "success": false, "errorCode": "...", "message": "..." }
    /// </summary>
    public static IResult BadRequest(string errorCode, string message)
        => Results.BadRequest(new { success = false, errorCode, message });

    /// <summary>
    /// 403 Forbidden。
    /// </summary>
    public static IResult Forbidden(string errorCode, string message)
        => Results.Json(new { success = false, errorCode, message }, statusCode: (int)HttpStatusCode.Forbidden);

    /// <summary>
    /// 404 Not Found。
    /// </summary>
    public static IResult NotFound(string errorCode, string message)
        => Results.NotFound(new { success = false, errorCode, message });

    /// <summary>
    /// 409 Conflict。
    /// </summary>
    public static IResult Conflict(string errorCode, string message)
        => Results.Json(new { success = false, errorCode, message }, statusCode: (int)HttpStatusCode.Conflict);

    /// <summary>
    /// 500 Internal Server Error。
    /// </summary>
    public static IResult Internal(string message)
        => Results.Json(new { success = false, errorCode = "HOMEWORK_INTERNAL", message }, statusCode: (int)HttpStatusCode.InternalServerError);
}
