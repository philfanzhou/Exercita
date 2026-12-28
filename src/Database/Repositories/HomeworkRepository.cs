using Microsoft.EntityFrameworkCore;
using Exercita.Database.Entities;
using Exercita.Domain.Models;
using Exercita.Domain.Repositories;
using Mapster;

namespace Exercita.Database.Repositories;

public class HomeworkRepository : IHomeworkRepository
{
    private readonly HomeworkDbContext _dbContext;

    public HomeworkRepository(HomeworkDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task AddAsync(HomeworkModel model, CancellationToken cancellationToken = default)
    {
        var entity = model.Adapt<HomeworkEntity>();
        await _dbContext.Homeworks.AddAsync(entity, cancellationToken);
    }

    public async Task<HomeworkModel?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var entity = await _dbContext.Homeworks.AsNoTracking()
            .FirstOrDefaultAsync(h => h.Id == id, cancellationToken);
        if (entity is not { DeletedAt: null }) return null;
        var model = entity.Adapt<HomeworkModel>();
        // A no-tracking read must still carry the concurrency tokens the caller read, so
        // UpdateAsync can use them as EF original values and reject a concurrent write.
        model.OriginalUpdatedAt = entity.UpdatedAt;
        model.OriginalAssignmentVersion = entity.AssignmentVersion;
        model.HasConcurrencySnapshot = true;
        return model;
    }

    public async Task<bool> UpdateAsync(HomeworkModel model, CancellationToken cancellationToken = default)
    {
        var entity = await _dbContext.Homeworks.FindAsync([model.Id], cancellationToken);
        if (entity == null) return false;
        if (model.HasConcurrencySnapshot)
        {
            var entry = _dbContext.Entry(entity);
            entry.Property(e => e.AssignmentVersion).OriginalValue = model.OriginalAssignmentVersion;
            entry.Property(e => e.UpdatedAt).OriginalValue = model.OriginalUpdatedAt;
        }

        entity.DeletedAt = model.DeletedAt;
        entity.AssignmentVersion = model.AssignmentVersion;
        entity.StudentId = model.StudentId;
        entity.Subject = model.Subject;
        entity.Title = model.Title;
        entity.AssignmentInstructions = model.AssignmentInstructions;
        entity.GradingType = model.GradingType;
        entity.MaxScore = model.MaxScore;
        entity.Status = model.Status;
        entity.Deadline = model.Deadline;
        entity.UpdatedAt = model.UpdatedAt;
        entity.AssignedAt = model.AssignedAt;
        entity.HomeworkType = model.HomeworkType;
        entity.PeriodDays = model.PeriodDays;
        entity.StartDate = model.StartDate;
        entity.TeacherId = model.TeacherId;
        entity.BatchId = model.BatchId;
        entity.PlanId = model.PlanId;
        entity.OperationId = model.OperationId;

        _dbContext.Homeworks.Update(entity);
        return true;
    }

    public async Task<(List<HomeworkModel> Items, int TotalCount, Dictionary<int, int> StatusCounts)> GetListAsync(
        string studentId, int subject, int status, int page, int size, HomeworkDateRange range,
        CancellationToken cancellationToken = default)
    {
        var from = range.From.ToUniversalTime();
        var before = range.Before.ToUniversalTime();
        var query = _dbContext.Homeworks.AsNoTracking().Where(h => h.StudentId == studentId &&
            (h.AssignedAt ?? h.CreatedAt) >= from && (h.AssignedAt ?? h.CreatedAt) < before
            && h.HomeworkType != HomeworkTypeConstants.VocabularyPlan);

        if (subject > 0) query = query.Where(h => h.Subject == subject);
        var statusCounts = await query.GroupBy(h => h.Status)
            .Select(group => new { Status = group.Key, Count = group.Count() })
            .ToDictionaryAsync(group => group.Status, group => group.Count, cancellationToken);
        var allCount = statusCounts.Values.Sum();
        statusCounts[0] = allCount;
        if (status > 0) query = query.Where(h => h.Status == status);

        var totalCount = status > 0 ? statusCounts.GetValueOrDefault(status) : allCount;
        var items = await query
            .OrderByDescending(h => h.AssignedAt ?? h.CreatedAt)
            .ThenByDescending(h => h.Id)
            .Skip((page - 1) * size)
            .Take(size)
            .ToListAsync(cancellationToken);

        return (items.Adapt<List<HomeworkModel>>(), totalCount, statusCounts);
    }

    /// <summary>
    /// Finds all Homework rows belonging to the same PeriodicCheckIn batch.
    /// New rows use BatchId. Legacy rows use the complete
    /// (teacher_id, title, subject, start_date, period_days) signature.
    /// </summary>
    public async Task<List<HomeworkModel>> GetSiblingsByBatchAsync(HomeworkModel homework,
        CancellationToken cancellationToken = default)
    {
        // New path: stable batch id groups all student rows created by one request.
        if (homework.BatchId.HasValue)
        {
            var entities = await _dbContext.Homeworks.AsNoTracking()
                .Where(h => h.BatchId == homework.BatchId.Value
                         && h.HomeworkType == HomeworkTypeConstants.PeriodicCheckIn)
                .OrderBy(h => h.StudentId)
                .ToListAsync(cancellationToken);
            return entities.Adapt<List<HomeworkModel>>();
        }

        // Legacy fallback: group by the full task configuration signature including subject.
        // Omitting subject would merge distinct assignments that share the same title/dates
        // but target different subjects — so subject is required in the legacy grouping key.
        if (homework.TeacherId == null)
        {
            return new List<HomeworkModel> { homework };
        }

        var teacherId = homework.TeacherId.Value;
        var title = homework.Title;
        var subject = homework.Subject;
        var startDate = homework.StartDate;
        var periodDays = homework.PeriodDays;

        var legacyEntities = await _dbContext.Homeworks.AsNoTracking()
            .Where(h => h.TeacherId == teacherId
                     && h.Title == title
                     && h.Subject == subject
                     && h.StartDate == startDate
                     && h.PeriodDays == periodDays
                     && h.BatchId == null
                     && h.HomeworkType == HomeworkTypeConstants.PeriodicCheckIn)
            .OrderBy(h => h.StudentId)
            .ToListAsync(cancellationToken);

        return legacyEntities.Adapt<List<HomeworkModel>>();
    }

    public async Task<(List<TeacherTaskSummaryModel> Items, int TotalCount, Dictionary<int, int> StatusCounts)> GetStudentTasksAsync(
        string studentId, int subject, int status, string? homeworkType, int page, int size,
        CancellationToken cancellationToken = default)
    {
        var query = _dbContext.Homeworks.AsNoTracking().Where(h => h.StudentId == studentId &&
            (h.HomeworkType == HomeworkTypeConstants.Normal || h.HomeworkType == HomeworkTypeConstants.PeriodicCheckIn));
        if (subject > 0) query = query.Where(h => h.Subject == subject);
        if (!string.IsNullOrWhiteSpace(homeworkType))
            query = query.Where(h => h.HomeworkType == homeworkType);

        var normal = query.Where(h => h.HomeworkType == HomeworkTypeConstants.Normal);
        var statusCounts = await normal.GroupBy(h => h.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Status, x => x.Count, cancellationToken);

        // One student is already selected. Only legacy check-ins need the configuration
        // columns to distinguish batches. Each normal assignment remains its own task.
        var groups = query.GroupBy(h => new
        {
            NormalId = h.HomeworkType == HomeworkTypeConstants.Normal ? (Guid?)h.Id : null,
            Batch = h.HomeworkType == HomeworkTypeConstants.PeriodicCheckIn ? h.BatchId : null,
            Teacher = h.HomeworkType == HomeworkTypeConstants.PeriodicCheckIn && h.BatchId == null ? h.TeacherId : null,
            Title = h.HomeworkType == HomeworkTypeConstants.PeriodicCheckIn && h.BatchId == null ? h.Title ?? "" : null,
            Subject = h.HomeworkType == HomeworkTypeConstants.PeriodicCheckIn && h.BatchId == null ? h.Subject : 0,
            Start = h.HomeworkType == HomeworkTypeConstants.PeriodicCheckIn && h.BatchId == null ? h.StartDate : null,
            Days = h.HomeworkType == HomeworkTypeConstants.PeriodicCheckIn && h.BatchId == null ? h.PeriodDays : null,
        });

        var total = status > 0 ? statusCounts.GetValueOrDefault(status) : await groups.CountAsync(cancellationToken);
        var offset = (long)(page - 1) * size;
        if (offset >= total) return ([], total, statusCounts);

        // A status filter rules out every check-in. Avoid grouping on this common path.
        var pageGroups = status > 0
            ? await normal.Where(h => h.Status == status)
                .OrderByDescending(h => h.AssignedAt ?? h.CreatedAt).ThenBy(h => h.Id)
                .Skip((int)offset).Take(size)
                .Select(h => new { h.Id, h.CreatedAt, AssignedAt = h.AssignedAt ?? h.CreatedAt, Members = new[] { h.Id } })
                .ToListAsync(cancellationToken)
            : await groups.OrderByDescending(g => g.Max(h => h.AssignedAt ?? h.CreatedAt))
                // PostgreSQL 15 has no min(uuid). Fixed-width UUID text has the same order
                // and uses a single aggregate instead of a correlated sort for every batch.
                .ThenBy(g => g.Min(h => h.Id.ToString()))
                .Skip((int)offset).Take(size)
                .Select(g => new
                {
                    Id = Guid.Parse(g.Min(h => h.Id.ToString())!),
                    CreatedAt = g.Max(h => h.CreatedAt),
                    AssignedAt = g.Max(h => h.AssignedAt ?? h.CreatedAt),
                    Members = g.Select(h => h.Id).ToArray()
                }).ToListAsync(cancellationToken);

        var ids = pageGroups.Select(g => g.Id).ToArray();
        var rows = await query.Where(h => ids.Contains(h.Id)).Select(h => new
        {
            h.Id, h.StudentId, h.TeacherId, h.Subject, h.Title, h.HomeworkType, h.Status,
            h.GradingType, h.MaxScore, h.Deadline, h.BatchId, h.StartDate, h.PeriodDays
        }).ToDictionaryAsync(h => h.Id, cancellationToken);
        var normalIds = rows.Values.Where(h => h.HomeworkType == HomeworkTypeConstants.Normal).Select(h => h.Id).ToList();
        var periodicIds = pageGroups.Where(g => rows.GetValueOrDefault(g.Id)?.HomeworkType == HomeworkTypeConstants.PeriodicCheckIn)
            .SelectMany(g => g.Members).ToList();
        var submissions = await GetSubmissionSummariesAsync(normalIds, cancellationToken);
        var checkIns = await GetCheckInSummariesAsync(periodicIds, studentId, cancellationToken);

        var items = new List<TeacherTaskSummaryModel>();
        foreach (var group in pageGroups)
        {
            if (!rows.TryGetValue(group.Id, out var h)) continue;
            var isNormal = h.HomeworkType == HomeworkTypeConstants.Normal;
            items.Add(new TeacherTaskSummaryModel
            {
                Id = h.Id, StudentId = h.StudentId, TeacherId = h.TeacherId, Subject = h.Subject,
                Title = h.Title ?? string.Empty, HomeworkType = h.HomeworkType, StudentCount = 1,
                CreatedAt = group.CreatedAt, AssignedAt = group.AssignedAt,
                Status = isNormal ? h.Status : null,
                GradingType = isNormal ? h.GradingType ?? GradingTypeConstants.Points : null,
                MaxScore = isNormal && h.GradingType is null or GradingTypeConstants.Points ? h.MaxScore ?? 100m : null,
                Deadline = isNormal ? h.Deadline : null,
                BatchId = isNormal ? null : h.BatchId,
                StartDate = isNormal ? null : h.StartDate,
                PeriodDays = isNormal ? null : h.PeriodDays,
                ThumbnailImagePath = isNormal ? submissions.GetValueOrDefault(h.Id).Thumbnail
                    : group.Members.Select(id => checkIns.GetValueOrDefault(id).Thumbnail).FirstOrDefault(path => path != null),
                SubmissionSummary = isNormal && h.Status is (int)HomeworkStatus.Submitted or (int)HomeworkStatus.Reviewed
                    ? submissions.GetValueOrDefault(h.Id).Summary : null,
                // Ambiguous historic batches still use the original sibling lookup.
                SubmittedDays = !isNormal && group.Members.Length == 1 && Guid.TryParse(studentId, out _)
                    ? checkIns.GetValueOrDefault(h.Id).Days : null,
            });
        }
        return (items, total, statusCounts);
    }

    private async Task<Dictionary<Guid, (string? Thumbnail, SubmissionSummary Summary)>> GetSubmissionSummariesAsync(
        List<Guid> homeworkIds, CancellationToken cancellationToken)
    {
        if (homeworkIds.Count == 0) return [];
        var details = await _dbContext.HomeworkDetails.AsNoTracking()
            .Where(d => homeworkIds.Contains(d.HomeworkId))
            .Select(d => new
            {
                d.HomeworkId, d.ImagePaths, d.SubmissionComments, d.SubmittedAt,
                GradeValue = d.GradeValue ?? d.Score, d.ReviewComments, d.ReviewedAt
            }).ToListAsync(cancellationToken);
        return details.ToDictionary(d => d.HomeworkId, d => (
            d.ImagePaths.FirstOrDefault(path => !string.IsNullOrWhiteSpace(path)),
            new SubmissionSummary(d.ImagePaths.Distinct().Count(), d.SubmissionComments, d.SubmittedAt,
                d.GradeValue, d.ReviewComments, d.ReviewedAt)));
    }

    private async Task<Dictionary<Guid, (string? Thumbnail, int Days)>> GetCheckInSummariesAsync(
        List<Guid> homeworkIds, string studentId, CancellationToken cancellationToken)
    {
        if (homeworkIds.Count == 0) return [];
        var query = _dbContext.HomeworkDailySubmissions.AsNoTracking()
            .Where(s => homeworkIds.Contains(s.HomeworkId));
        if (Guid.TryParse(studentId, out var student)) query = query.Where(s => s.StudentId == student);
        var dayCounts = await query.Where(s => s.Status == SubmissionStatusConstants.Submitted)
            .GroupBy(s => s.HomeworkId)
            .Select(group => new { HomeworkId = group.Key, Days = group.Select(s => s.SubDate).Distinct().Count() })
            .ToDictionaryAsync(row => row.HomeworkId, row => row.Days);
        var firstPages = await query.OrderBy(s => s.SubDate).ThenBy(s => s.SubmittedAt).ThenBy(s => s.CreatedAt)
            .GroupBy(s => s.HomeworkId)
            .Select(group => new { HomeworkId = group.Key, ImagePaths = group.First().ImagePaths })
            .ToListAsync();
        return firstPages.ToDictionary(row => row.HomeworkId, row => (
            row.ImagePaths.FirstOrDefault(path => !string.IsNullOrWhiteSpace(path)),
            dayCounts.GetValueOrDefault(row.HomeworkId)));
    }
}
