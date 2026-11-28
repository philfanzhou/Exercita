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

    public async Task<int> SaveChangesAsync()
    {
        try
        {
            return await _dbContext.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new HomeworkValidationException(
                "HOMEWORK_CONFLICT", "Homework changed; reload before trying again");
        }
    }
}
