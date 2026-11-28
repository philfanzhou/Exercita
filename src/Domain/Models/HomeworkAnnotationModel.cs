namespace Exercita.Domain.Models;

public class HomeworkAnnotationModel
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid HomeworkId { get; set; }
    public string SourceImagePath { get; set; } = string.Empty;
    public string DocumentJson { get; set; } = "{\"version\":1,\"marks\":[]}";
    public Guid EditToken { get; set; } = Guid.NewGuid();
    public Guid? UpdatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
