using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Exercita.Domain.Models;
using Exercita.Domain.Repositories;
using Exercita.Domain.Services;

namespace Exercita.Domain.Tests;

public class HomeworkAnnotationDomainServiceTests
{
    private readonly Mock<IHomeworkRepository> _homeworks = new();
    private readonly Mock<IHomeworkDetailRepository> _details = new();
    private readonly Mock<IHomeworkProcessLogRepository> _logs = new();
    private readonly Mock<IHomeworkDailySubmissionRepository> _daily = new();
    private readonly Mock<IHomeworkAnnotationRepository> _annotations = new();
    private readonly Mock<IUnitOfWork> _unitOfWork = new();
    private readonly HomeworkDomainService _service;

    public HomeworkAnnotationDomainServiceTests()
    {
        _service = new HomeworkDomainService(
            _homeworks.Object, _details.Object, _logs.Object, _daily.Object,
            _unitOfWork.Object, Mock.Of<ILogger<HomeworkDomainService>>(), _annotations.Object);
    }

    [Fact]
    public async Task SaveAnnotation_FirstSave_PreservesSourceAndStoresCurrentDocument()
    {
        var fixture = SetupHomework(HomeworkStatus.Submitted);
        _annotations.Setup(x => x.GetByHomeworkAndSourceAsync(fixture.HomeworkId, fixture.SourcePath))
            .ReturnsAsync((HomeworkAnnotationModel?)null);

        var result = await _service.SaveAnnotationAsync(
            fixture.HomeworkId, fixture.SourcePath, Document(), fixture.TeacherId, null);

        result.DocumentJson.Should().Be(Document());
        result.EditToken.Should().NotBeEmpty();
        result.UpdatedBy.Should().Be(fixture.TeacherId);
        _annotations.Verify(x => x.AddAsync(It.Is<HomeworkAnnotationModel>(annotation =>
            annotation.HomeworkId == fixture.HomeworkId
            && annotation.SourceImagePath == fixture.SourcePath
            && annotation.DocumentJson == Document())), Times.Once);
        _details.Verify(x => x.UpdateAsync(It.IsAny<HomeworkDetailModel>()), Times.Never);
        _unitOfWork.Verify(x => x.SaveChangesAsync(), Times.Once);
    }

    [Fact]
    public async Task SaveAnnotation_ReviewedHomework_IsAllowed()
    {
        var fixture = SetupHomework(HomeworkStatus.Reviewed);
        _annotations.Setup(x => x.GetByHomeworkAndSourceAsync(fixture.HomeworkId, fixture.SourcePath))
            .ReturnsAsync((HomeworkAnnotationModel?)null);

        var result = await _service.SaveAnnotationAsync(
            fixture.HomeworkId, fixture.SourcePath, Document(), fixture.TeacherId, null);

        result.DocumentJson.Should().Be(Document());
    }

    [Fact]
    public async Task SaveAnnotation_DifferentTeacher_IsAllowedAndRecordsActualEditor()
    {
        var fixture = SetupHomework(HomeworkStatus.Submitted);
        var editingTeacherId = Guid.NewGuid();
        _annotations.Setup(x => x.GetByHomeworkAndSourceAsync(fixture.HomeworkId, fixture.SourcePath))
            .ReturnsAsync((HomeworkAnnotationModel?)null);

        var result = await _service.SaveAnnotationAsync(
            fixture.HomeworkId, fixture.SourcePath, Document(), editingTeacherId, null);

        result.UpdatedBy.Should().Be(editingTeacherId);
        result.UpdatedBy.Should().NotBe(fixture.TeacherId);
        _annotations.Verify(x => x.AddAsync(It.Is<HomeworkAnnotationModel>(annotation =>
            annotation.UpdatedBy == editingTeacherId)), Times.Once);
    }

    [Fact]
    public async Task SaveAnnotation_ExistingDocument_ReplacesCurrentDataWithoutCountingSaves()
    {
        var fixture = SetupHomework(HomeworkStatus.Submitted);
        var currentToken = Guid.NewGuid();
        _annotations.Setup(x => x.GetByHomeworkAndSourceAsync(fixture.HomeworkId, fixture.SourcePath))
            .ReturnsAsync(new HomeworkAnnotationModel
            {
                Id = Guid.NewGuid(),
                HomeworkId = fixture.HomeworkId,
                SourceImagePath = fixture.SourcePath,
                EditToken = currentToken,
                DocumentJson = "{\"version\":1,\"marks\":[]}"
            });
        _annotations.Setup(x => x.TryUpdateAsync(It.IsAny<HomeworkAnnotationModel>(), currentToken))
            .ReturnsAsync(true);

        var result = await _service.SaveAnnotationAsync(
            fixture.HomeworkId, fixture.SourcePath, Document(), fixture.TeacherId, currentToken);

        result.DocumentJson.Should().Be(Document());
        result.EditToken.Should().NotBe(currentToken);
        _annotations.Verify(x => x.TryUpdateAsync(It.Is<HomeworkAnnotationModel>(annotation =>
            annotation.DocumentJson == Document() && annotation.UpdatedBy == fixture.TeacherId), currentToken), Times.Once);
        _unitOfWork.Verify(x => x.SaveChangesAsync(), Times.Never);
    }

    [Fact]
    public async Task SaveAnnotation_StaleEditToken_RejectsWithoutWriting()
    {
        var fixture = SetupHomework(HomeworkStatus.Submitted);
        _annotations.Setup(x => x.GetByHomeworkAndSourceAsync(fixture.HomeworkId, fixture.SourcePath))
            .ReturnsAsync(new HomeworkAnnotationModel
            {
                Id = Guid.NewGuid(),
                HomeworkId = fixture.HomeworkId,
                SourceImagePath = fixture.SourcePath,
                EditToken = Guid.NewGuid()
            });

        var action = () => _service.SaveAnnotationAsync(
            fixture.HomeworkId, fixture.SourcePath, Document(), fixture.TeacherId, Guid.NewGuid());

        (await action.Should().ThrowAsync<HomeworkValidationException>())
            .Which.ErrorCode.Should().Be("HOMEWORK_ANNOTATION_CONFLICT");
        _annotations.Verify(
            x => x.TryUpdateAsync(It.IsAny<HomeworkAnnotationModel>(), It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task SaveAnnotation_ConcurrentUpdate_RejectsWhenTokenWasAlreadyConsumed()
    {
        var fixture = SetupHomework(HomeworkStatus.Submitted);
        var currentToken = Guid.NewGuid();
        _annotations.Setup(x => x.GetByHomeworkAndSourceAsync(fixture.HomeworkId, fixture.SourcePath))
            .ReturnsAsync(new HomeworkAnnotationModel
            {
                Id = Guid.NewGuid(),
                HomeworkId = fixture.HomeworkId,
                SourceImagePath = fixture.SourcePath,
                EditToken = currentToken
            });
        _annotations.Setup(x => x.TryUpdateAsync(It.IsAny<HomeworkAnnotationModel>(), currentToken))
            .ReturnsAsync(false);

        var action = () => _service.SaveAnnotationAsync(
            fixture.HomeworkId, fixture.SourcePath, Document(), fixture.TeacherId, currentToken);

        (await action.Should().ThrowAsync<HomeworkValidationException>())
            .Which.ErrorCode.Should().Be("HOMEWORK_ANNOTATION_CONFLICT");
    }

    [Fact]
    public async Task SaveAnnotation_SourceImageOutsideSubmission_IsRejected()
    {
        var fixture = SetupHomework(HomeworkStatus.Submitted);

        var action = () => _service.SaveAnnotationAsync(
            fixture.HomeworkId, "uploads/homework/other.jpg",
            Document(), fixture.TeacherId, null);

        (await action.Should().ThrowAsync<HomeworkValidationException>())
            .Which.ErrorCode.Should().Be("HOMEWORK_INVALID_IMAGE_PATH");
    }

    [Fact]
    public async Task EditorRetainsOnlyUnchangedVerifiedBatches()
    {
        var fixture = SetupHomework(HomeworkStatus.Reviewed);
        var current = new HomeworkAnnotationModel
        {
            Id = Guid.NewGuid(), HomeworkId = fixture.HomeworkId, SourceImagePath = fixture.SourcePath,
            EditToken = Guid.NewGuid(), DocumentJson = """
            {"version":1,"marks":[{"batchId":"a","x":0.1},{"batchId":"b","x":0.2},{"batchId":"c"}],
             "reviewEvidence":[{"batchId":"a","ref":"1"},{"batchId":"b","ref":"2"},{"batchId":"c","ref":"3"}]}
            """
        };
        _annotations.Setup(x => x.GetByHomeworkAndSourceAsync(fixture.HomeworkId, fixture.SourcePath)).ReturnsAsync(current);
        _annotations.Setup(x => x.TryUpdateAsync(It.IsAny<HomeworkAnnotationModel>(), It.IsAny<Guid>())).ReturnsAsync(true);
        var saved = await _service.SaveAnnotationAsync(fixture.HomeworkId, fixture.SourcePath, """
            {"version":1,"marks":[{"x":0.1,"batchId":"a"},{"batchId":"b","x":0.9}],
             "reviewEvidence":[{"batchId":"a","ref":"spoof"}]}
            """, fixture.TeacherId, current.EditToken);
        using var doc = System.Text.Json.JsonDocument.Parse(saved.DocumentJson);
        var retained = doc.RootElement.GetProperty("reviewEvidence");
        retained.GetArrayLength().Should().Be(1);
        retained[0].GetProperty("ref").GetString().Should().Be("1");
    }

    private Fixture SetupHomework(HomeworkStatus status)
    {
        var homeworkId = Guid.NewGuid();
        var teacherId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var sourcePath = $"uploads/homework/{homeworkId:D}/{studentId:D}/source.jpg";
        _homeworks.Setup(x => x.GetByIdAsync(homeworkId)).ReturnsAsync(new HomeworkModel
        {
            Id = homeworkId,
            StudentId = studentId.ToString(),
            TeacherId = teacherId,
            HomeworkType = HomeworkTypeConstants.Normal,
            Status = (int)status
        });
        _details.Setup(x => x.GetByHomeworkIdNoTrackingAsync(homeworkId)).ReturnsAsync(new HomeworkDetailModel
        {
            Id = Guid.NewGuid(),
            HomeworkId = homeworkId,
            ImagePaths = new List<string> { sourcePath }
        });
        return new Fixture(homeworkId, teacherId, studentId, sourcePath);
    }

    private static string Document()
        => "{\"version\":1,\"marks\":[{\"id\":\"m1\",\"batchId\":\"b1\",\"type\":\"check\"}]}";

    private sealed record Fixture(Guid HomeworkId, Guid TeacherId, Guid StudentId, string SourcePath);
}
