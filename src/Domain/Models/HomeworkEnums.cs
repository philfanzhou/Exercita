namespace Exercita.Domain.Models;

/// <summary>
/// Homework status values stored in homework.status column (int).
/// </summary>
public enum HomeworkStatus
{
    Unspecified = 0,
    Pending = 1,
    Submitted = 2,
    Reviewed = 3,
}

/// <summary>
/// Process log action values stored in homework_process_log.action column (int).
/// </summary>
public enum ProcessAction
{
    Unspecified = 0,
    Created = 1,
    Submitted = 2,
    Reviewed = 3,
}
