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

public class HomeworkDetailRepository : IHomeworkDetailRepository
{
    private readonly HomeworkDbContext _dbContext;

    public HomeworkDetailRepository(HomeworkDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task AddAsync(HomeworkDetailModel model)
    {
        var entity = model.Adapt<HomeworkDetailEntity>();
        await _dbContext.HomeworkDetails.AddAsync(entity);
    }

    public async Task<HomeworkDetailModel?> GetByHomeworkIdAsync(Guid homeworkId)
    {
        var entity = await _dbContext.HomeworkDetails
            .FirstOrDefaultAsync(d => d.HomeworkId == homeworkId);
        return entity?.Adapt<HomeworkDetailModel>();
    }

    public async Task<bool> UpdateAsync(HomeworkDetailModel model)
    {
        var entity = await _dbContext.HomeworkDetails.FindAsync(model.Id);
        if (entity == null) return false;

        entity.ImagePaths = model.ImagePaths;
        entity.Comments = model.Comments;
        entity.AssignmentInstructions = model.AssignmentInstructions;
        entity.SubmissionComments = model.SubmissionComments;
        entity.SubmittedAt = model.SubmittedAt;
        entity.Score = model.Score;
        entity.GradeValue = model.GradeValue;
        entity.ReviewComments = model.ReviewComments;
        entity.ReviewedBy = model.ReviewedBy;
        entity.ReviewedAt = model.ReviewedAt;
        _dbContext.HomeworkDetails.Update(entity);
        return true;
    }

    public async Task<bool> DeleteByHomeworkIdAsync(Guid homeworkId)
    {
        var entity = await _dbContext.HomeworkDetails
            .FirstOrDefaultAsync(d => d.HomeworkId == homeworkId);
        if (entity == null) return false;

        _dbContext.HomeworkDetails.Remove(entity);
        return true;
    }
}
