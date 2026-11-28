using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Exercita.Database;

public partial class HomeworkDbContext
{
    private IDbContextTransaction? _assignmentTransaction;

    // Serialize reference writes and physical cleanup across requests and worker instances.
    // The transaction is committed only by the shared unit-of-work save, never by a repository.
    internal async Task LockAssignmentAsync(Guid id, CancellationToken ct = default)
    {
        if (!Database.IsNpgsql()) return;
        _assignmentTransaction ??= await Database.BeginTransactionAsync(ct);
        await Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({id.ToString("D")}, 0))", ct);
    }

    public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        var transaction = _assignmentTransaction;
        try
        {
            var count = await base.SaveChangesAsync(cancellationToken);
            if (transaction != null) await transaction.CommitAsync(cancellationToken);
            return count;
        }
        catch
        {
            if (transaction != null) await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
        finally
        {
            if (transaction != null)
            {
                await transaction.DisposeAsync();
                _assignmentTransaction = null;
            }
        }
    }
}
