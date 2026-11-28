using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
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

    public async Task AddAsync(HomeworkProcessLogModel model)
    {
        var entity = model.Adapt<HomeworkProcessLogEntity>();
        await _dbContext.HomeworkProcessLogs.AddAsync(entity);
    }

    public async Task<List<HomeworkProcessLogModel>> GetByHomeworkIdAsync(Guid homeworkId)
    {
        var entities = await _dbContext.HomeworkProcessLogs
            .Where(l => l.HomeworkId == homeworkId)
            .OrderByDescending(l => l.CreatedAt)
            .ToListAsync();
        return entities.Adapt<List<HomeworkProcessLogModel>>();
    }

    public async Task RemoveByHomeworkIdAsync(Guid homeworkId)
    {
        var entities = await _dbContext.HomeworkProcessLogs
            .Where(l => l.HomeworkId == homeworkId)
            .ToListAsync();
        _dbContext.HomeworkProcessLogs.RemoveRange(entities);
    }
}
