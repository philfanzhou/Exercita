namespace Exercita.Domain.Services;

/// <summary>
/// Shared pagination clamping for the homework lists. The HTTP endpoints and the domain service
/// normalize the requested page and size the same way, so the documented limits (first page,
/// per-list default size, maximum size) live in one place.
/// </summary>
public static class Paging
{
    /// <summary>The first page number; a page number below one is treated as the first page.</summary>
    public const int FirstPage = 1;

    /// <summary>Maximum page size accepted by every homework list query.</summary>
    public const int MaxSize = 100;

    /// <summary>Default page size of the student homework list.</summary>
    public const int DefaultListSize = 10;

    /// <summary>Default page size of the teacher task list.</summary>
    public const int DefaultTeacherTaskSize = 20;

    /// <summary>
    /// Returns the requested page number, or the first page when it is missing or not positive.
    /// </summary>
    public static int NormalizePage(int? page)
        => page is null or <= 0 ? FirstPage : page.Value;

    /// <summary>
    /// Returns the requested page size: the given default when it is missing or not positive,
    /// the maximum size when it is larger, and the requested size otherwise.
    /// </summary>
    public static int NormalizeSize(int? size, int defaultSize)
        => size switch
        {
            null or <= 0 => defaultSize,
            > MaxSize => MaxSize,
            _ => size.Value
        };
}
