using System;
using System.Threading.Tasks;
using Exercita.Domain.Models;

namespace Exercita.Domain.Repositories;

public interface IHomeworkDetailRepository
{
    Task AddAsync(HomeworkDetailModel model);
    Task<HomeworkDetailModel?> GetByHomeworkIdAsync(Guid homeworkId);
    Task<bool> UpdateAsync(HomeworkDetailModel model);
    Task<bool> DeleteByHomeworkIdAsync(Guid homeworkId);
}
