using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Exercita.Domain.Models;
using Exercita.Domain.Repositories;
using Exercita.Domain.Services;

namespace Exercita.Domain.Tests;

/// <summary>
/// Retired vocabulary homework is rejected by generic creation and cannot enter normal
/// submission, review or periodic check-in flows. Legacy pending rows remain deletable.
/// </summary>
public class VocabularyPlanDomainServiceTests
{
    private readonly Mock<IHomeworkRepository> _mockHomeworkRepo;
    private readonly Mock<IHomeworkDetailRepository> _mockDetailRepo;
    private readonly Mock<IHomeworkProcessLogRepository> _mockLogRepo;
    private readonly Mock<IHomeworkDailySubmissionRepository> _mockDailySubRepo;
    private readonly Mock<IHomeworkAnnotationRepository> _mockAnnotationRepo;
    private readonly Mock<IUnitOfWork> _mockUow;
    private readonly Mock<ILogger<HomeworkDomainService>> _mockLogger;
    private readonly HomeworkDomainService _service;

    public VocabularyPlanDomainServiceTests()
    {
        _mockHomeworkRepo = new Mock<IHomeworkRepository>();
        _mockDetailRepo = new Mock<IHomeworkDetailRepository>();
        _mockLogRepo = new Mock<IHomeworkProcessLogRepository>();
        _mockDailySubRepo = new Mock<IHomeworkDailySubmissionRepository>();
        _mockAnnotationRepo = new Mock<IHomeworkAnnotationRepository>();
        _mockUow = new Mock<IUnitOfWork>();
        _mockLogger = new Mock<ILogger<HomeworkDomainService>>();

        _service = new HomeworkDomainService(
            _mockHomeworkRepo.Object,
            _mockDetailRepo.Object,
            _mockLogRepo.Object,
            _mockDailySubRepo.Object,
            _mockUow.Object,
            _mockLogger.Object,
            _mockAnnotationRepo.Object);
    }

    private static HomeworkModel MakeVocabularyRow(
        Guid id, string studentId, Guid planId, Guid operationId, Guid batchId, string? title = null)
        => new()
        {
            Id = id,
            StudentId = studentId,
            Subject = 3,
            Title = title,
            Status = (int)HomeworkStatus.Pending,
            HomeworkType = HomeworkTypeConstants.VocabularyPlan,
            TeacherId = Guid.NewGuid(),
            BatchId = batchId,
            PlanId = planId,
            OperationId = operationId,
        };

    #region Type guards

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GenericCreationRejectsRetiredVocabularyBeforeAnyPersistence(bool withImages)
    {
        Func<Task> act = async () =>
            await _service.CreateHomeworkAsync(VocabularyHomework(), withImages ? ["legacy.jpg"] : null, "legacy assignment");
        (await act.Should().ThrowAsync<HomeworkValidationException>()).Which.ErrorCode.Should().Be("HOMEWORK_VOCABULARY_RETIRED");
        _mockHomeworkRepo.VerifyNoOtherCalls();
        _mockDetailRepo.VerifyNoOtherCalls();
        _mockLogRepo.VerifyNoOtherCalls();
        _mockUow.VerifyNoOtherCalls();
    }

    private HomeworkModel VocabularyHomework()
        => MakeVocabularyRow(
            Guid.NewGuid(), Guid.NewGuid().ToString(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

    [Fact]
    public async Task Submit_VocabularyPlan_ThrowsNotNormalAndWritesNothing()
    {
        var homework = VocabularyHomework();
        _mockHomeworkRepo.Setup(repository => repository.GetByIdAsync(homework.Id)).ReturnsAsync(homework);

        var act = () => _service.SubmitHomeworkAsync(
            homework.Id, homework.StudentId, new List<string> { "uploads/homework/a.jpg" }, "done");

        (await act.Should().ThrowAsync<HomeworkValidationException>())
            .Which.ErrorCode.Should().Be("HOMEWORK_NOT_NORMAL");
        _mockHomeworkRepo.Verify(repository => repository.UpdateAsync(It.IsAny<HomeworkModel>()), Times.Never);
        _mockDetailRepo.Verify(repository => repository.UpdateAsync(It.IsAny<HomeworkDetailModel>()), Times.Never);
        _mockUow.Verify(unit => unit.SaveChangesAsync(), Times.Never);
    }

    [Fact]
    public async Task Review_VocabularyPlan_ThrowsNotNormalAndWritesNothing()
    {
        var homework = VocabularyHomework();
        _mockHomeworkRepo.Setup(repository => repository.GetByIdAsync(homework.Id)).ReturnsAsync(homework);

        var act = () => _service.ReviewHomeworkAsync(homework.Id, Guid.NewGuid().ToString(), "good", 95m);

        (await act.Should().ThrowAsync<HomeworkValidationException>())
            .Which.ErrorCode.Should().Be("HOMEWORK_NOT_NORMAL");
        _mockHomeworkRepo.Verify(repository => repository.UpdateAsync(It.IsAny<HomeworkModel>()), Times.Never);
        _mockDetailRepo.Verify(repository => repository.UpdateAsync(It.IsAny<HomeworkDetailModel>()), Times.Never);
        _mockUow.Verify(unit => unit.SaveChangesAsync(), Times.Never);
    }

    [Fact]
    public async Task SaveAnnotation_VocabularyPlan_ThrowsNotNormalAndWritesNothing()
    {
        var homework = VocabularyHomework();
        _mockHomeworkRepo.Setup(repository => repository.GetByIdAsync(homework.Id)).ReturnsAsync(homework);

        var act = () => _service.SaveAnnotationAsync(
            homework.Id, "uploads/homework/a.jpg", "{\"version\":1,\"marks\":[]}", Guid.NewGuid(), null);

        (await act.Should().ThrowAsync<HomeworkValidationException>())
            .Which.ErrorCode.Should().Be("HOMEWORK_NOT_NORMAL");
        _mockAnnotationRepo.Verify(repository => repository.AddAsync(It.IsAny<HomeworkAnnotationModel>()), Times.Never);
        _mockUow.Verify(unit => unit.SaveChangesAsync(), Times.Never);
    }

    [Fact]
    public async Task GetCalendar_VocabularyPlan_ThrowsNotPeriodic()
    {
        var homework = VocabularyHomework();
        var studentId = Guid.Parse(homework.StudentId);
        _mockHomeworkRepo.Setup(repository => repository.GetByIdAsync(homework.Id)).ReturnsAsync(homework);

        var act = () => _service.GetCalendarAsync(homework.Id, studentId);

        (await act.Should().ThrowAsync<HomeworkValidationException>())
            .Which.ErrorCode.Should().Be("HOMEWORK_NOT_PERIODIC");
        _mockDailySubRepo.Verify(
            repository => repository.GetByHomeworkAndStudentAsync(It.IsAny<Guid>(), It.IsAny<Guid>()),
            Times.Never);
    }

    [Fact]
    public async Task DailySubmit_VocabularyPlan_ThrowsNotPeriodicAndWritesNothing()
    {
        var homework = VocabularyHomework();
        var studentId = Guid.Parse(homework.StudentId);
        _mockHomeworkRepo.Setup(repository => repository.GetByIdAsync(homework.Id)).ReturnsAsync(homework);

        var act = () => _service.DailySubmitAsync(
            homework.Id, studentId, DateOnly.FromDateTime(DateTimeOffset.UtcNow.Date),
            new List<string> { "uploads/homework_daily/a.jpg" }, 480);

        (await act.Should().ThrowAsync<HomeworkValidationException>())
            .Which.ErrorCode.Should().Be("HOMEWORK_NOT_PERIODIC");
        _mockDailySubRepo.Verify(repository => repository.AddAsync(It.IsAny<HomeworkDailySubmissionModel>()), Times.Never);
        _mockHomeworkRepo.Verify(repository => repository.UpdateAsync(It.IsAny<HomeworkModel>()), Times.Never);
        _mockUow.Verify(unit => unit.SaveChangesAsync(), Times.Never);
    }

    [Fact]
    public async Task GetStudentProgress_VocabularyPlan_ThrowsNotPeriodic()
    {
        var homework = VocabularyHomework();
        _mockHomeworkRepo.Setup(repository => repository.GetByIdAsync(homework.Id)).ReturnsAsync(homework);

        var act = () => _service.GetStudentProgressAsync(homework.Id, Guid.NewGuid());

        (await act.Should().ThrowAsync<HomeworkValidationException>())
            .Which.ErrorCode.Should().Be("HOMEWORK_NOT_PERIODIC");
        _mockHomeworkRepo.Verify(repository => repository.GetSiblingsByBatchAsync(It.IsAny<HomeworkModel>()), Times.Never);
    }

    [Fact]
    public async Task GetStudentCalendarForTeacher_VocabularyPlan_ThrowsNotPeriodic()
    {
        var homework = VocabularyHomework();
        _mockHomeworkRepo.Setup(repository => repository.GetByIdAsync(homework.Id)).ReturnsAsync(homework);

        var act = () => _service.GetStudentCalendarForTeacherAsync(homework.Id, Guid.NewGuid());

        (await act.Should().ThrowAsync<HomeworkValidationException>())
            .Which.ErrorCode.Should().Be("HOMEWORK_NOT_PERIODIC");
        _mockHomeworkRepo.Verify(repository => repository.GetSiblingsByBatchAsync(It.IsAny<HomeworkModel>()), Times.Never);
    }

    #endregion


}
