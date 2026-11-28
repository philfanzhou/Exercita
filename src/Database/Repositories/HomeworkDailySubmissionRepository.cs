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

public class HomeworkDailySubmissionRepository : IHomeworkDailySubmissionRepository
{
    private readonly HomeworkDbContext _dbContext;

    public HomeworkDailySubmissionRepository(HomeworkDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task<HomeworkDailySubmissionModel?> GetAsync(Guid homeworkId, Guid studentId, DateOnly subDate)
    {
        var entity = await _dbContext.HomeworkDailySubmissions
            .FirstOrDefaultAsync(e => e.HomeworkId == homeworkId && e.StudentId == studentId && e.SubDate == subDate);
        return entity?.Adapt<HomeworkDailySubmissionModel>();
    }

    public async Task<List<HomeworkDailySubmissionModel>> GetByHomeworkAndStudentAsync(Guid homeworkId, Guid studentId)
    {
        var entities = await _dbContext.HomeworkDailySubmissions
            .Where(e => e.HomeworkId == homeworkId && e.StudentId == studentId)
            .OrderBy(e => e.SubDate)
            .ToListAsync();
        return entities.Adapt<List<HomeworkDailySubmissionModel>>();
    }

    public async Task<List<HomeworkDailySubmissionModel>> GetByHomeworkAsync(Guid homeworkId)
    {
        var entities = await _dbContext.HomeworkDailySubmissions
            .Where(e => e.HomeworkId == homeworkId)
            .OrderBy(e => e.StudentId).ThenBy(e => e.SubDate)
            .ToListAsync();
        return entities.Adapt<List<HomeworkDailySubmissionModel>>();
    }

    public async Task<List<HomeworkDailySubmissionModel>> GetByHomeworkIdsAndStudentAsync(List<Guid> homeworkIds, Guid studentId)
    {
        var entities = await _dbContext.HomeworkDailySubmissions
            .Where(e => homeworkIds.Contains(e.HomeworkId) && e.StudentId == studentId)
            .OrderBy(e => e.SubDate)
            .ToListAsync();
        return entities.Adapt<List<HomeworkDailySubmissionModel>>();
    }

    public async Task<List<HomeworkDailySubmissionModel>> GetByHomeworkIdsAsync(List<Guid> homeworkIds)
    {
        if (homeworkIds.Count == 0) return new List<HomeworkDailySubmissionModel>();

        var entities = await _dbContext.HomeworkDailySubmissions
            .Where(e => homeworkIds.Contains(e.HomeworkId))
            .OrderBy(e => e.StudentId).ThenBy(e => e.SubDate)
            .ToListAsync();
        return entities.Adapt<List<HomeworkDailySubmissionModel>>();
    }

    public async Task AddAsync(HomeworkDailySubmissionModel model)
    {
        var entity = model.Adapt<HomeworkDailySubmissionEntity>();
        await _dbContext.HomeworkDailySubmissions.AddAsync(entity);
    }

    public async Task UpdateAsync(HomeworkDailySubmissionModel model)
    {
        var entity = await _dbContext.HomeworkDailySubmissions.FindAsync(model.Id);
        if (entity == null) return;

        entity.ImagePaths = model.ImagePaths;
        entity.Status = model.Status;
        entity.SubmittedAt = model.SubmittedAt;

        _dbContext.HomeworkDailySubmissions.Update(entity);
    }
}
