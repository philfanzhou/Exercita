using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Exercita.Database.Entities;

[Table("homework_detail")]
public class HomeworkDetailEntity
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Column("homework_id")]
    [Required]
    public Guid HomeworkId { get; set; }

    [Column("image_paths")]
    public List<string> ImagePaths { get; set; } = new();

    [Column("comments")]
    public string? Comments { get; set; }

    [Column("assignment_instructions")]
    public string? AssignmentInstructions { get; set; }

    [Column("submission_comments")]
    public string? SubmissionComments { get; set; }

    [Column("submitted_at")]
    public DateTimeOffset? SubmittedAt { get; set; }

    [Column("score")]
    public int? Score { get; set; }

    [Column("grade_value", TypeName = "numeric(10,2)")]
    public decimal? GradeValue { get; set; }

    [Column("review_comments")]
    public string? ReviewComments { get; set; }

    [Column("reviewed_by")]
    public Guid? ReviewedBy { get; set; }

    [Column("reviewed_at")]
    public DateTimeOffset? ReviewedAt { get; set; }

    [ForeignKey("HomeworkId")]
    public virtual HomeworkEntity Homework { get; set; } = null!;
}
