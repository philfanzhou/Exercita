using Exercita.Domain.Models;

namespace Exercita.Domain.Repositories;

public interface IHomeworkAttachmentRepository
{
    Task<List<HomeworkAttachmentModel>> GetAsync(Guid homeworkId, CancellationToken cancellationToken = default);
    Task RegisterUploadsAsync(Guid homeworkId, string studentId, List<string> paths,
        CancellationToken cancellationToken = default);
    Task ReplaceAsync(HomeworkModel homework, List<HomeworkAttachmentModel> attachments,
        CancellationToken cancellationToken = default);
}
