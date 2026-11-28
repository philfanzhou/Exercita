namespace Exercita.Domain.Repositories;

public interface IUnitOfWork
{
    Task<int> SaveChangesAsync();
}
