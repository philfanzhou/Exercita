namespace Exercita.Domain.Models;

/// <summary>Card fields only. The detail route owns the full image list and annotations.</summary>
public sealed record SubmissionSummary(
    int ImageCount, string? SubmissionComments, DateTimeOffset? SubmittedAt,
    decimal? GradeValue, string? ReviewComments, DateTimeOffset? ReviewedAt);
