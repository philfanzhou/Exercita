using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Exercita.Domain.Models;

namespace Exercita.Domain.Repositories;

public interface IHomeworkDailySubmissionRepository
{
    Task<HomeworkDailySubmissionModel?> GetAsync(Guid homeworkId, Guid studentId, DateOnly subDate);
    Task<List<HomeworkDailySubmissionModel>> GetByHomeworkAndStudentAsync(Guid homeworkId, Guid studentId);
    Task<List<HomeworkDailySubmissionModel>> GetByHomeworkAsync(Guid homeworkId);
    Task<List<HomeworkDailySubmissionModel>> GetByHomeworkIdsAndStudentAsync(List<Guid> homeworkIds, Guid studentId);
    /// <summary>
    /// 批量查询多个 homeworkId 的全部每日提交（用于 GetStudentsProgressAsync 聚合全部学生）。
    /// </summary>
    Task<List<HomeworkDailySubmissionModel>> GetByHomeworkIdsAsync(List<Guid> homeworkIds);
    Task AddAsync(HomeworkDailySubmissionModel model);
    Task UpdateAsync(HomeworkDailySubmissionModel model);
}
