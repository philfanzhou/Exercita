using Microsoft.EntityFrameworkCore;
using Exercita.Database.Entities;
using Exercita.Domain.Models;
using Exercita.Domain.Repositories;
using Mapster;

namespace Exercita.Database.Repositories;

public class HomeworkProcessLogRepository : IHomeworkProcessLogRepository
{
    private readonly HomeworkDbContext _dbContext;

    public HomeworkProcessLogRepository(HomeworkDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task AddAsync(HomeworkProcessLogModel model, CancellationToken cancellationToken = default)
    {
        var entity = model.Adapt<HomeworkProcessLogEntity>();
        await _dbContext.HomeworkProcessLogs.AddAsync(entity, cancellationToken);
    }

    public async Task<List<HomeworkProcessLogModel>> GetByHomeworkIdAsync(Guid homeworkId,
        CancellationToken cancellationToken = default)
    {
        var entities = await _dbContext.HomeworkProcessLogs.AsNoTracking()
            .Where(l => l.HomeworkId == homeworkId)
            .OrderByDescending(l => l.CreatedAt)
            .ToListAsync(cancellationToken);
        return entities.Adapt<List<HomeworkProcessLogModel>>();
    }

    public Task<bool> ExistsWithActionsAsync(Guid homeworkId, int[] actions,
        CancellationToken cancellationToken = default) =>
        _dbContext.HomeworkProcessLogs.AsNoTracking()
            .AnyAsync(l => l.HomeworkId == homeworkId && actions.Contains(l.Action), cancellationToken);

}
