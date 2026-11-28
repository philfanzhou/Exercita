using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Exercita.Database.Entities;

[Table("homework")]
public class HomeworkEntity
{
    [Column("deleted_at")]
    public DateTimeOffset? DeletedAt { get; set; }

    [Column("assignment_version"), ConcurrencyCheck]
    public int AssignmentVersion { get; set; }

    [Key]
    [Column("id")]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Column("student_id")]
    [Required]
    [MaxLength(36)]
    public string StudentId { get; set; } = string.Empty;

    [Column("subject")]
    public int Subject { get; set; }

    [Column("title")]
    [MaxLength(200)]
    public string? Title { get; set; }

    [Column("assignment_instructions")]
    public string? AssignmentInstructions { get; set; }

    [Column("grading_type")]
    [MaxLength(30)]
    public string? GradingType { get; set; }

    [Column("max_score", TypeName = "numeric(10,2)")]
    public decimal? MaxScore { get; set; }

    [Column("status")]
    public int Status { get; set; }

    [Column("deadline")]
    public DateTimeOffset? Deadline { get; set; }

    [Column("created_at")]
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    [Column("updated_at")]
    [ConcurrencyCheck]
    public DateTimeOffset? UpdatedAt { get; set; }

    [Column("assigned_at")]
    public DateTimeOffset? AssignedAt { get; set; }

    [Column("homework_type")]
    [MaxLength(30)]
    public string HomeworkType { get; set; } = "Normal";

    [Column("period_days")]
    public int? PeriodDays { get; set; }

    [Column("start_date")]
    public DateOnly? StartDate { get; set; }

    [Column("teacher_id")]
    public Guid? TeacherId { get; set; }

    /// <summary>
    /// Stable batch identifier for PeriodicCheckIn tasks. All homework rows created by a single
    /// CreatePeriodic request share the same BatchId. Null for Normal tasks and legacy
    /// PeriodicCheckIn rows created before this column existed.
    /// </summary>
    [Column("batch_id")]
    public Guid? BatchId { get; set; }

    /// <summary>
    /// Referenced vocabulary learning plan (VocabularyPlan homework only). Unique among
    /// non-null values (UX_homework_plan_id); Homework owns no plan data beyond this reference.
    /// </summary>
    [Column("plan_id")]
    public Guid? PlanId { get; set; }

    /// <summary>
    /// Idempotency key shared by all rows of one VocabularyPlan assignment request.
    /// Unique per (operation_id, student_id) among non-null values
    /// (UX_homework_operation_student).
    /// </summary>
    [Column("operation_id")]
    public Guid? OperationId { get; set; }
}
