using Exercita.Domain.Models;

namespace Exercita.Domain.Repositories;

public interface IHomeworkAnnotationRepository
{
    Task<List<HomeworkAnnotationModel>> GetByHomeworkIdAsync(Guid homeworkId, CancellationToken cancellationToken = default);
    Task<HomeworkAnnotationModel?> GetByHomeworkAndSourceAsync(Guid homeworkId, string sourceImagePath,
        CancellationToken cancellationToken = default);
    Task AddAsync(HomeworkAnnotationModel annotation, CancellationToken cancellationToken = default);
    Task<bool> TryUpdateAsync(HomeworkAnnotationModel annotation, Guid expectedEditToken,
        CancellationToken cancellationToken = default);
}
