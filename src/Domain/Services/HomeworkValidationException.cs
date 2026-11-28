namespace Exercita.Domain.Services;

/// <summary>
/// Structured domain exception for Homework. Carries a stable <see cref="ErrorCode"/>
/// (HOMEWORK_* series, see 02-SPEC §3) so endpoints never need to parse <see cref="Exception.Message"/>
/// to decide the HTTP status code.
/// </summary>
public class HomeworkValidationException : Exception
{
    public string ErrorCode { get; }

    public HomeworkValidationException(string message)
        : base(message)
    {
        ErrorCode = "HOMEWORK_VALIDATION_ERROR";
    }

    public HomeworkValidationException(string errorCode, string message)
        : base(message)
    {
        ErrorCode = errorCode;
    }
}
