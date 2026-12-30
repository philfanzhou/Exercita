using System.Globalization;
using Exercita.Domain.Models;

namespace Exercita.Domain.Services;

public partial class HomeworkDomainService
{
    private const decimal DefaultMaxScore = 100m;
    private const decimal MaximumAllowedScore = 10_000m;

    /// <summary>Smallest accepted maximum score of a points-graded homework.</summary>
    private const decimal MinimumAllowedScore = 0.01m;

    /// <summary>Highest accepted grade value of a percentage-graded homework.</summary>
    private const decimal MaximumPercentageGrade = 100m;

    /// <summary>Lowest accepted grade value of every grading scheme.</summary>
    private const decimal MinimumGradeValue = 0m;

    /// <summary>Highest grade value that may be mirrored into the legacy 100-point score.</summary>
    private const decimal MaximumLegacyScore = 100m;

    /// <summary>Decimal places kept when a score or grade value is rounded for comparison.</summary>
    private const int MaxScoreDecimalPlaces = 2;

    public async Task<bool> ReviewHomeworkAsync(Guid homeworkId, string reviewerId,
        string? reviewComments, decimal? gradeValue, int? expectedVersion = null,
        CancellationToken cancellationToken = default, Guid? reviewLogId = null, string? audit = null, bool deferGrade = false)
    {
        var homework = await _homework.GetByIdAsync(homeworkId, cancellationToken);
        if (homework == null) return false;
        if (!Guid.TryParse(reviewerId, out var reviewerGuid) || reviewerGuid == Guid.Empty)
            throw new HomeworkValidationException("HOMEWORK_FORBIDDEN", "无法识别批阅教师");
        if (homework.HomeworkType != HomeworkTypeConstants.Normal)
            throw NotNormalTypeError();
        if (homework.Status is not ((int)HomeworkStatus.Submitted) and not ((int)HomeworkStatus.Reviewed))
            throw new HomeworkValidationException("HOMEWORK_INVALID_STATUS", "只有已提交或已批阅作业可以批阅");

        if (expectedVersion.HasValue && expectedVersion != homework.AssignmentVersion)
            throw new HomeworkValidationException("HOMEWORK_CONFLICT", "Assignment changed. Reload before reviewing.");
        NormalizeGrading(homework);
        if (!deferGrade) ValidateGradeValue(homework, gradeValue);
        else if (gradeValue.HasValue || reviewLogId == null || homework.GradingType == GradingTypeConstants.CommentOnly)
            throw new HomeworkValidationException("HOMEWORK_INVALID_GRADE_VALUE", "Invalid deferred grade.");

        var detail = await _details.GetByHomeworkIdAsync(homeworkId, cancellationToken);
        if (detail == null)
            throw DetailNotFoundError();

        var isUpdate = homework.Status == (int)HomeworkStatus.Reviewed;
        var previousGradeValue = detail.GradeValue ?? detail.Score;
        if (deferGrade && previousGradeValue.HasValue)
            throw new HomeworkValidationException("HOMEWORK_CONFLICT", "Cannot erase an existing grade.");
        var previousComments = detail.ReviewComments;
        var reviewedAt = DateTimeOffset.UtcNow;
        homework.Status = (int)HomeworkStatus.Reviewed;
        homework.UpdatedAt = reviewedAt;
        detail.GradeValue = homework.GradingType == GradingTypeConstants.CommentOnly
            ? null
            : gradeValue;
        detail.Score = ShouldMirrorLegacyScore(homework, gradeValue)
            ? decimal.ToInt32(gradeValue!.Value)
            : null;
        detail.ReviewComments = string.IsNullOrWhiteSpace(reviewComments) ? null : reviewComments.Trim();
        detail.ReviewedBy = reviewerGuid;
        detail.ReviewedAt = reviewedAt;

        var processLog = new HomeworkProcessLogModel
        {
            Id = reviewLogId ?? Guid.NewGuid(),
            HomeworkId = homeworkId,
            Action = (int)ProcessAction.Reviewed,
            Details = BuildReviewLogDetails(
                isUpdate,
                reviewerGuid,
                homework.GradingType!,
                previousGradeValue,
                detail.GradeValue,
                previousComments,
                detail.ReviewComments) + audit,
            CreatedAt = DateTimeOffset.UtcNow
        };
        await _processLog.AddAsync(processLog, cancellationToken);

        await _details.UpdateAsync(detail, cancellationToken);
        await _homework.UpdateAsync(homework, cancellationToken);
        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return true;
    }

    private static void NormalizeGrading(HomeworkModel homework)
    {
        if (homework.HomeworkType != HomeworkTypeConstants.Normal)
            return;

        var gradingType = string.IsNullOrWhiteSpace(homework.GradingType)
            ? GradingTypeConstants.Points
            : homework.GradingType.Trim();
        gradingType = gradingType.ToLowerInvariant() switch
        {
            "percentage" => GradingTypeConstants.Percentage,
            "points" => GradingTypeConstants.Points,
            "commentonly" => GradingTypeConstants.CommentOnly,
            _ => throw new HomeworkValidationException(
                "HOMEWORK_INVALID_GRADING_TYPE",
                "批阅方式无效"),
        };

        homework.GradingType = gradingType;
        if (gradingType == GradingTypeConstants.Points)
        {
            var maxScore = homework.MaxScore ?? DefaultMaxScore;
            if (maxScore < MinimumAllowedScore
                || maxScore > MaximumAllowedScore
                || decimal.Round(maxScore, MaxScoreDecimalPlaces) != maxScore)
            {
                throw new HomeworkValidationException(
                    "HOMEWORK_INVALID_MAX_SCORE",
                    $"满分必须在{MinimumAllowedScore.ToString(CultureInfo.InvariantCulture)}到{MaximumAllowedScore.ToString(CultureInfo.InvariantCulture)}之间，且最多保留两位小数");
            }

            homework.MaxScore = maxScore;
            return;
        }

        homework.MaxScore = null;
    }

    public static void ValidateReviewGrade(string? gradingType, decimal? maxScore, decimal? gradeValue)
    {
        var homework = new HomeworkModel
        {
            HomeworkType = HomeworkTypeConstants.Normal, GradingType = gradingType, MaxScore = maxScore
        };
        NormalizeGrading(homework);
        ValidateGradeValue(homework, gradeValue);
    }

    private static void ValidateGradeValue(HomeworkModel homework, decimal? gradeValue)
    {
        if (homework.GradingType == GradingTypeConstants.CommentOnly)
        {
            if (gradeValue.HasValue)
            {
                throw new HomeworkValidationException(
                    "HOMEWORK_GRADE_VALUE_NOT_ALLOWED",
                    "Unscored homework cannot have a numeric grade");
            }

            return;
        }

        if (!gradeValue.HasValue)
            throw new HomeworkValidationException("HOMEWORK_GRADE_VALUE_REQUIRED", "请填写批阅结果");
        if (decimal.Round(gradeValue.Value, MaxScoreDecimalPlaces) != gradeValue.Value)
        {
            throw new HomeworkValidationException(
                "HOMEWORK_INVALID_GRADE_VALUE",
                "批阅结果最多保留两位小数");
        }

        var maximum = homework.GradingType == GradingTypeConstants.Percentage
            ? MaximumPercentageGrade
            : homework.MaxScore ?? DefaultMaxScore;
        if (gradeValue.Value < MinimumGradeValue || gradeValue.Value > maximum)
        {
            throw new HomeworkValidationException(
                "HOMEWORK_INVALID_GRADE_VALUE",
                $"批阅结果必须在0到{maximum.ToString("0.##", CultureInfo.InvariantCulture)}之间");
        }
    }

    private static bool ShouldMirrorLegacyScore(HomeworkModel homework, decimal? gradeValue)
        => homework.GradingType == GradingTypeConstants.Points
           && homework.MaxScore == DefaultMaxScore
           && gradeValue.HasValue
           && decimal.Truncate(gradeValue.Value) == gradeValue.Value
           && gradeValue.Value is >= MinimumGradeValue and <= MaximumLegacyScore;

    private static string BuildReviewLogDetails(
        bool isUpdate,
        Guid reviewerId,
        string gradingType,
        decimal? previousValue,
        decimal? currentValue,
        string? previousComments,
        string? currentComments)
    {
        static string FormatValue(decimal? value)
            => value?.ToString("0.##", CultureInfo.InvariantCulture) ?? "none";

        return $"Homework review {(isUpdate ? "updated" : "completed")}. "
               + $"Reviewer: {reviewerId:D}; GradingType: {gradingType}; "
               + $"Value: {FormatValue(previousValue)} -> {FormatValue(currentValue)}; "
               + $"CommentsChanged: {!string.Equals(previousComments, currentComments, StringComparison.Ordinal)}";
    }
}
