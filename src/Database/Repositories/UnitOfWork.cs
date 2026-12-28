using Exercita.Domain.Repositories;
using Exercita.Domain.Services;
using Microsoft.EntityFrameworkCore;

namespace Exercita.Database.Repositories;

public class UnitOfWork : IUnitOfWork
{
    private readonly HomeworkDbContext _dbContext;

    public UnitOfWork(HomeworkDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public Task LockDailySubmissionAsync(Guid homeworkId, Guid studentId, DateOnly subDate,
        CancellationToken cancellationToken = default) =>
        _dbContext.LockDailySubmissionAsync(homeworkId, studentId, subDate, cancellationToken);

    public async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new HomeworkValidationException(
                "HOMEWORK_CONFLICT", "Homework changed; reload before trying again");
        }
    }
}
