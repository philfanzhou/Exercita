using Exercita.Domain.Services;

namespace Exercita.Domain.Models;

/// <summary>Inclusive local midnight through exclusive local midnight, with each boundary's offset.</summary>
public sealed record HomeworkDateRange(DateTimeOffset From, DateTimeOffset Before)
{
    public static HomeworkDateRange Create(DateTimeOffset? from, DateTimeOffset? before)
    {
        if (!from.HasValue && !before.HasValue)
        {
            var tomorrow = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(1), TimeSpan.Zero);
            return new(tomorrow.AddDays(-14), tomorrow);
        }

        if (!from.HasValue || !before.HasValue ||
            from.Value.TimeOfDay != TimeSpan.Zero || before.Value.TimeOfDay != TimeSpan.Zero)
            throw InvalidRange();

        var days = (before.Value.Date - from.Value.Date).Days;
        var tomorrowAtEndOffset = DateTimeOffset.UtcNow.ToOffset(before.Value.Offset).Date.AddDays(1);
        if (days is < 1 or > 90 || before.Value <= from.Value || before.Value.Date > tomorrowAtEndOffset)
            throw InvalidRange();

        return new(from.Value, before.Value);
    }

    private static HomeworkValidationException InvalidRange() => new(
        "HOMEWORK_INVALID_DATE_RANGE", "Provide both midnight boundaries for 1 to 90 local days, ending no later than today.");
}
