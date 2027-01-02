namespace Exercita.Domain.Models;

public class HomeworkDailySubmissionModel
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid HomeworkId { get; set; }
    public Guid StudentId { get; set; }
    public DateOnly SubDate { get; set; }
    public List<string> ImagePaths { get; set; } = new();
    public string Status { get; set; } = SubmissionStatusConstants.Absent;
    public DateTimeOffset? SubmittedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class CalendarViewModel
{
    public int RequiredDays { get; set; }
    public DateOnly WindowStart { get; set; }
    public DateOnly WindowEnd { get; set; }
    public List<CalendarDayEntry> Submissions { get; set; } = new();
}

public class CalendarDayEntry
{
    public int[] FailedPositions { get; set; } = [];
    public bool ImagesPending { get; set; }
    public DateOnly Date { get; set; }
    public string Status { get; set; } = SubmissionStatusConstants.Absent; // absent / submitted
    public int ImageCount { get; set; }

    /// <summary>
    /// Images submitted on this day, empty for absent days. Lets a student review a finished
    /// check-in without reopening the submission flow.
    /// </summary>
    public List<string> ImagePaths { get; set; } = new();
}

public class StudentProgressModel
{
    public string StudentId { get; set; } = string.Empty;
    public string? StudentName { get; set; }
    public int ActualDays { get; set; }
    public int RequiredDays { get; set; }
    public double CompletionRate { get; set; }
    public DateOnly? LastSubmittedOn { get; set; }
}

public static class HomeworkTypeConstants
{
    public const string Normal = "Normal";
    public const string PeriodicCheckIn = "PeriodicCheckIn";
    public const string PrintThenSubmit = "PrintThenSubmit"; // reserved
    public const string VocabularyPlan = "VocabularyPlan";
}

public static class GradingTypeConstants
{
    public const string Percentage = "Percentage";
    public const string Points = "Points";
    public const string CommentOnly = "CommentOnly";
}

public static class SubmissionStatusConstants
{
    public const string Submitted = "submitted";
    public const string Absent = "absent";
}
