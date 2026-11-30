using Exercita.Domain.Models;

namespace Exercita.Service;

public class CreateHomeworkHttpRequest
{
    public Guid? Id { get; set; }
    public List<HomeworkAttachmentModel>? Attachments { get; set; }
    public string StudentId { get; set; } = string.Empty;
    public string TeacherId { get; set; } = string.Empty;
    public int Subject { get; set; }
    public string? Title { get; set; }
    public List<string>? ImagePaths { get; set; }
    public string? AssignmentInstructions { get; set; }
    public string? GradingType { get; set; }
    public decimal? MaxScore { get; set; }
    // Legacy request alias retained for compatibility.
    public string? Comments { get; set; }
    public DateTimeOffset? Deadline { get; set; }
}

public class UpdateHomeworkHttpRequest
{
    public Guid ActorId { get; set; }
    public int? ExpectedVersion { get; set; }
    public bool ClearDeadline { get; set; }
    public int? PeriodDays { get; set; }
    public DateOnly? StartDate { get; set; }
    public List<HomeworkAttachmentModel>? Attachments { get; set; }
    public string? Title { get; set; }
    public int? Subject { get; set; }
    public string? AssignmentInstructions { get; set; }
    // Legacy request alias retained for compatibility.
    public string? Comments { get; set; }
    public DateTimeOffset? Deadline { get; set; }
}

public class SubmitHomeworkHttpRequest
{
    public string StudentId { get; set; } = string.Empty;
    public List<string>? ImagePaths { get; set; }
    public string? Comments { get; set; }
}

public class ReviewHomeworkHttpRequest
{
    public string ReviewerId { get; set; } = string.Empty;
    public string? ReviewComments { get; set; }
    public decimal? GradeValue { get; set; }
    // Legacy request alias retained for 100-point integer clients.
    public int? Score { get; set; }
}

public class SaveHomeworkAnnotationHttpRequest
{
    public string SourceImagePath { get; set; } = string.Empty;
    public string DocumentJson { get; set; } = string.Empty;
    public Guid TeacherId { get; set; }
    public Guid? BaseEditToken { get; set; }
}

public class LogHomeworkProcessHttpRequest
{
    // Accepted for older callers; the log entry is keyed by the homework, not the student.
    public string StudentId { get; set; } = string.Empty;
    public ProcessAction Action { get; set; }
    public string? Details { get; set; }
}
