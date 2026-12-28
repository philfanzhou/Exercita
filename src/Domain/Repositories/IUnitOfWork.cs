namespace Exercita.Domain.Repositories;

public interface IUnitOfWork
{
    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Serializes first submissions for one homework, student and date. The started transaction
    /// commits together with the next <see cref="SaveChangesAsync"/>.
    /// </summary>
    Task LockDailySubmissionAsync(Guid homeworkId, Guid studentId, DateOnly subDate,
        CancellationToken cancellationToken = default);
}
