using Mapster;
using Microsoft.EntityFrameworkCore;
using Exercita.Database.Entities;
using Exercita.Domain.Models;
using Exercita.Domain.Repositories;

namespace Exercita.Database.Repositories;

public class HomeworkAnnotationRepository : IHomeworkAnnotationRepository
{
    private readonly HomeworkDbContext _dbContext;
    public HomeworkAnnotationRepository(HomeworkDbContext dbContext) => _dbContext = dbContext;

    public async Task<List<HomeworkAnnotationModel>> GetByHomeworkIdAsync(Guid homeworkId,
        CancellationToken cancellationToken = default)
        => (await _dbContext.HomeworkAnnotations.AsNoTracking()
            .Where(x => x.HomeworkId == homeworkId).ToListAsync(cancellationToken))
            .Adapt<List<HomeworkAnnotationModel>>();

    public async Task<HomeworkAnnotationModel?> GetByHomeworkAndSourceAsync(Guid homeworkId, string sourceImagePath,
        CancellationToken cancellationToken = default)
        => (await _dbContext.HomeworkAnnotations.AsNoTracking()
            .SingleOrDefaultAsync(x => x.HomeworkId == homeworkId && x.SourceImagePath == sourceImagePath,
                cancellationToken))
            ?.Adapt<HomeworkAnnotationModel>();

    public Task AddAsync(HomeworkAnnotationModel annotation, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _dbContext.HomeworkAnnotations.Add(annotation.Adapt<HomeworkAnnotationEntity>());
        return Task.CompletedTask;
    }

    public async Task<bool> TryUpdateAsync(HomeworkAnnotationModel annotation, Guid expectedEditToken,
        CancellationToken cancellationToken = default)
        => await _dbContext.HomeworkAnnotations
            .Where(entity => entity.Id == annotation.Id && entity.EditToken == expectedEditToken)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(entity => entity.DocumentJson, annotation.DocumentJson)
                .SetProperty(entity => entity.EditToken, annotation.EditToken)
                .SetProperty(entity => entity.UpdatedBy, annotation.UpdatedBy)
                .SetProperty(entity => entity.UpdatedAt, annotation.UpdatedAt), cancellationToken) == 1;
}
