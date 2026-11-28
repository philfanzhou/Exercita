using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;

namespace Exercita.Database.Entities;

[Table("homework_daily_submission")]
public class HomeworkDailySubmissionEntity
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Column("homework_id")]
    [Required]
    public Guid HomeworkId { get; set; }

    [Column("student_id")]
    [Required]
    public Guid StudentId { get; set; }

    [Column("sub_date")]
    [Required]
    public DateOnly SubDate { get; set; }

    [Column("image_paths")]
    [Required]
    public List<string> ImagePaths { get; set; } = new();

    [Column("status")]
    [MaxLength(20)]
    [Required]
    public string Status { get; set; } = "absent";

    [Column("submitted_at")]
    public DateTimeOffset? SubmittedAt { get; set; }

    [Column("created_at")]
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    [ForeignKey("HomeworkId")]
    public virtual HomeworkEntity Homework { get; set; } = null!;
}
