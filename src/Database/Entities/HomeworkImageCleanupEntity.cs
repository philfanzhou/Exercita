using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Exercita.Database.Entities;

[Table("homework_image_cleanup")]
public class HomeworkImageCleanupEntity
{
    [Key, Column("id")] public Guid Id { get; set; } = Guid.NewGuid();
    [Column("homework_id")] public Guid HomeworkId { get; set; }
    [Column("student_id")] public string StudentId { get; set; } = string.Empty;
    [Column("image_path")] public string ImagePath { get; set; } = string.Empty;
    [Column("created_at")] public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    [Column("next_attempt_at")] public DateTimeOffset? NextAttemptAt { get; set; }
}
