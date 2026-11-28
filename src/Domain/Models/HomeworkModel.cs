using System;
using System.Collections.Generic;

namespace Exercita.Domain.Models;

public class HomeworkModel
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string StudentId { get; set; } = string.Empty;
    public int Subject { get; set; }
    public string? Title { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public int AssignmentVersion { get; set; }
    public string? AssignmentInstructions { get; set; }
    public string? GradingType { get; set; }
    public decimal? MaxScore { get; set; }
    public int Status { get; set; }
    public DateTimeOffset? Deadline { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? AssignedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }

    // PeriodicCheckIn fields
    public string HomeworkType { get; set; } = "Normal";
    public int? PeriodDays { get; set; }
    public DateOnly? StartDate { get; set; }
    public Guid? TeacherId { get; set; }

    /// <summary>
    /// Stable batch identifier for PeriodicCheckIn tasks. All homework rows created by a single
    /// CreatePeriodic request share the same BatchId. Null for Normal tasks and legacy
    /// PeriodicCheckIn rows created before this column existed.
    /// </summary>
    public Guid? BatchId { get; set; }

    /// <summary>
    /// Referenced vocabulary learning plan (VocabularyPlan homework only). Homework stores the
    /// identifier only; plan parameters, progress and check-in statistics are owned by the
    /// Vocabulary Learning context (see ADR-0019). Null for every other homework type.
    /// </summary>
    public Guid? PlanId { get; set; }

    /// <summary>
    /// Idempotency key of the creating VocabularyPlan assignment request. All rows created by
    /// one request share it; replaying the same operationId returns the originally created rows.
    /// Null for every other homework type and for rows created before this column existed.
    /// </summary>
    public Guid? OperationId { get; set; }
}

public class HomeworkDetailModel
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid HomeworkId { get; set; }
    public List<string> ImagePaths { get; set; } = new();
    // Legacy compatibility field. New writes use the explicit fields below.
    public string? Comments { get; set; }
    public string? AssignmentInstructions { get; set; }
    public string? SubmissionComments { get; set; }
    public DateTimeOffset? SubmittedAt { get; set; }
    public int? Score { get; set; }
    public decimal? GradeValue { get; set; }
    public string? ReviewComments { get; set; }
    public Guid? ReviewedBy { get; set; }
    public DateTimeOffset? ReviewedAt { get; set; }
}

public class HomeworkProcessLogModel
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid HomeworkId { get; set; }
    public int Action { get; set; }
    public string? Details { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// A teacher-facing summary of one PeriodicCheckIn task batch. One batch = one teacher assignment
/// (one CreatePeriodic request), regardless of how many student homework rows it contains.
/// </summary>
public class PeriodicBatchSummaryModel
{
    /// <summary>Stable batch identifier. May be null for legacy rows; the batch query synthesizes a
    /// fallback grouping key in that case.</summary>
    public Guid? BatchId { get; set; }

    /// <summary>A representative homework row id (the first student row in the batch) used to open
    /// the student-progress view.</summary>
    public Guid RepresentativeHomeworkId { get; set; }

    public string Title { get; set; } = string.Empty;
    public int Subject { get; set; }
    public DateOnly StartDate { get; set; }
    public int PeriodDays { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? AssignedAt { get; set; }
    public int StudentCount { get; set; }
    public string HomeworkType { get; set; } = HomeworkTypeConstants.PeriodicCheckIn;
}

public class TeacherTaskSummaryModel
{
    public Guid Id { get; set; }
    public Guid? BatchId { get; set; }
    public string StudentId { get; set; } = string.Empty;
    public Guid? TeacherId { get; set; }
    public int Subject { get; set; }
    public string Title { get; set; } = string.Empty;
    public int? Status { get; set; }
    public DateOnly? StartDate { get; set; }
    public int? PeriodDays { get; set; }
    public int StudentCount { get; set; }
    public DateTimeOffset? Deadline { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? AssignedAt { get; set; }
    public string HomeworkType { get; set; } = HomeworkTypeConstants.Normal;
    public string? ThumbnailImagePath { get; set; }

    /// <summary>Referenced vocabulary learning plan; only set for VocabularyPlan homework.
    /// Null for every other type.</summary>
    public Guid? PlanId { get; set; }
}
