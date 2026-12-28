using Microsoft.EntityFrameworkCore;
using Exercita.Database.Entities;
using Exercita.Domain.Models;
using Exercita.Domain.Repositories;
using Mapster;

namespace Exercita.Database.Repositories;

public class HomeworkDailySubmissionRepository : IHomeworkDailySubmissionRepository
{
    private readonly HomeworkDbContext _dbContext;

    public HomeworkDailySubmissionRepository(HomeworkDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task<HomeworkDailySubmissionModel?> GetAsync(Guid homeworkId, Guid studentId, DateOnly subDate,
        CancellationToken cancellationToken = default)
    {
        var entity = await _dbContext.HomeworkDailySubmissions
            .FirstOrDefaultAsync(e => e.HomeworkId == homeworkId && e.StudentId == studentId && e.SubDate == subDate,
                cancellationToken);
        return entity?.Adapt<HomeworkDailySubmissionModel>();
    }

    public async Task<List<HomeworkDailySubmissionModel>> GetByHomeworkAndStudentAsync(Guid homeworkId, Guid studentId,
        CancellationToken cancellationToken = default)
    {
        var entities = await _dbContext.HomeworkDailySubmissions.AsNoTracking()
            .Where(e => e.HomeworkId == homeworkId && e.StudentId == studentId)
            .OrderBy(e => e.SubDate)
            .ToListAsync(cancellationToken);
        return entities.Adapt<List<HomeworkDailySubmissionModel>>();
    }

    public async Task<List<HomeworkDailySubmissionModel>> GetByHomeworkAsync(Guid homeworkId,
        CancellationToken cancellationToken = default)
    {
        var entities = await _dbContext.HomeworkDailySubmissions.AsNoTracking()
            .Where(e => e.HomeworkId == homeworkId)
            .OrderBy(e => e.StudentId).ThenBy(e => e.SubDate)
            .ToListAsync(cancellationToken);
        return entities.Adapt<List<HomeworkDailySubmissionModel>>();
    }

    public Task<bool> ExistsForHomeworkAsync(Guid homeworkId, CancellationToken cancellationToken = default) =>
        _dbContext.HomeworkDailySubmissions.AsNoTracking()
            .AnyAsync(e => e.HomeworkId == homeworkId, cancellationToken);

    public async Task AddAsync(HomeworkDailySubmissionModel model, CancellationToken cancellationToken = default)
    {
        var entity = model.Adapt<HomeworkDailySubmissionEntity>();
        await _dbContext.HomeworkDailySubmissions.AddAsync(entity, cancellationToken);
    }

    public async Task UpdateAsync(HomeworkDailySubmissionModel model, CancellationToken cancellationToken = default)
    {
        var entity = await _dbContext.HomeworkDailySubmissions.FindAsync([model.Id], cancellationToken);
        if (entity == null) return;

        entity.ImagePaths = model.ImagePaths;
        entity.Status = model.Status;
        entity.SubmittedAt = model.SubmittedAt;

        _dbContext.HomeworkDailySubmissions.Update(entity);
    }
}
