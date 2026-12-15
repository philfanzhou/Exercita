namespace Exercita.Domain.Models;

public class HomeworkAssignmentUpdate
{
    public Guid ActorId { get; set; }
    public int? ExpectedVersion { get; set; }
    public DateTimeOffset? ConfirmResetForUpdatedAt { get; set; }
    public string? GradingType { get; set; }
    public decimal? MaxScore { get; set; }
    public string? Title { get; set; }
    public string? AssignmentInstructions { get; set; }
    public DateTimeOffset? Deadline { get; set; }
    public bool ClearDeadline { get; set; }
    public int? PeriodDays { get; set; }
    public DateOnly? StartDate { get; set; }
    // Null preserves existing attachments for older clients; an empty list removes them.
    public List<HomeworkAttachmentModel>? Attachments { get; set; }
}
