using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Exercita.Domain.Models;

namespace Exercita.Domain.Repositories;

public interface IHomeworkProcessLogRepository
{
    Task AddAsync(HomeworkProcessLogModel model);
    Task<List<HomeworkProcessLogModel>> GetByHomeworkIdAsync(Guid homeworkId);
    Task RemoveByHomeworkIdAsync(Guid homeworkId);
}
