using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Exercita.Database.Entities;

[Table("homework_process_log")]
public class HomeworkProcessLogEntity
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Column("homework_id")]
    [Required]
    public Guid HomeworkId { get; set; }

    [Column("action")]
    public int Action { get; set; }

    [Column("details")]
    public string? Details { get; set; }

    [Column("created_at")]
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    [ForeignKey("HomeworkId")]
    public virtual HomeworkEntity Homework { get; set; } = null!;
}
