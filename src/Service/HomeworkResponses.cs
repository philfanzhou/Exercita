using Exercita.Domain.Models;

namespace Exercita.Service;

public class HomeworkViewResponse
{
    public List<HomeworkAttachmentModel> Attachments { get; set; } = new();
    public int AssignmentVersion { get; set; }
    public bool HasSubmissions { get; set; }
    public int? PeriodDays { get; set; }
    public DateOnly? StartDate { get; set; }
    public Guid Id { get; set; }
    public string StudentId { get; set; } = string.Empty;
    public Guid? TeacherId { get; set; }
    public int Subject { get; set; }
    public string? Title { get; set; }
    public int Status { get; set; }
    public DateTimeOffset? Deadline { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? AssignedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public string HomeworkType { get; set; } = "Normal";

    /// <summary>Referenced vocabulary learning plan; only non-null for VocabularyPlan homework.</summary>
    public Guid? PlanId { get; set; }

    public string? AssignmentInstructions { get; set; }
    public string? GradingType { get; set; }
    public decimal? MaxScore { get; set; }
    public HomeworkDetailViewResponse? Detail { get; set; }
}

public class HomeworkDetailViewResponse
{
    public int[] FailedPositions { get; set; } = [];
    public bool ImagesPending { get; set; }
    public List<string> ImagePaths { get; set; } = new();
    public string? Comments { get; set; }
    public string? AssignmentInstructions { get; set; }
    public string? SubmissionComments { get; set; }
    public DateTimeOffset? SubmittedAt { get; set; }
    public int? Score { get; set; }
    public decimal? GradeValue { get; set; }
    public string? ReviewComments { get; set; }
    public Guid? ReviewedBy { get; set; }
    public DateTimeOffset? ReviewedAt { get; set; }
    public List<HomeworkAnnotationViewResponse> Annotations { get; set; } = new();
}

public class HomeworkAnnotationViewResponse
{
    public Guid Id { get; set; }
    public string SourceImagePath { get; set; } = string.Empty;
    public Guid EditToken { get; set; }
    public string DocumentJson { get; set; } = string.Empty;
    public DateTimeOffset UpdatedAt { get; set; }
}
