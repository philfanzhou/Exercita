using FluentAssertions;
using Mapster;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using Exercita.Database;
using Exercita.Database.Entities;
using Exercita.Database.Repositories;
using Exercita.Domain.Models;
using Exercita.Domain.Repositories;
using Exercita.Domain.Services;

namespace Exercita.Service.Tests;

/// <summary>
/// Batch-grouping tests against the real HomeworkRepository with EF Core InMemory.
/// Covers subject separation for legacy rows, distinct new BatchIds, student counts,
/// and consistent legacy grouping across list, sibling, and progress queries.
/// </summary>
public class HomeworkRepositoryBatchTests : IDisposable
{
    private readonly HomeworkDbContext _dbContext;
    private readonly HomeworkRepository _repository;

    public HomeworkRepositoryBatchTests()
    {
        var options = new DbContextOptionsBuilder<HomeworkDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        _dbContext = new HomeworkDbContext(options);
        _repository = new HomeworkRepository(_dbContext);
    }

    public void Dispose()
    {
        _dbContext.Database.EnsureDeleted();
        _dbContext.Dispose();
    }

    private static HomeworkEntity MakeEntity(
        Guid teacherId, string? title, int subject, DateOnly? startDate, int? periodDays,
        Guid? batchId, string studentId)
    {
        return new HomeworkEntity
        {
            Id = Guid.NewGuid(),
            StudentId = studentId,
            Subject = subject,
            Title = title,
            Status = 1, // Pending
            HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
            PeriodDays = periodDays,
            StartDate = startDate,
            TeacherId = teacherId,
            BatchId = batchId,
            CreatedAt = DateTimeOffset.UtcNow,
        };
    }

    // Legacy sibling lookup includes subject in the grouping key.

    [Fact]
    public async Task GetSiblings_LegacyRowsDifferentSubject_DoNotMerge()
    {
        var teacherId = Guid.NewGuid();
        var startDate = new DateOnly(2026, 7, 15);
        const int periodDays = 10;
        const string title = "10天单词挑战";

        var englishRow = MakeEntity(teacherId, title, subject: 1, startDate, periodDays, batchId: null, studentId: "s-english");
        var mathRow = MakeEntity(teacherId, title, subject: 2, startDate, periodDays, batchId: null, studentId: "s-math");
        _dbContext.Homeworks.AddRange(englishRow, mathRow);
        await _dbContext.SaveChangesAsync();

        // The subject 1 group must not include the subject 2 row.
        var englishModel = englishRow.Adapt<HomeworkModel>();
        var siblings = await _repository.GetSiblingsByBatchAsync(englishModel);

        siblings.Should().HaveCount(1, "legacy siblings must not merge rows with different subjects");
        siblings[0].StudentId.Should().Be("s-english");
    }

    [Fact]
    public async Task LegacyBatch_NullTitleAndNullableConfiguration_FindsAllSiblings()
    {
        await AssertLegacyBatchSiblingsAsync(title: null, startDate: null, periodDays: null);
    }

    [Fact]
    public async Task LegacyBatch_EmptyTitle_FindsAllSiblings()
    {
        await AssertLegacyBatchSiblingsAsync(
            title: string.Empty,
            startDate: new DateOnly(2026, 7, 15),
            periodDays: 10);
    }

    private async Task AssertLegacyBatchSiblingsAsync(
        string? title,
        DateOnly? startDate,
        int? periodDays)
    {
        var teacherId = Guid.NewGuid();
        var rows = Enumerable.Range(0, 3)
            .Select(_ => MakeEntity(
                teacherId,
                title,
                subject: 1,
                startDate,
                periodDays,
                batchId: null,
                studentId: Guid.NewGuid().ToString()))
            .ToList();
        _dbContext.Homeworks.AddRange(rows);
        await _dbContext.SaveChangesAsync();

        var representative = rows[0].Adapt<HomeworkModel>();
        var siblings = await _repository.GetSiblingsByBatchAsync(representative);

        siblings.Should().HaveCount(3);
    }

    [Fact]
    public async Task GetStudentTasks_SameStudentDifferentTeachers_ReturnsBothAndExcludesOtherStudents()
    {
        var studentId = Guid.NewGuid().ToString();
        var otherStudentId = Guid.NewGuid().ToString();
        var teacherA = Guid.NewGuid();
        var teacherB = Guid.NewGuid();
        var normal = new HomeworkEntity
        {
            Id = Guid.NewGuid(),
            StudentId = studentId,
            TeacherId = teacherA,
            Subject = 1,
            Title = "Teacher A normal task",
            Status = (int)HomeworkStatus.Pending,
            HomeworkType = HomeworkTypeConstants.Normal,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
        };
        var periodic = MakeEntity(
            teacherB,
            "Teacher B check-in",
            subject: 2,
            startDate: new DateOnly(2026, 8, 10),
            periodDays: 7,
            batchId: Guid.NewGuid(),
            studentId: studentId);
        var unrelated = MakeEntity(
            teacherA,
            "Other student's task",
            subject: 1,
            startDate: new DateOnly(2026, 8, 10),
            periodDays: 7,
            batchId: Guid.NewGuid(),
            studentId: otherStudentId);
        _dbContext.Homeworks.AddRange(normal, periodic, unrelated);
        await _dbContext.SaveChangesAsync();

        var (items, totalCount, statusCounts) = await _repository.GetStudentTasksAsync(
            studentId, subject: 0, status: 0, homeworkType: null, page: 1, size: 20);

        totalCount.Should().Be(2);
        items.Should().HaveCount(2);
        items.Select(item => item.TeacherId).Should().BeEquivalentTo(new Guid?[] { teacherA, teacherB });
        items.Should().OnlyContain(item => item.StudentId == studentId);
        items.Should().OnlyContain(item => item.ThumbnailImagePath == null);
    }

    [Fact]
    public async Task GetStudentTasks_StatusCountsCountNormalRowsAndIgnoreTheStatusFilter()
    {
        var studentId = Guid.NewGuid().ToString();
        var teacherId = Guid.NewGuid();
        HomeworkEntity Normal(int status) => new()
        {
            Id = Guid.NewGuid(),
            StudentId = studentId,
            TeacherId = teacherId,
            Subject = 3,
            Title = "Normal homework",
            Status = status,
            HomeworkType = HomeworkTypeConstants.Normal,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        // Two submitted, one reviewed and one pending Normal row, plus one PeriodicCheckIn batch
        // whose rows also carry Status = Pending but must never enter the status counts.
        var submittedA = Normal((int)HomeworkStatus.Submitted);
        var submittedB = Normal((int)HomeworkStatus.Submitted);
        var reviewed = Normal((int)HomeworkStatus.Reviewed);
        var pending = Normal((int)HomeworkStatus.Pending);
        var periodic = MakeEntity(
            teacherId, "Periodic homework", subject: 3,
            new DateOnly(2026, 8, 10), 7, Guid.NewGuid(), studentId);
        _dbContext.Homeworks.AddRange(submittedA, submittedB, reviewed, pending, periodic);
        await _dbContext.SaveChangesAsync();

        var (items, totalCount, statusCounts) = await _repository.GetStudentTasksAsync(
            studentId, subject: 0, status: 0, homeworkType: null, page: 1, size: 20);

        totalCount.Should().Be(5);
        items.Should().HaveCount(5);
        statusCounts.Should().BeEquivalentTo(new Dictionary<int, int>
        {
            [(int)HomeworkStatus.Pending] = 1,
            [(int)HomeworkStatus.Submitted] = 2,
            [(int)HomeworkStatus.Reviewed] = 1,
        }, "PeriodicCheckIn batches carry a status value but never match a status filter");

        var (filtered, filteredTotal, filteredCounts) = await _repository.GetStudentTasksAsync(
            studentId, subject: 0, status: (int)HomeworkStatus.Submitted, homeworkType: null, page: 1, size: 20);

        filteredTotal.Should().Be(2);
        filtered.Should().OnlyContain(item => item.Id == submittedA.Id || item.Id == submittedB.Id);
        filteredCounts.Should().BeEquivalentTo(statusCounts,
            "counts describe the whole query, not the status-filtered page");
    }

    [Fact]
    public async Task GetStudentTasks_WithUploadedImages_ReturnsFirstThumbnailForEachTaskType()
    {
        var studentGuid = Guid.NewGuid();
        var studentId = studentGuid.ToString();
        var teacherId = Guid.NewGuid();
        var normal = new HomeworkEntity
        {
            Id = Guid.NewGuid(),
            StudentId = studentId,
            TeacherId = teacherId,
            Subject = 3,
            Title = "Normal homework",
            Status = (int)HomeworkStatus.Submitted,
            HomeworkType = HomeworkTypeConstants.Normal,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
        };
        var periodic = MakeEntity(
            teacherId,
            "Periodic homework",
            subject: 3,
            startDate: new DateOnly(2026, 8, 10),
            periodDays: 7,
            batchId: Guid.NewGuid(),
            studentId: studentId);

        _dbContext.Homeworks.AddRange(normal, periodic);
        _dbContext.HomeworkDetails.Add(new HomeworkDetailEntity
        {
            Id = Guid.NewGuid(),
            HomeworkId = normal.Id,
            ImagePaths = new List<string> { "normal/first.jpg", "normal/second.jpg", "normal/first.jpg" },
            SubmissionComments = "Question 6",
            Score = 88,
        });
        _dbContext.HomeworkDailySubmissions.AddRange(
            new HomeworkDailySubmissionEntity
            {
                Id = Guid.NewGuid(),
                HomeworkId = periodic.Id,
                StudentId = studentGuid,
                SubDate = new DateOnly(2026, 8, 11),
                ImagePaths = new List<string> { "periodic/second-day.jpg" },
                Status = "submitted",
                SubmittedAt = DateTimeOffset.UtcNow,
                CreatedAt = DateTimeOffset.UtcNow,
            },
            new HomeworkDailySubmissionEntity
            {
                Id = Guid.NewGuid(),
                HomeworkId = periodic.Id,
                StudentId = studentGuid,
                SubDate = new DateOnly(2026, 8, 10),
                ImagePaths = new List<string> { "periodic/first-day.jpg", "periodic/another.jpg" },
                Status = "submitted",
                SubmittedAt = DateTimeOffset.UtcNow.AddDays(-1),
                CreatedAt = DateTimeOffset.UtcNow.AddDays(-1),
            });
        await _dbContext.SaveChangesAsync();

        var (items, totalCount, _) = await _repository.GetStudentTasksAsync(
            studentId, subject: 0, status: 0, homeworkType: null, page: 1, size: 20);

        totalCount.Should().Be(2);
        items.Single(item => item.HomeworkType == HomeworkTypeConstants.Normal)
            .ThumbnailImagePath.Should().Be("normal/first.jpg");
        items.Single(item => item.HomeworkType == HomeworkTypeConstants.PeriodicCheckIn)
            .ThumbnailImagePath.Should().Be("periodic/first-day.jpg");
        var summary = items.Single(item => item.Id == normal.Id).SubmissionSummary!;
        summary.ImageCount.Should().Be(2);
        summary.SubmissionComments.Should().Be("Question 6");
        summary.GradeValue.Should().Be(88);
        items.Single(item => item.Id == periodic.Id).SubmittedDays.Should().Be(2);
    }

    // ===== VocabularyPlan =====

    private HomeworkEntity MakeVocabularyEntity(
        Guid teacherId, Guid planId, Guid operationId, Guid batchId, string studentId)
        => new()
        {
            Id = Guid.NewGuid(),
            StudentId = studentId,
            Subject = 3,
            Title = "Words Unit 1",
            Status = (int)HomeworkStatus.Pending,
            HomeworkType = HomeworkTypeConstants.VocabularyPlan,
            TeacherId = teacherId,
            BatchId = batchId,
            PlanId = planId,
            OperationId = operationId,
            CreatedAt = DateTimeOffset.UtcNow,
        };

    [Fact]
    public async Task GetStudentTasks_ExcludesLegacyVocabularyWithoutDeletingRows()
    {
        var studentId = Guid.NewGuid().ToString();
        var otherStudentId = Guid.NewGuid().ToString();
        var teacherId = Guid.NewGuid();
        var planId = Guid.NewGuid();
        var batchId = Guid.NewGuid();

        var normal = new HomeworkEntity
        {
            Id = Guid.NewGuid(),
            StudentId = studentId,
            TeacherId = teacherId,
            Subject = 3,
            Title = "Normal homework",
            Status = (int)HomeworkStatus.Pending,
            HomeworkType = HomeworkTypeConstants.Normal,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
        };
        var periodic = MakeEntity(
            teacherId, "Periodic homework", subject: 3,
            new DateOnly(2026, 8, 10), 7, Guid.NewGuid(), studentId);
        periodic.CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        var vocabulary = MakeVocabularyEntity(teacherId, planId, Guid.NewGuid(), batchId, studentId);
        var vocabularyOtherStudent = MakeVocabularyEntity(
            teacherId, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), otherStudentId);
        _dbContext.Homeworks.AddRange(normal, periodic, vocabulary, vocabularyOtherStudent);
        await _dbContext.SaveChangesAsync();

        var (items, totalCount, _) = await _repository.GetStudentTasksAsync(
            studentId, subject: 0, status: 0, homeworkType: null, page: 1, size: 20);

        totalCount.Should().Be(2);
        items.Should().NotContain(item => item.HomeworkType == HomeworkTypeConstants.VocabularyPlan);
        _dbContext.Homeworks.Count().Should().Be(4, "historical references are preserved");
    }

    [Fact]
    public async Task GetStudentTasks_LegacyVocabularyFilterReturnsEmpty()
    {
        var studentId = Guid.NewGuid().ToString();
        var teacherId = Guid.NewGuid();
        var normal = new HomeworkEntity
        {
            Id = Guid.NewGuid(),
            StudentId = studentId,
            TeacherId = teacherId,
            Subject = 3,
            Title = "Normal homework",
            Status = (int)HomeworkStatus.Pending,
            HomeworkType = HomeworkTypeConstants.Normal,
        };
        var vocabulary = MakeVocabularyEntity(
            teacherId, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), studentId);
        _dbContext.Homeworks.AddRange(normal, vocabulary);
        await _dbContext.SaveChangesAsync();

        var (items, totalCount, statusCounts) = await _repository.GetStudentTasksAsync(
            studentId, subject: 0, status: 0,
            homeworkType: HomeworkTypeConstants.VocabularyPlan, page: 1, size: 20);

        totalCount.Should().Be(0);
        items.Should().BeEmpty();
        statusCounts.Should().BeEmpty();
    }

    [Fact]
    public async Task GetListAsync_ExcludesLegacyVocabularyAndPreservesItsReference()
    {
        var studentId = Guid.NewGuid().ToString();
        var vocabulary = MakeVocabularyEntity(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), studentId);
        _dbContext.Homeworks.Add(vocabulary);
        await _dbContext.SaveChangesAsync();

        var (items, totalCount, _) = await _repository.GetListAsync(studentId, 0, 0, 1, 10, HomeworkDateRange.Create(null, null));

        totalCount.Should().Be(0);
        items.Should().BeEmpty();
        _dbContext.Homeworks.Single().PlanId.Should().Be(vocabulary.PlanId);
    }
}
