using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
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

    public async Task AddAsync(HomeworkModel model)
    {
        var entity = model.Adapt<HomeworkEntity>();
        await _dbContext.Homeworks.AddAsync(entity);
    }

    public async Task<HomeworkModel?> GetByIdAsync(Guid id)
    {
        var entity = await _dbContext.Homeworks.FindAsync(id);
        return entity?.DeletedAt == null ? entity?.Adapt<HomeworkModel>() : null;
    }

    public async Task<bool> UpdateAsync(HomeworkModel model)
    {
        var entity = await _dbContext.Homeworks.FindAsync(model.Id);
        if (entity == null) return false;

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

    public void Remove(HomeworkModel model)
    {
        var tracked = _dbContext.Homeworks.Local.FirstOrDefault(e => e.Id == model.Id);
        if (tracked != null)
        {
            _dbContext.Homeworks.Remove(tracked);
        }
        else
        {
            var entity = model.Adapt<HomeworkEntity>();
            _dbContext.Homeworks.Remove(entity);
        }
    }

    public async Task<(List<HomeworkModel> Items, int TotalCount, Dictionary<int, int> StatusCounts)> GetListAsync(
        string studentId, int subject, int status, int page, int size, HomeworkDateRange range)
    {
        var from = range.From.ToUniversalTime();
        var before = range.Before.ToUniversalTime();
        var query = _dbContext.Homeworks.AsNoTracking().Where(h => h.StudentId == studentId &&
            (h.AssignedAt ?? h.CreatedAt) >= from && (h.AssignedAt ?? h.CreatedAt) < before
            && h.HomeworkType != HomeworkTypeConstants.VocabularyPlan);

        if (subject > 0) query = query.Where(h => h.Subject == subject);
        var statusCounts = await query.GroupBy(h => h.Status)
            .Select(group => new { Status = group.Key, Count = group.Count() })
            .ToDictionaryAsync(group => group.Status, group => group.Count);
        var allCount = statusCounts.Values.Sum();
        statusCounts[0] = allCount;
        if (status > 0) query = query.Where(h => h.Status == status);

        var totalCount = status > 0 ? statusCounts.GetValueOrDefault(status) : allCount;
        var items = await query
            .OrderByDescending(h => h.AssignedAt ?? h.CreatedAt)
            .ThenByDescending(h => h.Id)
            .Skip((page - 1) * size)
            .Take(size)
            .ToListAsync();

        return (items.Adapt<List<HomeworkModel>>(), totalCount, statusCounts);
    }

    /// <summary>
    /// Finds all Homework rows belonging to the same PeriodicCheckIn batch.
    /// New rows use BatchId. Legacy rows use the complete
    /// (teacher_id, title, subject, start_date, period_days) signature.
    /// </summary>
    public async Task<List<HomeworkModel>> GetSiblingsByBatchAsync(HomeworkModel homework)
    {
        // New path: stable batch id groups all student rows created by one request.
        if (homework.BatchId.HasValue)
        {
            var entities = await _dbContext.Homeworks
                .Where(h => h.BatchId == homework.BatchId.Value
                         && h.HomeworkType == HomeworkTypeConstants.PeriodicCheckIn)
                .OrderBy(h => h.StudentId)
                .ToListAsync();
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

        var legacyEntities = await _dbContext.Homeworks
            .Where(h => h.TeacherId == teacherId
                     && h.Title == title
                     && h.Subject == subject
                     && h.StartDate == startDate
                     && h.PeriodDays == periodDays
                     && h.BatchId == null
                     && h.HomeworkType == HomeworkTypeConstants.PeriodicCheckIn)
            .OrderBy(h => h.StudentId)
            .ToListAsync();

        return legacyEntities.Adapt<List<HomeworkModel>>();
    }

    /// <summary>
    /// Lists PeriodicCheckIn batches for a teacher.
    /// A batch represents one assignment request rather than one student row.
    /// New rows group by BatchId; legacy rows use the complete task signature.
    /// Results support subject filtering and stable pagination.
    /// </summary>
    public async Task<(List<PeriodicBatchSummaryModel> Items, int TotalCount)> GetPeriodicBatchesByTeacherAsync(
        Guid teacherId, int subject, int page, int size)
    {
        var query = _dbContext.Homeworks
            .Where(h => h.TeacherId == teacherId
                     && h.HomeworkType == HomeworkTypeConstants.PeriodicCheckIn);

        if (subject > 0) query = query.Where(h => h.Subject == subject);

        // Materialize matching rows, then aggregate by batch key in memory.
        // Grouping in the database would require raw SQL; the per-teacher row count is small
        // (one row per student per task), so in-memory aggregation is acceptable and keeps the
        // query provider portable.
        var rows = await query
            .OrderByDescending(h => h.StartDate)
            .ThenByDescending(h => h.AssignedAt ?? h.CreatedAt)
            .ThenBy(h => h.Id)
            .ToListAsync();

        // Group key: BatchId when present; otherwise a synthetic key from the full task signature
        // (title, subject, startDate, periodDays). Subject is part of the key so legacy rows that
        // share title/dates but differ in subject are not merged into a single batch.
        var groups = rows
            .Select(h => new
            {
                h.Id,
                h.Title,
                h.Subject,
                h.StartDate,
                h.PeriodDays,
                h.CreatedAt,
                h.AssignedAt,
                h.StudentId,
                Key = h.BatchId.HasValue
                    ? ((Guid?)h.BatchId.Value, (string?)null, (int?)null, (DateOnly?)null, (int?)null)
                    : ((Guid?)null, h.Title, (int?)h.Subject, (DateOnly?)h.StartDate, (int?)h.PeriodDays),
            })
            .GroupBy(h => h.Key)
            .Select(g =>
            {
                var first = g.OrderBy(h => h.Id).First();
                return new PeriodicBatchSummaryModel
                {
                    BatchId = g.Key.Item1, // BatchId or null for legacy groups
                    RepresentativeHomeworkId = first.Id,
                    Title = first.Title ?? string.Empty,
                    Subject = first.Subject,
                    StartDate = first.StartDate ?? DateOnly.MinValue,
                    PeriodDays = first.PeriodDays ?? 0,
                    CreatedAt = g.Max(h => h.CreatedAt),
                    AssignedAt = g.Max(h => h.AssignedAt ?? h.CreatedAt),
                    StudentCount = g
                        .Select(h => h.StudentId)
                        .Where(studentId => !string.IsNullOrWhiteSpace(studentId))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Count(),
                    HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
                };
            })
            .OrderByDescending(b => b.StartDate)
            .ThenByDescending(b => b.AssignedAt ?? b.CreatedAt)
            .ThenBy(b => b.RepresentativeHomeworkId)
            .ToList();

        var totalCount = groups.Count;
        var items = groups
            .Skip((page - 1) * size)
            .Take(size)
            .ToList();

        return (items, totalCount);
    }

    public async Task<(List<TeacherTaskSummaryModel> Items, int TotalCount, Dictionary<int, int> StatusCounts)> GetStudentTasksAsync(
        string studentId, int subject, int status, string? homeworkType, int page, int size)
    {
        var query = _dbContext.Homeworks.Where(h => h.StudentId == studentId && h.HomeworkType != HomeworkTypeConstants.VocabularyPlan);
        if (subject > 0) query = query.Where(h => h.Subject == subject);
        if (!string.IsNullOrWhiteSpace(homeworkType))
            query = query.Where(h => h.HomeworkType == homeworkType);

        var allRows = await query.AsNoTracking().ToListAsync();
        // Counts mirror a status-filtered total for the same subject/homeworkType: only Normal
        // rows carry a status, and the status filter below never matches PeriodicCheckIn batches.
        var statusCounts = allRows
            .Where(h => h.HomeworkType == HomeworkTypeConstants.Normal)
            .GroupBy(h => h.Status)
            .ToDictionary(group => group.Key, group => group.Count());
        var rows = allRows;
        if (status > 0)
            rows = rows.Where(h => h.HomeworkType == HomeworkTypeConstants.Normal && h.Status == status).ToList();

        var homeworkIds = rows.Select(h => h.Id).ToList();
        var normalThumbnailByHomework = (await _dbContext.HomeworkDetails
                .AsNoTracking()
                .Where(detail => homeworkIds.Contains(detail.HomeworkId))
                .Select(detail => new { detail.HomeworkId, detail.ImagePaths })
                .ToListAsync())
            .Select(detail => new
            {
                detail.HomeworkId,
                ThumbnailImagePath = detail.ImagePaths.FirstOrDefault(path => !string.IsNullOrWhiteSpace(path)),
            })
            .Where(detail => detail.ThumbnailImagePath != null)
            .ToDictionary(detail => detail.HomeworkId, detail => detail.ThumbnailImagePath!);

        var periodicThumbnailByHomework = (await _dbContext.HomeworkDailySubmissions
                .AsNoTracking()
                .Where(submission => homeworkIds.Contains(submission.HomeworkId))
                .OrderBy(submission => submission.SubDate)
                .ThenBy(submission => submission.SubmittedAt)
                .ThenBy(submission => submission.CreatedAt)
                .Select(submission => new
                {
                    submission.HomeworkId,
                    submission.ImagePaths,
                })
                .ToListAsync())
            .GroupBy(submission => submission.HomeworkId)
            .Select(group => new
            {
                HomeworkId = group.Key,
                ThumbnailImagePath = group
                    .SelectMany(submission => submission.ImagePaths)
                    .FirstOrDefault(path => !string.IsNullOrWhiteSpace(path)),
            })
            .Where(submission => submission.ThumbnailImagePath != null)
            .ToDictionary(submission => submission.HomeworkId, submission => submission.ThumbnailImagePath!);

        var summaries = new List<TeacherTaskSummaryModel>();
        summaries.AddRange(rows
            .Where(h => h.HomeworkType == HomeworkTypeConstants.Normal)
            .Select(h => new TeacherTaskSummaryModel
            {
                Id = h.Id,
                StudentId = h.StudentId,
                TeacherId = h.TeacherId,
                Subject = h.Subject,
                Title = h.Title ?? string.Empty,
                Status = h.Status,
                StudentCount = 1,
                Deadline = h.Deadline,
                CreatedAt = h.CreatedAt,
                AssignedAt = h.AssignedAt ?? h.CreatedAt,
                HomeworkType = HomeworkTypeConstants.Normal,
                ThumbnailImagePath = normalThumbnailByHomework.GetValueOrDefault(h.Id),
            }));

        var periodicGroups = rows
            .Where(h => h.HomeworkType == HomeworkTypeConstants.PeriodicCheckIn)
            .GroupBy(h => h.BatchId.HasValue
                ? $"batch:{h.BatchId.Value:N}"
                : $"legacy:{h.TeacherId}|{h.Title}|{h.Subject}|{h.StartDate}|{h.PeriodDays}");

        foreach (var group in periodicGroups)
        {
            var first = group.OrderBy(h => h.Id).First();
            summaries.Add(new TeacherTaskSummaryModel
            {
                Id = first.Id,
                BatchId = first.BatchId,
                StudentId = first.StudentId,
                TeacherId = first.TeacherId,
                Subject = first.Subject,
                Title = first.Title ?? string.Empty,
                Status = null,
                StartDate = first.StartDate,
                PeriodDays = first.PeriodDays,
                StudentCount = group.Select(h => h.StudentId).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                CreatedAt = group.Max(h => h.CreatedAt),
                AssignedAt = group.Max(h => h.AssignedAt ?? h.CreatedAt),
                HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
                ThumbnailImagePath = group
                    .Select(h => periodicThumbnailByHomework.GetValueOrDefault(h.Id))
                    .FirstOrDefault(path => !string.IsNullOrWhiteSpace(path)),
            });
        }

        var ordered = summaries
            .OrderByDescending(item => item.AssignedAt ?? item.CreatedAt)
            .ThenBy(item => item.Id)
            .ToList();
        var totalCount = ordered.Count;
        return (ordered.Skip((page - 1) * size).Take(size).ToList(), totalCount, statusCounts);
    }

    public async Task<(List<string> Paths, bool HasMore)> GetImageReferencesAsync(int page, int size)
    {
        var details = await _dbContext.HomeworkDetails
            .AsNoTracking()
            .OrderBy(detail => detail.Id)
            .Skip((page - 1) * size)
            .Take(size + 1)
            .Select(detail => detail.ImagePaths)
            .ToListAsync();
        var hasMore = details.Count > size;
        var pageDetails = details.Take(size).ToList();
        var paths = pageDetails.SelectMany(imagePaths => imagePaths)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return (paths, hasMore);
    }


}
