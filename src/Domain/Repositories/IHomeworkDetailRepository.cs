using Exercita.Domain.Models;

namespace Exercita.Domain.Repositories;

public interface IHomeworkDetailRepository
{
    Task AddAsync(HomeworkDetailModel model, CancellationToken cancellationToken = default);
    /// <summary>Tracked read for read-modify-write flows.</summary>
    Task<HomeworkDetailModel?> GetByHomeworkIdAsync(Guid homeworkId, CancellationToken cancellationToken = default);
    /// <summary>Untracked read for read-only flows.</summary>
    Task<HomeworkDetailModel?> GetByHomeworkIdNoTrackingAsync(Guid homeworkId, CancellationToken cancellationToken = default);
    Task<bool> UpdateAsync(HomeworkDetailModel model, CancellationToken cancellationToken = default);
}
