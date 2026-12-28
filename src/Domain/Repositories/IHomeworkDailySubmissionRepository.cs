using Exercita.Domain.Models;

namespace Exercita.Domain.Repositories;

public interface IHomeworkDailySubmissionRepository
{
    Task<HomeworkDailySubmissionModel?> GetAsync(Guid homeworkId, Guid studentId, DateOnly subDate,
        CancellationToken cancellationToken = default);
    Task<List<HomeworkDailySubmissionModel>> GetByHomeworkAndStudentAsync(Guid homeworkId, Guid studentId,
        CancellationToken cancellationToken = default);
    Task<List<HomeworkDailySubmissionModel>> GetByHomeworkAsync(Guid homeworkId, CancellationToken cancellationToken = default);
    Task<bool> ExistsForHomeworkAsync(Guid homeworkId, CancellationToken cancellationToken = default);
    Task AddAsync(HomeworkDailySubmissionModel model, CancellationToken cancellationToken = default);
    Task UpdateAsync(HomeworkDailySubmissionModel model, CancellationToken cancellationToken = default);
}
