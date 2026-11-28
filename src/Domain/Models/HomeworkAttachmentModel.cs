namespace Exercita.Domain.Models;

public class HomeworkAttachmentModel
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid HomeworkId { get; set; }
    public string Kind { get; set; } = "image";
    public string? ImagePath { get; set; }
    public string? Url { get; set; }
    public string? DisplayName { get; set; }
    public int SortOrder { get; set; }
}
