using Microsoft.AspNetCore.Http;

namespace Exercita.Service.Tests;

internal sealed record ResponseEnvelope(bool? Success, string? ErrorCode, object? Data, int? StatusCode)
{
    internal static ResponseEnvelope Read(IResult result)
    {
        var value = Assert.IsAssignableFrom<IValueHttpResult>(result).Value;
        Assert.NotNull(value);
        var type = value.GetType();
        return new ResponseEnvelope(
            (bool?)type.GetProperty("success")?.GetValue(value),
            (string?)type.GetProperty("errorCode")?.GetValue(value),
            type.GetProperty("data")?.GetValue(value),
            (result as IStatusCodeHttpResult)?.StatusCode);
    }
}
