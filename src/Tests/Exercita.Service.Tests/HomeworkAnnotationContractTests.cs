using FluentAssertions;
using Exercita.Service;

namespace Exercita.Service.Tests;

public class HomeworkAnnotationContractTests
{
    [Fact]
    public void AnnotationResponse_ExposesOnlyCurrentDocumentAndEditToken()
    {
        var propertyNames = typeof(HomeworkAnnotationViewResponse)
            .GetProperties()
            .Select(property => property.Name);

        propertyNames.Should().BeEquivalentTo(
            nameof(HomeworkAnnotationViewResponse.Id),
            nameof(HomeworkAnnotationViewResponse.SourceImagePath),
            nameof(HomeworkAnnotationViewResponse.EditToken),
            nameof(HomeworkAnnotationViewResponse.DocumentJson),
            nameof(HomeworkAnnotationViewResponse.UpdatedAt));
    }

    [Fact]
    public void AnnotationSaveRequest_DoesNotAcceptRevisionCountersOrHistoryMetadata()
    {
        var propertyNames = typeof(SaveHomeworkAnnotationHttpRequest)
            .GetProperties()
            .Select(property => property.Name);

        propertyNames.Should().BeEquivalentTo(
            nameof(SaveHomeworkAnnotationHttpRequest.SourceImagePath),
            nameof(SaveHomeworkAnnotationHttpRequest.DocumentJson),
            nameof(SaveHomeworkAnnotationHttpRequest.TeacherId),
            nameof(SaveHomeworkAnnotationHttpRequest.BaseEditToken));
    }
}
