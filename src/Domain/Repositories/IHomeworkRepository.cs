using Exercita.Domain.Models;

namespace Exercita.Domain.Repositories;

public interface IHomeworkRepository
{
    Task AddAsync(HomeworkModel entity);
    Task<HomeworkModel?> GetByIdAsync(Guid id);
    Task<bool> UpdateAsync(HomeworkModel model);
    Task<(List<HomeworkModel> Items, int TotalCount, Dictionary<int, int> StatusCounts)> GetListAsync(
        string studentId, int subject, int status, int page, int size, HomeworkDateRange range);

    /// <summary>
    /// Finds every Homework row in the same PeriodicCheckIn batch.
    /// BatchId is preferred; legacy rows use
    /// (teacher_id, title, subject, start_date, period_days).
    /// </summary>
    Task<List<HomeworkModel>> GetSiblingsByBatchAsync(HomeworkModel homework);

    /// <summary>
    /// Lists one student's task summaries. PeriodicCheckIn rows collapse into one batch summary.
    /// StatusCounts groups the Normal rows by status before the status filter, so each entry
    /// equals the total a status-filtered query of the same subject/homeworkType would return;
    /// PeriodicCheckIn batches never match a status filter and are not counted.
    /// </summary>
    Task<(List<TeacherTaskSummaryModel> Items, int TotalCount, Dictionary<int, int> StatusCounts)> GetStudentTasksAsync(
        string studentId, int subject, int status, string? homeworkType, int page, int size);
}
