using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Exercita.Domain.Models;
using Exercita.Domain.Repositories;
using Exercita.Domain.Services;

namespace Exercita.Domain.Tests;

public class HomeworkDomainServiceAdditionalTests
{
    private static readonly Guid TeacherId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private readonly Mock<IHomeworkRepository> _mockHomeworkRepo;
    private readonly Mock<IHomeworkDetailRepository> _mockDetailRepo;
    private readonly Mock<IHomeworkProcessLogRepository> _mockLogRepo;
    private readonly Mock<IHomeworkDailySubmissionRepository> _mockDailySubRepo;
    private readonly Mock<IUnitOfWork> _mockUow;
    private readonly Mock<ILogger<HomeworkDomainService>> _mockLogger;
    private readonly HomeworkDomainService _service;

    public HomeworkDomainServiceAdditionalTests()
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
    public async Task CreateHomeworkAsync_WithOnlyComments_CreatesSuccessfully()
    {
        var homework = new HomeworkModel { TeacherId = TeacherId, StudentId = "student-1", Subject = 1 };

        var result = await _service.CreateHomeworkAsync(homework, null, "only comments");

        result.homework.Should().NotBeNull();
        result.detail.ImagePaths.Should().BeEmpty();
        result.detail.AssignmentInstructions.Should().Be("only comments");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(9)]
    public async Task CreateHomeworkAsync_WithBoundarySubject_CreatesSuccessfully(int subject)
    {
        var homework = new HomeworkModel { TeacherId = TeacherId, StudentId = "student-1", Subject = subject };

        var result = await _service.CreateHomeworkAsync(homework, new List<string> { "img.jpg" }, null);

        result.homework.Should().NotBeNull();
        result.homework.Subject.Should().Be(subject);
    }

    [Fact]
    public async Task CreateHomeworkAsync_WithExactly9Images_CreatesSuccessfully()
    {
        var homework = new HomeworkModel { TeacherId = TeacherId, StudentId = "student-1", Subject = 1 };
        var images = new List<string> { "1.jpg", "2.jpg", "3.jpg", "4.jpg", "5.jpg", "6.jpg", "7.jpg", "8.jpg", "9.jpg" };

        var result = await _service.CreateHomeworkAsync(homework, images, null);

        result.homework.Should().NotBeNull();
        result.detail.ImagePaths.Should().HaveCount(9);
    }

    [Fact]
    public async Task CreateHomeworkAsync_SetsPendingStatus()
    {
        var homework = new HomeworkModel { TeacherId = TeacherId, StudentId = "student-1", Subject = 1 };

        var result = await _service.CreateHomeworkAsync(homework, new List<string> { "img.jpg" }, null);

        result.homework.Status.Should().Be((int)HomeworkStatus.Pending);
    }

    [Fact]
    public async Task CreateHomeworkAsync_SetsNewGuid()
    {
        var homework = new HomeworkModel { TeacherId = TeacherId, StudentId = "student-1", Subject = 1 };

        var result = await _service.CreateHomeworkAsync(homework, new List<string> { "img.jpg" }, null);

        result.homework.Id.Should().NotBe(Guid.Empty);
        result.detail.Id.Should().NotBe(Guid.Empty);
        result.detail.HomeworkId.Should().Be(result.homework.Id);
    }

    [Fact]
    public async Task CreateHomeworkAsync_CreatesProcessLog()
    {
        var homework = new HomeworkModel { TeacherId = TeacherId, StudentId = "student-1", Subject = 1 };

        await _service.CreateHomeworkAsync(homework, new List<string> { "img.jpg" }, null);

        _mockLogRepo.Verify(x => x.AddAsync(It.Is<HomeworkProcessLogModel>(
            log => log.Action == (int)ProcessAction.Created && log.Details == "Homework created")),
            Times.Once);
    }

    [Fact]
    public async Task CreateHomeworkAsync_MultipleValidationErrors_ThrowsWithAllErrors()
    {
        // Fix: Normal 类型不再校验 images/comments，仅校验 studentId 和 subject
        var homework = new HomeworkModel { StudentId = "", Subject = 10, HomeworkType = HomeworkTypeConstants.Normal };

        var act = () => _service.CreateHomeworkAsync(homework, null, null);

        var exception = await act.Should().ThrowAsync<HomeworkValidationException>();
        exception.Which.Message.Should().Contain("缺少学生ID");
        exception.Which.Message.Should().Contain("学科值无效");
    }

    [Fact]
    public async Task CreateHomeworkAsync_NegativeSubject_ThrowsValidationException()
    {
        var homework = new HomeworkModel { StudentId = "student-1", Subject = -1 };

        var act = () => _service.CreateHomeworkAsync(homework, new List<string> { "img.jpg" }, null);

        await act.Should().ThrowAsync<HomeworkValidationException>()
            .WithMessage("*学科值无效*");
    }


    [Fact]
    public async Task GetHomeworkAsync_WithDetail_ReturnsBoth()
    {
        var homeworkId = Guid.NewGuid();
        var homework = new HomeworkModel { Id = homeworkId, StudentId = "student-1", Subject = 2 };
        var detail = new HomeworkDetailModel { HomeworkId = homeworkId, Comments = "Some comments", ImagePaths = new List<string> { "1.jpg" } };

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(homework);
        _mockDetailRepo.Setup(x => x.GetByHomeworkIdNoTrackingAsync(homeworkId)).ReturnsAsync(detail);

        var result = await _service.GetHomeworkAsync(homeworkId);

        result.homework.Should().NotBeNull();
        result.homework!.Id.Should().Be(homeworkId);
        result.detail.Should().NotBeNull();
        result.detail!.Comments.Should().Be("Some comments");
    }

    [Fact]
    public async Task GetHomeworkAsync_HomeworkExistsButNoDetail_ReturnsHomeworkWithNullDetail()
    {
        var homeworkId = Guid.NewGuid();
        var homework = new HomeworkModel { Id = homeworkId, StudentId = "student-1" };

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(homework);
        _mockDetailRepo.Setup(x => x.GetByHomeworkIdNoTrackingAsync(homeworkId)).ReturnsAsync((HomeworkDetailModel?)null);

        var result = await _service.GetHomeworkAsync(homeworkId);

        result.homework.Should().NotBeNull();
        result.detail.Should().BeNull();
    }

    [Fact]
    public async Task GetHomeworkListAsync_InvalidPageDefaultsTo1()
    {
        _mockHomeworkRepo.Setup(x => x.GetListAsync("student-1", 3, 0, 1, 10, It.IsAny<HomeworkDateRange>()))
            .ReturnsAsync((new List<HomeworkModel>(), 0, new Dictionary<int, int>()));

        await _service.GetHomeworkListAsync("student-1", 3, 0, 0, 10);

        _mockHomeworkRepo.Verify(x => x.GetListAsync("student-1", 3, 0, 1, 10, It.IsAny<HomeworkDateRange>()), Times.Once);
    }

    [Fact]
    public async Task GetHomeworkListAsync_InvalidSizeDefaultsTo10()
    {
        _mockHomeworkRepo.Setup(x => x.GetListAsync("student-1", 3, 0, 1, 10, It.IsAny<HomeworkDateRange>()))
            .ReturnsAsync((new List<HomeworkModel>(), 0, new Dictionary<int, int>()));

        await _service.GetHomeworkListAsync("student-1", 3, 0, 1, 0);

        _mockHomeworkRepo.Verify(x => x.GetListAsync("student-1", 3, 0, 1, 10, It.IsAny<HomeworkDateRange>()), Times.Once);
    }

    [Fact]
    public async Task GetHomeworkListAsync_SizeOver100_CappedTo100()
    {
        _mockHomeworkRepo.Setup(x => x.GetListAsync("student-1", 3, 0, 1, 100, It.IsAny<HomeworkDateRange>()))
            .ReturnsAsync((new List<HomeworkModel>(), 0, new Dictionary<int, int>()));

        await _service.GetHomeworkListAsync("student-1", 3, 0, 1, 200);

        _mockHomeworkRepo.Verify(x => x.GetListAsync("student-1", 3, 0, 1, 100, It.IsAny<HomeworkDateRange>()), Times.Once);
    }

    [Fact]
    public async Task SubmitHomeworkAsync_WithNoNewImages_PreservesExistingImages()
    {
        var homeworkId = Guid.NewGuid();
        var homework = new HomeworkModel { Id = homeworkId, StudentId = "student-1", Status = (int)HomeworkStatus.Pending };
        var detail = new HomeworkDetailModel { HomeworkId = homeworkId, ImagePaths = new List<string> { "existing.jpg" } };

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(homework);
        _mockDetailRepo.Setup(x => x.GetByHomeworkIdAsync(homeworkId)).ReturnsAsync(detail);

        var result = await _service.SubmitHomeworkAsync(homeworkId, "student-1", null, "submitted");

        result.Should().BeTrue();
        detail.ImagePaths.Should().Equal("existing.jpg");
        detail.SubmissionComments.Should().Be("submitted");
    }

    [Fact]
    public async Task SubmitHomeworkAsync_WithEmptyComments_DoesNotOverwriteExisting()
    {
        var homeworkId = Guid.NewGuid();
        var homework = new HomeworkModel { Id = homeworkId, StudentId = "student-1", Status = (int)HomeworkStatus.Pending };
        var detail = new HomeworkDetailModel { HomeworkId = homeworkId, Comments = "original comments" };

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(homework);
        _mockDetailRepo.Setup(x => x.GetByHomeworkIdAsync(homeworkId)).ReturnsAsync(detail);

        var imagePath = $"uploads/homework/{homeworkId:D}/student-1/new.jpg";
        var result = await _service.SubmitHomeworkAsync(homeworkId, "student-1", new List<string> { imagePath }, "");

        result.Should().BeTrue();
        detail.Comments.Should().Be("original comments");
    }

    [Theory]
    [InlineData(HomeworkStatus.Submitted, null)]
    [InlineData(HomeworkStatus.Reviewed, " original ")]
    public async Task SubmitHomeworkAsync_ReplayedPhotosPreserveSubmissionAsync(HomeworkStatus status, string? comments)
    {
        var id = Guid.NewGuid();
        var path = $"uploads/homework/{id:D}/student-1/existing.jpg";
        var original = DateTimeOffset.UtcNow.AddHours(-2);
        var homework = new HomeworkModel { Id = id, StudentId = "student-1", Status = (int)status };
        var detail = new HomeworkDetailModel
        {
            HomeworkId = id, ImagePaths = [path], SubmissionComments = "original", SubmittedAt = original
        };
        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(id)).ReturnsAsync(homework);
        _mockDetailRepo.Setup(x => x.GetByHomeworkIdAsync(id)).ReturnsAsync(detail);

        (await _service.SubmitHomeworkAsync(id, "student-1", [path], comments)).Should().BeTrue();

        detail.SubmittedAt.Should().Be(original);
        detail.SubmissionComments.Should().Be("original");
        _mockDetailRepo.Verify(x => x.UpdateAsync(It.IsAny<HomeworkDetailModel>()), Times.Never);
        _mockLogRepo.Verify(x => x.AddAsync(It.IsAny<HomeworkProcessLogModel>()), Times.Never);
        _mockHomeworkRepo.Verify(x => x.UpdateAsync(It.IsAny<HomeworkModel>()), Times.Never);
    }

    [Fact]
    public async Task SubmitHomeworkAsync_ExistingPhotoWithNewCommentUpdatesSubmissionAsync()
    {
        var id = Guid.NewGuid();
        var path = $"uploads/homework/{id:D}/student-1/existing.jpg";
        var homework = new HomeworkModel { Id = id, StudentId = "student-1", Status = (int)HomeworkStatus.Submitted };
        var detail = new HomeworkDetailModel
        {
            HomeworkId = id, ImagePaths = [path], SubmissionComments = "original", SubmittedAt = DateTimeOffset.UtcNow
        };
        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(id)).ReturnsAsync(homework);
        _mockDetailRepo.Setup(x => x.GetByHomeworkIdAsync(id)).ReturnsAsync(detail);

        await _service.SubmitHomeworkAsync(id, "student-1", [path], " corrected ");

        detail.ImagePaths.Should().Equal(path);
        detail.SubmissionComments.Should().Be("corrected");
        _mockLogRepo.Verify(x => x.AddAsync(It.IsAny<HomeworkProcessLogModel>()), Times.Once);
    }

    [Fact]
    public async Task SubmitHomeworkAsync_SubmittedHomework_AppendsImagesAndPreservesStatus()
    {
        var homeworkId = Guid.NewGuid();
        var prefix = $"uploads/homework/{homeworkId:D}/student-1/";
        var homework = new HomeworkModel
        {
            Id = homeworkId,
            StudentId = "student-1",
            Status = (int)HomeworkStatus.Submitted
        };
        var detail = new HomeworkDetailModel
        {
            HomeworkId = homeworkId,
            ImagePaths = new List<string> { $"{prefix}existing.jpg" },
            SubmissionComments = "original"
        };

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(homework);
        _mockDetailRepo.Setup(x => x.GetByHomeworkIdAsync(homeworkId)).ReturnsAsync(detail);

        var result = await _service.SubmitHomeworkAsync(
            homeworkId,
            "student-1",
            new List<string> { $"{prefix}new.jpg" },
            null);

        result.Should().BeTrue();
        homework.Status.Should().Be((int)HomeworkStatus.Submitted);
        detail.ImagePaths.Should().Equal($"{prefix}existing.jpg", $"{prefix}new.jpg");
        detail.SubmissionComments.Should().Be("original");
        _mockLogRepo.Verify(x => x.AddAsync(It.Is<HomeworkProcessLogModel>(
            log => log.Details == "Homework submission updated")), Times.Once);
    }

    [Fact]
    public async Task SubmitHomeworkAsync_ReviewedHomework_AppendsImagesAndPreservesReview()
    {
        var homeworkId = Guid.NewGuid();
        var prefix = $"uploads/homework/{homeworkId:D}/student-1/";
        var reviewerId = Guid.NewGuid();
        var reviewedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        var homework = new HomeworkModel
        {
            Id = homeworkId,
            StudentId = "student-1",
            Status = (int)HomeworkStatus.Reviewed
        };
        var detail = new HomeworkDetailModel
        {
            HomeworkId = homeworkId,
            ImagePaths = new List<string> { $"{prefix}existing.jpg" },
            Score = 95,
            ReviewComments = "Great work",
            ReviewedBy = reviewerId,
            ReviewedAt = reviewedAt
        };

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(homework);
        _mockDetailRepo.Setup(x => x.GetByHomeworkIdAsync(homeworkId)).ReturnsAsync(detail);

        var result = await _service.SubmitHomeworkAsync(
            homeworkId,
            "student-1",
            new List<string> { $"{prefix}after-review.jpg" },
            null);

        result.Should().BeTrue();
        homework.Status.Should().Be((int)HomeworkStatus.Reviewed);
        detail.ImagePaths.Should().Equal($"{prefix}existing.jpg", $"{prefix}after-review.jpg");
        detail.Score.Should().Be(95);
        detail.ReviewComments.Should().Be("Great work");
        detail.ReviewedBy.Should().Be(reviewerId);
        detail.ReviewedAt.Should().Be(reviewedAt);
    }

    [Fact]
    public async Task SubmitHomeworkAsync_NineNewImages_AllowsThirtyTotal()
    {
        var homeworkId = Guid.NewGuid();
        var prefix = $"uploads/homework/{homeworkId:D}/student-1/";
        var homework = new HomeworkModel
        {
            Id = homeworkId,
            StudentId = "student-1",
            Status = (int)HomeworkStatus.Submitted
        };
        var detail = new HomeworkDetailModel
        {
            HomeworkId = homeworkId,
            ImagePaths = Enumerable.Range(0, 21).Select(i => $"{prefix}existing-{i}.jpg").ToList()
        };
        var newPaths = Enumerable.Range(0, 9).Select(i => $"{prefix}new-{i}.jpg").ToList();

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(homework);
        _mockDetailRepo.Setup(x => x.GetByHomeworkIdAsync(homeworkId)).ReturnsAsync(detail);

        var result = await _service.SubmitHomeworkAsync(homeworkId, "student-1", newPaths, null);

        result.Should().BeTrue();
        detail.ImagePaths.Should().HaveCount(30);
    }

    [Fact]
    public async Task SubmitHomeworkAsync_WhenTotalWouldExceedThirty_RejectsSubmission()
    {
        var homeworkId = Guid.NewGuid();
        var prefix = $"uploads/homework/{homeworkId:D}/student-1/";
        var homework = new HomeworkModel
        {
            Id = homeworkId,
            StudentId = "student-1",
            Status = (int)HomeworkStatus.Submitted
        };
        var detail = new HomeworkDetailModel
        {
            HomeworkId = homeworkId,
            ImagePaths = Enumerable.Range(0, 22).Select(i => $"{prefix}existing-{i}.jpg").ToList()
        };
        var newPaths = Enumerable.Range(0, 9).Select(i => $"{prefix}new-{i}.jpg").ToList();

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(homework);
        _mockDetailRepo.Setup(x => x.GetByHomeworkIdAsync(homeworkId)).ReturnsAsync(detail);

        var act = () => _service.SubmitHomeworkAsync(homeworkId, "student-1", newPaths, null);

        await act.Should().ThrowAsync<HomeworkValidationException>()
            .Where(error => error.ErrorCode == "HOMEWORK_INVALID_IMAGE_COUNT");
        detail.ImagePaths.Should().HaveCount(22);
        _mockUow.Verify(x => x.SaveChangesAsync(), Times.Never);
    }

    [Fact]
    public async Task SubmitHomeworkAsync_MoreThanNineNewImages_RejectsSubmission()
    {
        var homeworkId = Guid.NewGuid();
        var prefix = $"uploads/homework/{homeworkId:D}/student-1/";
        var homework = new HomeworkModel
        {
            Id = homeworkId,
            StudentId = "student-1",
            Status = (int)HomeworkStatus.Submitted
        };
        var newPaths = Enumerable.Range(0, 10).Select(i => $"{prefix}new-{i}.jpg").ToList();

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(homework);

        var act = () => _service.SubmitHomeworkAsync(homeworkId, "student-1", newPaths, null);

        await act.Should().ThrowAsync<HomeworkValidationException>()
            .Where(error => error.ErrorCode == "HOMEWORK_INVALID_IMAGE_COUNT");
        _mockDetailRepo.Verify(x => x.GetByHomeworkIdAsync(It.IsAny<Guid>()), Times.Never);
        _mockUow.Verify(x => x.SaveChangesAsync(), Times.Never);
    }

    [Fact]
    public async Task ReviewHomeworkAsync_SetsReviewedStatusAndLogs()
    {
        var homeworkId = Guid.NewGuid();
        var detail = new HomeworkDetailModel { HomeworkId = homeworkId };
        var homework = new HomeworkModel { Id = homeworkId, TeacherId = TeacherId, HomeworkType = HomeworkTypeConstants.Normal, Status = (int)HomeworkStatus.Submitted };

        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(homework);
        _mockDetailRepo.Setup(x => x.GetByHomeworkIdAsync(homeworkId)).ReturnsAsync(detail);

        var result = await _service.ReviewHomeworkAsync(homeworkId, TeacherId.ToString(), "Excellent work", 95);

        result.Should().BeTrue();
        homework.Status.Should().Be((int)HomeworkStatus.Reviewed);
        homework.UpdatedAt.Should().NotBeNull();
        detail.Score.Should().Be(95);
        detail.ReviewComments.Should().Be("Excellent work");
        _mockLogRepo.Verify(x => x.AddAsync(It.Is<HomeworkProcessLogModel>(
            log => log.Action == (int)ProcessAction.Reviewed)), Times.Once);
        _mockUow.Verify(x => x.SaveChangesAsync(), Times.Once);
    }
}
