using Exercita.Domain.Models;

namespace Exercita.Domain.Repositories;

public interface IHomeworkAnnotationRepository
{
    Task<List<HomeworkAnnotationModel>> GetByHomeworkIdAsync(Guid homeworkId);
    Task<HomeworkAnnotationModel?> GetByHomeworkAndSourceAsync(Guid homeworkId, string sourceImagePath);
    Task AddAsync(HomeworkAnnotationModel annotation);
    Task<bool> TryUpdateAsync(HomeworkAnnotationModel annotation, Guid expectedEditToken);
}
