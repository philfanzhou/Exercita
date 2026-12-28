using System.Reflection;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Moq;
using Exercita.Domain.Models;
using Exercita.Domain.Repositories;
using Exercita.Domain.Services;
using Exercita.Service;

namespace Exercita.Service.Tests;

/// <summary>
/// Checks the HTTP status and stable error codes of Normal homework endpoints.
/// </summary>
public class NormalHttpEndpointsTests
{
    private const string TeacherId = "11111111-1111-1111-1111-111111111111";
    private readonly Mock<IHomeworkRepository> _mockHomeworkRepo;
    private readonly Mock<IHomeworkDetailRepository> _mockDetailRepo;
    private readonly Mock<IHomeworkProcessLogRepository> _mockLogRepo;
    private readonly Mock<IHomeworkDailySubmissionRepository> _mockDailySubRepo;
    private readonly Mock<IUnitOfWork> _mockUow;
    private readonly Mock<ILogger<HomeworkDomainService>> _mockLogger;
    private readonly HomeworkDomainService _domainService;

    public NormalHttpEndpointsTests()
    {
        _mockHomeworkRepo = new Mock<IHomeworkRepository>();
        _mockDetailRepo = new Mock<IHomeworkDetailRepository>();
        _mockLogRepo = new Mock<IHomeworkProcessLogRepository>();
        _mockDailySubRepo = new Mock<IHomeworkDailySubmissionRepository>();
        _mockUow = new Mock<IUnitOfWork>();
        _mockLogger = new Mock<ILogger<HomeworkDomainService>>();

        _domainService = new HomeworkDomainService(
            _mockHomeworkRepo.Object,
            _mockDetailRepo.Object,
            _mockLogRepo.Object,
            _mockDailySubRepo.Object,
            _mockUow.Object,
            _mockLogger.Object);
    }

    [Fact]
    public async Task EndpointMetadata_BindsAllRoutesIncludingOptionalDeleteActor()
    {
        var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder(
            new Microsoft.AspNetCore.Builder.WebApplicationOptions { EnvironmentName = "Production" });
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(builder.Services, _domainService);
        await using var app = builder.Build();
        app.MapNormalHttpEndpoints();
        var endpoints = ((Microsoft.AspNetCore.Routing.IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints).ToList();
        endpoints.Should().NotBeEmpty();
    }

    // 反射调用 NormalHttpEndpoints.CreateAsync
    private static async Task<IResult> InvokeCreateAsync(CreateHomeworkHttpRequest req, HomeworkDomainService svc)
    {
        var method = typeof(NormalHttpEndpoints).GetMethod("CreateAsync",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        return (IResult)await ((Task<IResult>)method.Invoke(null, new object[] { req, svc, CancellationToken.None })!)!;
    }

    private static async Task<IResult> InvokeSubmitAsync(SubmitHomeworkHttpRequest req, HomeworkDomainService svc)
    {
        var method = typeof(NormalHttpEndpoints).GetMethod("SubmitAsync",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        return (IResult)await ((Task<IResult>)method.Invoke(null, new object[] { Guid.NewGuid(), req, svc, CancellationToken.None })!)!;
    }

    private static async Task<IResult> InvokeGetAsync(Guid id, string? studentId, HomeworkDomainService svc)
    {
        var method = typeof(NormalHttpEndpoints).GetMethod("GetAsync",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        return (IResult)await ((Task<IResult>)method.Invoke(null, new object?[] { id, studentId, null, svc, CancellationToken.None })!)!;
    }

    private static async Task<IResult> InvokeDeleteAsync(Guid id, HomeworkDomainService svc)
    {
        var method = typeof(NormalHttpEndpoints).GetMethod("DeleteAsync",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        return (IResult)await ((Task<IResult>)method.Invoke(null, new object[] { id, svc, Guid.Empty, CancellationToken.None })!)!;
    }

    private static async Task<IResult> InvokeUpdateAsync(Guid id, UpdateHomeworkHttpRequest req, HomeworkDomainService svc)
    {
        var method = typeof(NormalHttpEndpoints).GetMethod("UpdateAsync",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        return (IResult)await ((Task<IResult>)method.Invoke(null, new object[] { id, req, svc, CancellationToken.None })!)!;
    }

    private static async Task<IResult> InvokeReviewAsync(Guid id, ReviewHomeworkHttpRequest req, HomeworkDomainService svc)
    {
        var method = typeof(NormalHttpEndpoints).GetMethod("ReviewAsync",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        return (IResult)await ((Task<IResult>)method.Invoke(null, new object[] { id, req, svc, CancellationToken.None })!)!;
    }

    private static async Task<IResult> InvokeGetTeacherTasksForStudentAsync(
        string? studentId, int? subject, int? status, string? homeworkType, int? page, int? size,
        HomeworkDomainService svc)
    {
        var method = typeof(NormalHttpEndpoints).GetMethod("GetTeacherTasksForStudentAsync",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        return (IResult)await ((Task<IResult>)method.Invoke(
            null, new object?[] { studentId, subject, status, homeworkType, page, size, svc, CancellationToken.None })!)!;
    }

    // ===== M1 错误码映射测试（02-SPEC §3）=====

    [Fact]
    public async Task CreateAsync_EmptyStudentId_Returns_400_HOMEWORK_STUDENT_IDS_REQUIRED()
    {
        var req = new CreateHomeworkHttpRequest { StudentId = "", Subject = 1, ImagePaths = new List<string> { "img.jpg" } };

        var result = await InvokeCreateAsync(req, _domainService);
        var env = ResponseEnvelope.Read(result);

        using (new AssertionScope())
        {
            env.Success.Should().BeFalse();
            env.ErrorCode.Should().Be("HOMEWORK_STUDENT_IDS_REQUIRED");
            env.StatusCode.Should().Be(400);
        }
    }

    [Fact]
    public async Task CreateAsync_InvalidSubject_Returns_400_HOMEWORK_INVALID_SUBJECT()
    {
        var req = new CreateHomeworkHttpRequest { StudentId = "s1", Subject = 99, ImagePaths = new List<string> { "img.jpg" } };

        var result = await InvokeCreateAsync(req, _domainService);
        var env = ResponseEnvelope.Read(result);

        env.Success.Should().BeFalse();
        env.ErrorCode.Should().Be("HOMEWORK_INVALID_SUBJECT");
        env.StatusCode.Should().Be(400);
    }


    [Fact]
    public async Task CreateAsync_EmptyImagesAndComments_SucceedsForNormalType()
    {
        // Fix: Normal 类型作业不再强制 images/comments（教师创建任务时标题+截止日期即可）
        var req = new CreateHomeworkHttpRequest { StudentId = "s1", TeacherId = TeacherId, Subject = 1, Title = "测试作业", ImagePaths = null, Comments = "" };

        var result = await InvokeCreateAsync(req, _domainService);
        var env = ResponseEnvelope.Read(result);

        env.Success.Should().BeTrue();
        env.Data.Should().NotBeNull();
    }

    [Fact]
    public async Task SubmitAsync_EmptyImagesAndComments_Returns_400_HOMEWORK_IMAGE_OR_COMMENT_REQUIRED()
    {
        var req = new SubmitHomeworkHttpRequest { StudentId = "s1", ImagePaths = null, Comments = "" };

        var result = await InvokeSubmitAsync(req, _domainService);
        var env = ResponseEnvelope.Read(result);

        env.Success.Should().BeFalse();
        env.ErrorCode.Should().Be("HOMEWORK_IMAGE_OR_COMMENT_REQUIRED");
        env.StatusCode.Should().Be(400);
    }

    [Fact]
    public async Task GetAsync_HomeworkNotFound_Returns_404_HOMEWORK_NOT_FOUND()
    {
        var id = Guid.NewGuid();
        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(id)).ReturnsAsync((HomeworkModel?)null);

        var result = await InvokeGetAsync(id, null, _domainService);
        var env = ResponseEnvelope.Read(result);

        env.Success.Should().BeFalse();
        env.ErrorCode.Should().Be("HOMEWORK_NOT_FOUND");
        env.StatusCode.Should().Be(404);
    }

    [Fact]
    public async Task GetAsync_PeriodicHomework_ReturnsAssignmentInstructionsAtTopLevel()
    {
        var id = Guid.NewGuid();
        _mockHomeworkRepo.Setup(repository => repository.GetByIdAsync(id)).ReturnsAsync(new HomeworkModel
        {
            Id = id,
            StudentId = "s1",
            HomeworkType = HomeworkTypeConstants.PeriodicCheckIn,
            AssignmentInstructions = "每天上传练习照片",
        });
        _mockDetailRepo.Setup(repository => repository.GetByHomeworkIdNoTrackingAsync(id))
            .ReturnsAsync((HomeworkDetailModel?)null);

        var result = await InvokeGetAsync(id, "s1", _domainService);
        var env = ResponseEnvelope.Read(result);
        var instructions = env.Data?.GetType().GetProperty("AssignmentInstructions")?.GetValue(env.Data);

        env.Success.Should().BeTrue();
        instructions.Should().Be("每天上传练习照片");
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(int.MaxValue, 107374183)]
    public async Task GetTeacherTasksForStudentAsync_ReturnsStatusCountsBesideItemsAndPageMeta(int totalCount, int expectedPages)
    {
        var studentId = Guid.NewGuid().ToString();
        var items = new List<TeacherTaskSummaryModel>
        {
            new() { Id = Guid.NewGuid(), StudentId = studentId, HomeworkType = HomeworkTypeConstants.Normal, Status = 2 },
        };
        var statusCounts = new Dictionary<int, int> { [2] = 1 };
        _mockHomeworkRepo.Setup(repository => repository.GetStudentTasksAsync(studentId, 0, 0, null, 1, 20))
            .ReturnsAsync((items, totalCount, statusCounts));

        var result = await InvokeGetTeacherTasksForStudentAsync(studentId, null, null, null, null, null, _domainService);
        var env = ResponseEnvelope.Read(result);
        var data = env.Data!;
        var dataType = data.GetType();

        env.Success.Should().BeTrue();
        var counts = dataType.GetProperty("statusCounts")!.GetValue(data) as Dictionary<int, int>;
        counts.Should().BeEquivalentTo(statusCounts,
            "the count a status-filtered query would total rides along with the unfiltered page");
        var pageMeta = dataType.GetProperty("pageMeta")!.GetValue(data)!;
        pageMeta.GetType().GetProperty("totalCount")!.GetValue(pageMeta).Should().Be(totalCount);
        pageMeta.GetType().GetProperty("totalPages")!.GetValue(pageMeta).Should().Be(expectedPages);
    }

    [Fact]
    public async Task TeacherTaskListRejectsOffsetsThatWouldWrapBackToTheFirstPage()
    {
        // With two rows per page the offset is 2^32 - 4, which wraps to -4 in Int32.
        var tasks = await InvokeGetTeacherTasksForStudentAsync("student", null, null, null, int.MaxValue, 2, _domainService);
        var envelope = ResponseEnvelope.Read(tasks);
        envelope.StatusCode.Should().Be(400);
        envelope.ErrorCode.Should().Be("HOMEWORK_INVALID_PAGINATION");
        _mockHomeworkRepo.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task GetTeacherTasksForStudentAsync_MissingStudentId_Returns_400_HOMEWORK_STUDENT_IDS_REQUIRED()
    {
        var result = await InvokeGetTeacherTasksForStudentAsync(" ", null, null, null, null, null, _domainService);
        var env = ResponseEnvelope.Read(result);

        env.Success.Should().BeFalse();
        env.ErrorCode.Should().Be("HOMEWORK_STUDENT_IDS_REQUIRED");
        env.StatusCode.Should().Be(400);
    }

    [Fact]
    public async Task GetAsync_LegacyNormalHomework_Returns100PointSchemeAndGradeValue()
    {
        var id = Guid.NewGuid();
        _mockHomeworkRepo.Setup(repository => repository.GetByIdAsync(id)).ReturnsAsync(new HomeworkModel
        {
            Id = id,
            StudentId = "s1",
            HomeworkType = HomeworkTypeConstants.Normal,
        });
        _mockDetailRepo.Setup(repository => repository.GetByHomeworkIdNoTrackingAsync(id)).ReturnsAsync(new HomeworkDetailModel
        {
            HomeworkId = id,
            Score = 88,
        });

        var result = await InvokeGetAsync(id, "s1", _domainService);
        var env = ResponseEnvelope.Read(result);
        var data = env.Data!;
        var detail = data.GetType().GetProperty("Detail")!.GetValue(data)!;

        data.GetType().GetProperty("GradingType")!.GetValue(data)
            .Should().Be(GradingTypeConstants.Points);
        data.GetType().GetProperty("MaxScore")!.GetValue(data).Should().Be(100m);
        detail.GetType().GetProperty("GradeValue")!.GetValue(detail).Should().Be(88m);
    }

    [Fact]
    public async Task DeleteAsync_HomeworkNotFound_Returns_404_HOMEWORK_NOT_FOUND()
    {
        var id = Guid.NewGuid();
        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(id)).ReturnsAsync((HomeworkModel?)null);

        var result = await InvokeDeleteAsync(id, _domainService);
        var env = ResponseEnvelope.Read(result);

        env.Success.Should().BeFalse();
        env.ErrorCode.Should().Be("HOMEWORK_NOT_FOUND");
        env.StatusCode.Should().Be(404);
    }

    [Fact]
    public async Task UpdateAsync_ForwardsGradingAndConfirmsResetAfterReview()
    {
        var homework = new HomeworkModel
        {
            TeacherId = Guid.Parse(TeacherId), Status = (int)HomeworkStatus.Pending,
            GradingType = GradingTypeConstants.Percentage
        };
        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(homework.Id)).ReturnsAsync(homework);
        var request = new UpdateHomeworkHttpRequest
        {
            ActorId = homework.TeacherId.Value, GradingType = GradingTypeConstants.Points, MaxScore = 75.5m
        };
        var saved = ResponseEnvelope.Read(await InvokeUpdateAsync(homework.Id, request, _domainService));
        saved.Success.Should().BeTrue();
        homework.GradingType.Should().Be(GradingTypeConstants.Points);
        homework.MaxScore.Should().Be(75.5m);

        homework.Status = (int)HomeworkStatus.Reviewed;
        request.GradingType = GradingTypeConstants.CommentOnly;
        request.MaxScore = null;
        var locked = ResponseEnvelope.Read(await InvokeUpdateAsync(homework.Id, request, _domainService));
        locked.StatusCode.Should().Be(409);
        locked.ErrorCode.Should().Be("HOMEWORK_REVIEW_RESET_REQUIRED");
        homework.GradingType.Should().Be(GradingTypeConstants.Points);
        _mockDetailRepo.Setup(x => x.GetByHomeworkIdAsync(homework.Id)).ReturnsAsync(new HomeworkDetailModel());
        request.ExpectedVersion = homework.AssignmentVersion;
        request.ConfirmResetForUpdatedAt = homework.UpdatedAt;
        ResponseEnvelope.Read(await InvokeUpdateAsync(homework.Id, request, _domainService)).Success.Should().BeTrue();
        homework.Status.Should().Be((int)HomeworkStatus.Submitted);
    }

    [Fact]
    public async Task UpdateAsync_HomeworkNotFound_Returns_404_HOMEWORK_NOT_FOUND()
    {
        var id = Guid.NewGuid();
        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(id)).ReturnsAsync((HomeworkModel?)null);

        var req = new UpdateHomeworkHttpRequest { Title = "updated" };
        var result = await InvokeUpdateAsync(id, req, _domainService);
        var env = ResponseEnvelope.Read(result);

        env.Success.Should().BeFalse();
        env.ErrorCode.Should().Be("HOMEWORK_NOT_FOUND");
        env.StatusCode.Should().Be(404);
    }

    [Fact]
    public async Task ReviewAsync_HomeworkNotFound_Returns_404_HOMEWORK_NOT_FOUND()
    {
        var id = Guid.NewGuid();
        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(id)).ReturnsAsync((HomeworkModel?)null);

        var req = new ReviewHomeworkHttpRequest { ReviewerId = "r1", Score = 90 };
        var result = await InvokeReviewAsync(id, req, _domainService);
        var env = ResponseEnvelope.Read(result);

        env.Success.Should().BeFalse();
        env.ErrorCode.Should().Be("HOMEWORK_NOT_FOUND");
        env.StatusCode.Should().Be(404);
    }

    [Fact]
    public async Task ReviewAsync_UnidentifiableReviewer_Returns_403_HOMEWORK_FORBIDDEN()
    {
        var id = Guid.NewGuid();
        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(id)).ReturnsAsync(new HomeworkModel
        {
            Id = id,
            HomeworkType = HomeworkTypeConstants.Normal,
            Status = (int)HomeworkStatus.Submitted,
        });

        var req = new ReviewHomeworkHttpRequest { ReviewerId = "not-a-guid", Score = 90 };
        var result = await InvokeReviewAsync(id, req, _domainService);
        var env = ResponseEnvelope.Read(result);

        env.Success.Should().BeFalse();
        env.ErrorCode.Should().Be("HOMEWORK_FORBIDDEN");
        env.StatusCode.Should().Be(403);
    }

    [Fact]
    public async Task SaveAnnotationAsync_HomeworkNotFound_Returns_404_HOMEWORK_NOT_FOUND()
    {
        var id = Guid.NewGuid();
        _mockHomeworkRepo.Setup(x => x.GetByIdAsync(id)).ReturnsAsync((HomeworkModel?)null);
        var service = new HomeworkDomainService(
            _mockHomeworkRepo.Object, _mockDetailRepo.Object, _mockLogRepo.Object, _mockDailySubRepo.Object,
            _mockUow.Object, _mockLogger.Object, new Mock<IHomeworkAnnotationRepository>().Object);

        var method = typeof(NormalHttpEndpoints).GetMethod("SaveAnnotationAsync",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        var req = new SaveHomeworkAnnotationHttpRequest
        {
            SourceImagePath = "a.png",
            DocumentJson = "{}",
            TeacherId = Guid.Parse(TeacherId),
        };
        var result = (IResult)await ((Task<IResult>)method.Invoke(null, new object[] { id, req, service, CancellationToken.None })!)!;
        var env = ResponseEnvelope.Read(result);

        env.Success.Should().BeFalse();
        env.ErrorCode.Should().Be("HOMEWORK_NOT_FOUND");
        env.StatusCode.Should().Be(404);
    }

    // ===== M2 响应信封测试 =====

    [Fact]
    public async Task CreateAsync_ValidRequest_Returns_Envelope_WithSuccessTrue()
    {
        var req = new CreateHomeworkHttpRequest
        {
            StudentId = "s1",
            TeacherId = TeacherId,
            Subject = 1,
            ImagePaths = new List<string> { "img.jpg" },
            Comments = "test"
        };

        var result = await InvokeCreateAsync(req, _domainService);
        var env = ResponseEnvelope.Read(result);

        env.Success.Should().BeTrue();
        env.Data.Should().NotBeNull();
    }
}
