using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Exercita.Database;

public partial class HomeworkDbContext
{
    private IDbContextTransaction? _assignmentTransaction;

    // Serialize reference writes and physical cleanup across requests and worker instances.
    // The transaction is committed only by the shared unit-of-work save, never by a repository.
    public async Task LockAssignmentAsync(Guid id, CancellationToken ct = default)
    {
        if (!Database.IsNpgsql()) return;
        _assignmentTransaction ??= await Database.BeginTransactionAsync(ct);
        await Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({id.ToString("D")}, 0))", ct);
    }

    // Serialize the first daily check-in for one day so a double submit takes the overwrite path.
    public async Task LockDailySubmissionAsync(Guid homeworkId, Guid studentId, DateOnly subDate,
        CancellationToken ct = default)
    {
        if (!Database.IsNpgsql()) return;
        _assignmentTransaction ??= await Database.BeginTransactionAsync(ct);
        // The same photo must not enter two dates in concurrent submissions.
        var key = $"daily:{homeworkId:D}:{studentId:D}";
        await Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", ct);
    }

    // Releases a pending assignment transaction when a caller aborts before SaveChanges.
    public async Task RollbackAssignmentTransactionAsync()
    {
        var transaction = _assignmentTransaction;
        _assignmentTransaction = null;
        if (transaction == null) return;
        try { await transaction.RollbackAsync(CancellationToken.None); }
        finally { await transaction.DisposeAsync(); }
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
