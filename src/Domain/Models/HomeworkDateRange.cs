using Exercita.Domain.Services;

namespace Exercita.Domain.Models;

/// <summary>Inclusive local midnight through exclusive local midnight, with each boundary's offset.</summary>
public sealed record HomeworkDateRange(DateTimeOffset From, DateTimeOffset Before)
{
    /// <summary>Days covered by the default range when the caller supplies no boundary.</summary>
    private const int DefaultRangeDays = 14;

    /// <summary>Smallest number of local days a range may span.</summary>
    private const int MinRangeDays = 1;

    /// <summary>Largest number of local days a range may span.</summary>
    private const int MaxRangeDays = 90;

    /// <summary>Days from the current local day to the exclusive end of a range.</summary>
    private const int TomorrowOffsetDays = 1;

    public static HomeworkDateRange Create(DateTimeOffset? from, DateTimeOffset? before)
    {
        if (!from.HasValue && !before.HasValue)
        {
            var tomorrow = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(TomorrowOffsetDays), TimeSpan.Zero);
            return new(tomorrow.AddDays(-DefaultRangeDays), tomorrow);
        }

        if (!from.HasValue || !before.HasValue ||
            from.Value.TimeOfDay != TimeSpan.Zero || before.Value.TimeOfDay != TimeSpan.Zero)
            throw InvalidRange();

        var days = (before.Value.Date - from.Value.Date).Days;
        var tomorrowAtEndOffset = DateTimeOffset.UtcNow.ToOffset(before.Value.Offset).Date.AddDays(TomorrowOffsetDays);
        if (days is < MinRangeDays or > MaxRangeDays || before.Value <= from.Value || before.Value.Date > tomorrowAtEndOffset)
            throw InvalidRange();

        return new(from.Value, before.Value);
    }

    private static HomeworkValidationException InvalidRange() => new(
        "HOMEWORK_INVALID_DATE_RANGE",
        $"Provide both midnight boundaries for {MinRangeDays} to {MaxRangeDays} local days, ending no later than today.");
}
