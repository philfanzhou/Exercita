using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Exercita.Domain.Models;
using Exercita.Domain.Repositories;
using Exercita.Domain.Services;

namespace Exercita.Domain.Tests;

public class HomeworkDomainServiceTests
{
    private static readonly Guid TeacherId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private readonly Mock<IHomeworkRepository> _mockHomeworkRepo;
    private readonly Mock<IHomeworkDetailRepository> _mockDetailRepo;
    private readonly Mock<IHomeworkProcessLogRepository> _mockLogRepo;
    private readonly Mock<IHomeworkDailySubmissionRepository> _mockDailySubRepo;
    private readonly Mock<IUnitOfWork> _mockUow;
    private readonly Mock<ILogger<HomeworkDomainService>> _mockLogger;
    private readonly HomeworkDomainService _service;

    public HomeworkDomainServiceTests()
    {
        _mockHomeworkRepo = new Mock<IHomeworkRepository>();
        _mockDetailRepo = new Mock<IHomeworkDetailRepository>();
        _mockLogRepo = new Mock<IHomeworkProcessLogRepository>();
        _mockDailySubRepo = new Mock<IHomeworkDailySubmissionRepository>();
        _mockUow = new Mock<IUnitOfWork>();
        _mockLogger = new Mock<ILogger<HomeworkDomainService>>();

        _service = new HomeworkDomainService(
            _mockHomeworkRepo.Object,
            _mockDetailRepo.Object,
            _mockLogRepo.Object,
            _mockDailySubRepo.Object,
            _mockUow.Object,
            _mockLogger.Object);
    }

    [Fact]
    public async Task HasSubmissionsAsync_WithLoadedDetail_SkipsDetailReloadAndUsesExistsQueries()
    {
        var homework = new HomeworkModel
        {
            Id = Guid.NewGuid(), StudentId = "student-1", HomeworkType = HomeworkTypeConstants.Normal,
            Status = (int)HomeworkStatus.Pending
        };
        var detail = new HomeworkDetailModel();
        _mockDailySubRepo.Setup(x => x.ExistsForHomeworkAsync(homework.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        _mockLogRepo.Setup(x => x.ExistsWithActionsAsync(homework.Id, It.IsAny<int[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        (await _service.HasSubmissionsAsync(homework, detail)).Should().BeTrue();

        _mockDetailRepo.Verify(x => x.GetByHomeworkIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockDailySubRepo.Verify(x => x.ExistsForHomeworkAsync(homework.Id, It.IsAny<CancellationToken>()), Times.Once);
        _mockLogRepo.Verify(x => x.ExistsWithActionsAsync(homework.Id,
            It.Is<int[]>(actions => actions.SequenceEqual(new[]
                { (int)ProcessAction.Submitted, (int)ProcessAction.Reviewed })),
            It.IsAny<CancellationToken>()), Times.Once);
        _mockLogRepo.Verify(x => x.GetByHomeworkIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task HasSubmissionsAsync_WithSubmittedDetail_ReturnsTrueWithoutExtraQueries()
    {
        var homework = new HomeworkModel
        {
            Id = Guid.NewGuid(), StudentId = "student-1", HomeworkType = HomeworkTypeConstants.Normal,
            Status = (int)HomeworkStatus.Pending
        };
        var detail = new HomeworkDetailModel { SubmissionComments = "Answer" };

        (await _service.HasSubmissionsAsync(homework, detail)).Should().BeTrue();

        _mockDetailRepo.VerifyNoOtherCalls();
        _mockDailySubRepo.VerifyNoOtherCalls();
        _mockLogRepo.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task CreateHomeworkAsync_WithValidData_ShouldCreateHomework()
    {
        var homework = new HomeworkModel
        {
            TeacherId = TeacherId,
            StudentId = "student-1",
            Subject = 1
        };
        var imagePaths = new List<string> { "img1.jpg", "img2.jpg" };

        var result = await _service.CreateHomeworkAsync(homework, imagePaths, "  test requirements  ");

        result.homework.Should().NotBeNull();
        result.homework.Id.Should().NotBe(Guid.Empty);
        result.homework.Status.Should().Be((int)HomeworkStatus.Pending);
        result.homework.GradingType.Should().Be(GradingTypeConstants.Points);
        result.homework.MaxScore.Should().Be(100m);
        result.detail.Should().NotBeNull();
        result.detail.ImagePaths.Should().HaveCount(2);
        result.detail.AssignmentInstructions.Should().Be("test requirements");
        _mockHomeworkRepo.Verify(x => x.AddAsync(It.IsAny<HomeworkModel>()), Times.Once);
        _mockDetailRepo.Verify(x => x.AddAsync(It.IsAny<HomeworkDetailModel>()), Times.Once);
        _mockLogRepo.Verify(x => x.AddAsync(It.IsAny<HomeworkProcessLogModel>()), Times.Once);
        _mockUow.Verify(x => x.SaveChangesAsync(), Times.Once);
    }

    [Fact]
    public async Task CreateHomeworkAsync_WithoutStudentId_ShouldThrow()
    {
        var homework = new HomeworkModel
        {
            Subject = 1
        };

        var act = () => _service.CreateHomeworkAsync(homework, new List<string> { "img.jpg" }, null);

        await act.Should().ThrowAsync<HomeworkValidationException>()
            .WithMessage("*缺少学生ID*");
    }

    [Fact]
    public async Task CreateHomeworkAsync_WithInvalidSubject_ShouldThrow()
    {
        var homework = new HomeworkModel
        {
            TeacherId = TeacherId,
            StudentId = "student-1",
            Subject = 10
        };

        var act = () => _service.CreateHomeworkAsync(homework, new List<string> { "img.jpg" }, null);

        await act.Should().ThrowAsync<HomeworkValidationException>()
            .WithMessage("*学科值无效*");
    }


    [Fact]
    public async Task CreateHomeworkAsync_WithoutImagesAndComments_SucceedsForNormalType()
    {
        // Fix: Normal 类型作业不再强制 images/comments（教师创建任务时标题+截止日期即可）
        var homework = new HomeworkModel
        {
            TeacherId = TeacherId,
            StudentId = "student-1",
            Subject = 1,
            HomeworkType = HomeworkTypeConstants.Normal
        };

        var result = await _service.CreateHomeworkAsync(homework, null, null);

        result.homework.Should().NotBeNull();
        result.homework.Id.Should().NotBe(Guid.Empty);
    }

    [Fact]
    public async Task CreateHomeworkAsync_WithTooManyImages_ShouldThrow()
    {
        var homework = new HomeworkModel
        {
            StudentId = "student-1",
            Subject = 1
        };
        var imagePaths = new List<string> { "1.jpg", "2.jpg", "3.jpg", "4.jpg", "5.jpg", "6.jpg", "7.jpg", "8.jpg", "9.jpg", "10.jpg" };

        var act = () => _service.CreateHomeworkAsync(homework, imagePaths, null);

        await act.Should().ThrowAsync<HomeworkValidationException>()
            .WithMessage("*不能超过9张*");
    }

    [Fact]
    public async Task CreateHomeworkAsync_WithPercentageGrading_ShouldPersistScheme()
    {
        var homework = new HomeworkModel
        {
            TeacherId = TeacherId,
            StudentId = "student-1",
            Subject = 1,
            GradingType = GradingTypeConstants.Percentage,
            MaxScore = 150m,
        };

        var result = await _service.CreateHomeworkAsync(homework, null, null);

        result.homework.GradingType.Should().Be(GradingTypeConstants.Percentage);
        result.homework.MaxScore.Should().BeNull();
    }

    [Fact]
    public async Task CreateHomeworkAsync_WithInvalidMaxScore_ShouldReject()
    {
        var homework = new HomeworkModel
        {
            TeacherId = TeacherId,
            StudentId = "student-1",
            Subject = 1,
            GradingType = GradingTypeConstants.Points,
            MaxScore = 10_000.01m,
        };

        var action = () => _service.CreateHomeworkAsync(homework, null, null);

        await action.Should().ThrowAsync<HomeworkValidationException>()
            .Where(exception => exception.ErrorCode == "HOMEWORK_INVALID_MAX_SCORE");
        _mockHomeworkRepo.Verify(repository => repository.AddAsync(It.IsAny<HomeworkModel>()), Times.Never);
    }

    [Fact]
    public async Task CreateHomeworkAsync_AssignmentInstructionsTooLong_ShouldThrowStableError()
    {
        var homework = new HomeworkModel
        {
            TeacherId = TeacherId,
            StudentId = "student-1",
            Subject = 1,
        };

        var act = () => _service.CreateHomeworkAsync(homework, null, new string('a', 2001));

        await act.Should().ThrowAsync<HomeworkValidationException>()
            .Where(exception => exception.ErrorCode == "HOMEWORK_INVALID_INSTRUCTIONS");
        _mockHomeworkRepo.Verify(repository => repository.AddAsync(It.IsAny<HomeworkModel>()), Times.Never);
    }

    [Fact]
    public async Task GetHomeworkAsync_WhenExists_ShouldReturnHomework()
    {
        var homeworkId = Guid.NewGuid();
        var homework = new HomeworkModel { Id = homeworkId, StudentId = "student-1" };
        var detail = new HomeworkDetailModel { HomeworkId = homeworkId };

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(homework);
        _mockDetailRepo.Setup(x => x.GetByHomeworkIdNoTrackingAsync(homeworkId)).ReturnsAsync(detail);

        var result = await _service.GetHomeworkAsync(homeworkId);

        result.homework.Should().NotBeNull();
        result.detail.Should().NotBeNull();
    }

    [Fact]
    public async Task GetHomeworkAsync_WhenNotExists_ShouldReturnNull()
    {
        var homeworkId = Guid.NewGuid();
        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync((HomeworkModel?)null);

        var result = await _service.GetHomeworkAsync(homeworkId);

        result.homework.Should().BeNull();
        result.detail.Should().BeNull();
    }

    [Fact]
    public async Task SubmitHomeworkAsync_WhenValid_ShouldSubmit()
    {
        var homeworkId = Guid.NewGuid();
        var homework = new HomeworkModel { Id = homeworkId, TeacherId = TeacherId, StudentId = "student-1", Status = (int)HomeworkStatus.Pending };
        var detail = new HomeworkDetailModel { HomeworkId = homeworkId };

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(homework);
        _mockDetailRepo.Setup(x => x.GetByHomeworkIdAsync(homeworkId)).ReturnsAsync(detail);

        var imagePath = $"uploads/homework/{homeworkId:D}/student-1/new.jpg";
        var result = await _service.SubmitHomeworkAsync(homeworkId, "student-1", new List<string> { imagePath }, "submitted");

        result.Should().BeTrue();
        homework.Status.Should().Be((int)HomeworkStatus.Submitted);
        detail.ImagePaths.Should().Contain(imagePath);
        detail.SubmissionComments.Should().Be("submitted");
        _mockLogRepo.Verify(x => x.AddAsync(It.IsAny<HomeworkProcessLogModel>()), Times.Once);
        _mockUow.Verify(x => x.SaveChangesAsync(), Times.Once);
    }

    [Fact]
    public async Task SubmitHomeworkAsync_WithForeignImagePath_ShouldReject()
    {
        var homeworkId = Guid.NewGuid();
        var homework = new HomeworkModel
        {
            Id = homeworkId,
            TeacherId = TeacherId,
            StudentId = "student-1",
            HomeworkType = HomeworkTypeConstants.Normal,
            Status = (int)HomeworkStatus.Pending,
        };
        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(homework);

        var act = () => _service.SubmitHomeworkAsync(
            homeworkId, "student-1", new List<string> { "uploads/homework/other/student-2/image.jpg" }, null);

        await act.Should().ThrowAsync<HomeworkValidationException>()
            .Where(error => error.ErrorCode == "HOMEWORK_INVALID_IMAGE_PATH");
        _mockUow.Verify(x => x.SaveChangesAsync(), Times.Never);
    }

    [Fact]
    public async Task SubmitHomeworkAsync_WhenWrongStudent_ShouldReturnFalse()
    {
        var homeworkId = Guid.NewGuid();
        var homework = new HomeworkModel { Id = homeworkId, StudentId = "student-1" };

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(homework);

        var result = await _service.SubmitHomeworkAsync(homeworkId, "student-2", null, null);

        result.Should().BeFalse();
    }

    [Fact]
    public async Task SubmitHomeworkAsync_WhenNotExists_ShouldReturnFalse()
    {
        var homeworkId = Guid.NewGuid();
        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync((HomeworkModel?)null);

        var result = await _service.SubmitHomeworkAsync(homeworkId, "student-1", null, null);

        result.Should().BeFalse();
    }

    [Fact]
    public async Task ReviewHomeworkAsync_WhenValid_ShouldReview()
    {
        var homeworkId = Guid.NewGuid();
        var detail = new HomeworkDetailModel { HomeworkId = homeworkId };
        var homework = new HomeworkModel { Id = homeworkId, TeacherId = TeacherId, HomeworkType = HomeworkTypeConstants.Normal, Status = (int)HomeworkStatus.Submitted };

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(homework);
        _mockDetailRepo.Setup(x => x.GetByHomeworkIdAsync(homeworkId)).ReturnsAsync(detail);

        var result = await _service.ReviewHomeworkAsync(homeworkId, TeacherId.ToString(), "good job", 90);

        result.Should().BeTrue();
        homework.Status.Should().Be((int)HomeworkStatus.Reviewed);
        detail.Score.Should().Be(90);
        detail.GradeValue.Should().Be(90m);
        detail.ReviewComments.Should().Be("good job");
        _mockLogRepo.Verify(x => x.AddAsync(It.IsAny<HomeworkProcessLogModel>()), Times.Once);
        _mockUow.Verify(x => x.SaveChangesAsync(), Times.Once);
    }

    [Fact]
    public async Task ReviewHomeworkAsync_WithPercentage_ShouldAcceptDecimalResult()
    {
        var homeworkId = Guid.NewGuid();
        var detail = new HomeworkDetailModel { HomeworkId = homeworkId };
        var homework = new HomeworkModel
        {
            Id = homeworkId,
            TeacherId = TeacherId,
            HomeworkType = HomeworkTypeConstants.Normal,
            GradingType = GradingTypeConstants.Percentage,
            Status = (int)HomeworkStatus.Submitted,
        };
        _mockHomeworkRepo.Setup(repository => repository.GetByIdAsync(homeworkId)).ReturnsAsync(homework);
        _mockDetailRepo.Setup(repository => repository.GetByHomeworkIdAsync(homeworkId)).ReturnsAsync(detail);

        var result = await _service.ReviewHomeworkAsync(
            homeworkId, TeacherId.ToString(), "准确率不错", 87.5m);

        result.Should().BeTrue();
        detail.GradeValue.Should().Be(87.5m);
        detail.Score.Should().BeNull();
    }

    [Fact]
    public async Task ReviewHomeworkAsync_With150PointScheme_ShouldAcceptDecimalResult()
    {
        var homeworkId = Guid.NewGuid();
        var detail = new HomeworkDetailModel { HomeworkId = homeworkId };
        var homework = new HomeworkModel
        {
            Id = homeworkId,
            TeacherId = TeacherId,
            HomeworkType = HomeworkTypeConstants.Normal,
            GradingType = GradingTypeConstants.Points,
            MaxScore = 150m,
            Status = (int)HomeworkStatus.Submitted,
        };
        _mockHomeworkRepo.Setup(repository => repository.GetByIdAsync(homeworkId)).ReturnsAsync(homework);
        _mockDetailRepo.Setup(repository => repository.GetByHomeworkIdAsync(homeworkId)).ReturnsAsync(detail);

        await _service.ReviewHomeworkAsync(homeworkId, TeacherId.ToString(), null, 138.5m);

        detail.GradeValue.Should().Be(138.5m);
        detail.Score.Should().BeNull();
    }

    [Fact]
    public async Task ReviewHomeworkAsync_WhenAlreadyReviewed_ShouldUpdateResultAndLog()
    {
        var homeworkId = Guid.NewGuid();
        var detail = new HomeworkDetailModel
        {
            HomeworkId = homeworkId,
            Score = 80,
            GradeValue = 80m,
            ReviewComments = "first",
        };
        var homework = new HomeworkModel
        {
            Id = homeworkId,
            TeacherId = TeacherId,
            HomeworkType = HomeworkTypeConstants.Normal,
            GradingType = GradingTypeConstants.Points,
            MaxScore = 100m,
            Status = (int)HomeworkStatus.Reviewed,
        };
        HomeworkProcessLogModel? savedLog = null;
        _mockHomeworkRepo.Setup(repository => repository.GetByIdAsync(homeworkId)).ReturnsAsync(homework);
        _mockDetailRepo.Setup(repository => repository.GetByHomeworkIdAsync(homeworkId)).ReturnsAsync(detail);
        _mockLogRepo.Setup(repository => repository.AddAsync(It.IsAny<HomeworkProcessLogModel>()))
            .Callback<HomeworkProcessLogModel, CancellationToken>((log, _) => savedLog = log)
            .Returns(Task.CompletedTask);

        await _service.ReviewHomeworkAsync(homeworkId, TeacherId.ToString(), "revised", 92m);

        homework.Status.Should().Be((int)HomeworkStatus.Reviewed);
        detail.GradeValue.Should().Be(92m);
        detail.ReviewComments.Should().Be("revised");
        savedLog!.Details.Should().Contain("review updated").And.Contain("80 -> 92");
    }

    [Fact]
    public async Task ReviewHomeworkAsync_WithCommentOnly_ShouldNotRequireValue()
    {
        var homeworkId = Guid.NewGuid();
        var detail = new HomeworkDetailModel { HomeworkId = homeworkId };
        var homework = new HomeworkModel
        {
            Id = homeworkId,
            TeacherId = TeacherId,
            HomeworkType = HomeworkTypeConstants.Normal,
            GradingType = GradingTypeConstants.CommentOnly,
            Status = (int)HomeworkStatus.Submitted,
        };
        _mockHomeworkRepo.Setup(repository => repository.GetByIdAsync(homeworkId)).ReturnsAsync(homework);
        _mockDetailRepo.Setup(repository => repository.GetByHomeworkIdAsync(homeworkId)).ReturnsAsync(detail);

        await _service.ReviewHomeworkAsync(homeworkId, TeacherId.ToString(), "完成认真", null);

        detail.GradeValue.Should().BeNull();
        detail.ReviewComments.Should().Be("完成认真");
    }

    [Fact]
    public async Task ReviewHomeworkAsync_ByDifferentTeacher_ShouldReview()
    {
        var homeworkId = Guid.NewGuid();
        var reviewerId = Guid.NewGuid();
        var detail = new HomeworkDetailModel { HomeworkId = homeworkId };
        var homework = new HomeworkModel
        {
            Id = homeworkId,
            TeacherId = TeacherId,
            HomeworkType = HomeworkTypeConstants.Normal,
            Status = (int)HomeworkStatus.Submitted,
        };
        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(homework);
        _mockDetailRepo.Setup(x => x.GetByHomeworkIdAsync(homeworkId)).ReturnsAsync(detail);

        var result = await _service.ReviewHomeworkAsync(
            homeworkId, reviewerId.ToString(), "reviewed by another teacher", 90);

        result.Should().BeTrue();
        homework.Status.Should().Be((int)HomeworkStatus.Reviewed);
        detail.ReviewedBy.Should().Be(reviewerId);
        detail.ReviewComments.Should().Be("reviewed by another teacher");
        _mockUow.Verify(x => x.SaveChangesAsync(), Times.Once);
    }

    [Fact]
    public async Task ReviewHomeworkAsync_WhenNotExists_ShouldReturnFalse()
    {
        var homeworkId = Guid.NewGuid();
        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync((HomeworkModel?)null);

        var result = await _service.ReviewHomeworkAsync(homeworkId, "teacher-1", null, 0);

        result.Should().BeFalse();
    }

    [Fact]
    public async Task GetHomeworkListAsync_ShouldReturnList()
    {
        var expectedItems = new List<HomeworkModel>
        {
            new() { Id = Guid.NewGuid(), StudentId = "student-1" }
        };
        _mockHomeworkRepo.Setup(x => x.GetListAsync("student-1", 3, 0, 1, 10, It.IsAny<HomeworkDateRange>()))
            .ReturnsAsync((expectedItems, 1, new Dictionary<int, int> { [0] = 1 }));

        var result = await _service.GetHomeworkListAsync("student-1", 3, 0, 1, 10);

        result.Items.Should().HaveCount(1);
        result.TotalCount.Should().Be(1);
    }
}
