using Exercita.Domain.Models;

namespace Exercita.Domain.Repositories;

public interface IHomeworkProcessLogRepository
{
    Task AddAsync(HomeworkProcessLogModel model, CancellationToken cancellationToken = default);
    Task<List<HomeworkProcessLogModel>> GetByHomeworkIdAsync(Guid homeworkId, CancellationToken cancellationToken = default);
    Task<bool> ExistsWithActionsAsync(Guid homeworkId, int[] actions, CancellationToken cancellationToken = default);
}
