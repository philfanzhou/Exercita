namespace Exercita.Domain.Services;

/// <summary>
/// Shared subject range for homework assignments. The HTTP endpoints and the domain service
/// accept the same subject codes, so the documented limits live in one place.
/// </summary>
public static class SubjectRange
{
    /// <summary>The lowest accepted subject code.</summary>
    public const int MinSubject = 0;

    /// <summary>The highest accepted subject code.</summary>
    public const int MaxSubject = 9;

    /// <summary>
    /// Returns true when the subject code is inside the accepted range.
    /// </summary>
    public static bool IsValid(int subject)
        => subject >= MinSubject && subject <= MaxSubject;
}
