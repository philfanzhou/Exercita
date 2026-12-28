using System.Text.Json;
using Exercita.Domain.Models;

namespace Exercita.Domain.Services;

public partial class HomeworkDomainService
{
    /// <summary>Largest accepted annotation document payload, in characters.</summary>
    private const int MaxDocumentJsonLength = 1_000_000;

    /// <summary>Largest number of annotation marks one document may carry.</summary>
    private const int MaxAnnotationMarkCount = 2000;

    public async Task<List<HomeworkAnnotationModel>> GetAnnotationsAsync(Guid homeworkId,
        CancellationToken cancellationToken = default)
    {
        if (_annotationRepository == null) return new List<HomeworkAnnotationModel>();
        return await _annotationRepository.GetByHomeworkIdAsync(homeworkId, cancellationToken);
    }

    public async Task<HomeworkAnnotationModel> SaveAnnotationAsync(
        Guid homeworkId,
        string sourceImagePath,
        string documentJson,
        Guid teacherId,
        Guid? baseEditToken,
        CancellationToken cancellationToken = default)
    {
        var repository = _annotationRepository
            ?? throw new InvalidOperationException("Annotation repository is not configured");
        var homework = await _homework.GetByIdAsync(homeworkId, cancellationToken)
            ?? throw new HomeworkValidationException("HOMEWORK_NOT_FOUND", "作业不存在");
        if (teacherId == Guid.Empty)
            throw new HomeworkValidationException("HOMEWORK_FORBIDDEN", "无法识别批改教师");
        if (homework.HomeworkType != HomeworkTypeConstants.Normal)
            throw NotNormalTypeError();
        if (homework.Status is not ((int)HomeworkStatus.Submitted) and not ((int)HomeworkStatus.Reviewed))
            throw new HomeworkValidationException("HOMEWORK_INVALID_STATUS", "只有已提交作业可以添加批注");

        var detail = await _details.GetByHomeworkIdNoTrackingAsync(homeworkId, cancellationToken)
            ?? throw DetailNotFoundError();
        var normalizedSource = sourceImagePath.Trim();
        if (!detail.ImagePaths.Contains(normalizedSource, StringComparer.Ordinal))
            throw new HomeworkValidationException("HOMEWORK_INVALID_IMAGE_PATH", "批注原图不属于该作业");
        ValidateDocument(documentJson);

        var annotation = await repository.GetByHomeworkAndSourceAsync(homeworkId, normalizedSource, cancellationToken);
        var now = DateTimeOffset.UtcNow;
        if (annotation == null)
        {
            if (baseEditToken.HasValue)
                throw AnnotationConflictError();
            annotation = new HomeworkAnnotationModel
            {
                Id = Guid.NewGuid(),
                HomeworkId = homeworkId,
                SourceImagePath = normalizedSource,
                DocumentJson = documentJson,
                EditToken = Guid.NewGuid(),
                UpdatedBy = teacherId,
                CreatedAt = now,
                UpdatedAt = now
            };
            await repository.AddAsync(annotation, cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return annotation;
        }

        if (!baseEditToken.HasValue || annotation.EditToken != baseEditToken.Value)
        {
            throw AnnotationConflictError();
        }

        var expectedEditToken = annotation.EditToken;
        annotation.DocumentJson = documentJson;
        annotation.EditToken = Guid.NewGuid();
        annotation.UpdatedBy = teacherId;
        annotation.UpdatedAt = now;
        if (!await repository.TryUpdateAsync(annotation, expectedEditToken, cancellationToken))
            throw AnnotationConflictError();
        return annotation;
    }

    private static void ValidateDocument(string documentJson)
    {
        if (string.IsNullOrWhiteSpace(documentJson) || documentJson.Length > MaxDocumentJsonLength)
            throw new HomeworkValidationException("HOMEWORK_INVALID_ANNOTATION", "批注数据为空或过大");
        try
        {
            using var document = JsonDocument.Parse(documentJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("marks", out var marks)
                || marks.ValueKind != JsonValueKind.Array
                || marks.GetArrayLength() > MaxAnnotationMarkCount)
                throw InvalidAnnotationFormatError();
        }
        catch (JsonException)
        {
            throw InvalidAnnotationFormatError();
        }
    }
}
