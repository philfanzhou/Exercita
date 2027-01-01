using System.Net.Http.Json;
using Exercita.Host;
using Exercita.Database;

internal sealed class DeletionFixture(HttpMessageHandler handler) : IAssignmentDeletion
{
    public async Task DeleteAttachmentsAsync(Guid homework, string student, string[] paths, CancellationToken ct)
    {
        using var client = new HttpClient(handler, false);
        using var result = await client.PostAsJsonAsync("http://fixture/delete",
            new { homeworkId = homework, studentId = student, imagePaths = paths }, ct);
        result.EnsureSuccessStatusCode();
    }
}

internal sealed class PhotoFixture(IHttpClientFactory clients) : IHomeworkPhotos
{
    public async Task<HttpResponseMessage> OpenAsync(string key, CancellationToken ct)
    {
        using var client = clients.CreateClient("photo");
        return await client.GetAsync("https://fixture.invalid/" + key, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    public Task<Guid> SaveAsync(Guid homework, string student, byte[] photo, CancellationToken ct) =>
        throw new NotSupportedException();
    public Task DeleteAsync(Guid homework, string student, string[] paths, CancellationToken ct) =>
        throw new NotSupportedException();
}
