using System.Threading.Tasks;

namespace Exercita.Domain.Repositories;

public interface IUnitOfWork
{
    Task<int> SaveChangesAsync();
}
