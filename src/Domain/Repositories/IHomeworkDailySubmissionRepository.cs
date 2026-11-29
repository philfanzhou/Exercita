using Exercita.Domain.Models;

namespace Exercita.Domain.Repositories;

public interface IHomeworkDailySubmissionRepository
{
    Task<HomeworkDailySubmissionModel?> GetAsync(Guid homeworkId, Guid studentId, DateOnly subDate);
    Task<List<HomeworkDailySubmissionModel>> GetByHomeworkAndStudentAsync(Guid homeworkId, Guid studentId);
    Task<List<HomeworkDailySubmissionModel>> GetByHomeworkAsync(Guid homeworkId);
    Task AddAsync(HomeworkDailySubmissionModel model);
    Task UpdateAsync(HomeworkDailySubmissionModel model);
}
