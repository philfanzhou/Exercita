using Exercita.Domain.Models;

namespace Exercita.Domain.Repositories;

public interface IHomeworkDetailRepository
{
    Task AddAsync(HomeworkDetailModel model, CancellationToken cancellationToken = default);
    Task<HomeworkDetailModel?> GetByHomeworkIdAsync(Guid homeworkId, CancellationToken cancellationToken = default);
    Task<bool> UpdateAsync(HomeworkDetailModel model, CancellationToken cancellationToken = default);
}
