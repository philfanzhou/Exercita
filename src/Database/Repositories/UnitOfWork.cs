using System.Threading.Tasks;
using Exercita.Domain.Repositories;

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
        try { return await _dbContext.SaveChangesAsync(); }
        catch (Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException)
        {
            throw new Exercita.Domain.Services.HomeworkValidationException(
                "HOMEWORK_CONFLICT", "Homework changed; reload before trying again");
        }
    }
}
