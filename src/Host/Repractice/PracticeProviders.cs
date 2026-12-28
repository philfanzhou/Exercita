using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Exercita.Host.Worksheets;
using static Exercita.Domain.Models.Practice;

namespace Exercita.Host.Repractice;

public sealed class PracticeProviders(IHttpClientFactory clients, IConfiguration config, WorksheetRenderer renderer)
{
    public bool LayoutEnabled => config["Repractice:CatalogLayoutKey"] is { Length: >= 32 } key &&
        !string.IsNullOrWhiteSpace(key) && key != config["Repractice:CatalogKey"];

    /// <summary>Deadline for streaming one practice photo from Student to the client.</summary>
    public TimeSpan PhotoCopyTimeout => config.GetValue<double?>("Repractice:PhotoCopyTimeoutSeconds")
        is { } seconds && seconds > 0 ? TimeSpan.FromSeconds(seconds) : TimeSpan.FromSeconds(30);

    private string Required(string key) => config["Repractice:" + key] is { Length: > 0 } value
        ? value : throw new InvalidOperationException($"Missing Repractice:{key}");

    private async Task<HttpResponseMessage> CallAsync(string service, string path, object? body, CancellationToken ct,
        bool writeLayout = false, bool streamResponse = false)
    {
        using var client = clients.CreateClient("practice");
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post,
            Required(service + "Url").TrimEnd('/') + path);
        if (body != null) request.Content = body as HttpContent ?? JsonContent.Create(body);
        if (service == "Emenda") request.Headers.Add("X-Emenda-Api-Key", Required("EmendaKey"));
        else if (service == "Catalog" && writeLayout) request.Headers.Add("X-Worksheet-Layout", Required("CatalogLayoutKey"));
        else if (service == "Catalog") request.Headers.Add("X-Worksheet-Reader", Required("CatalogKey"));
        else request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Required(service + "Key"));
        var response = await client.SendAsync(request,
            streamResponse ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, ct);
        if (response.IsSuccessStatusCode) return response;
        response.Dispose();
        throw new HttpRequestException("Repractice dependency rejected the request.");
    }

    private sealed record Slice(List<Source> Items, Guid? After);
    public async Task<List<Source>> SourcesAsync(string studentId, int[] subjects, CancellationToken ct,
        Guid[]? questionIds = null, Guid? examId = null)
    {
        var result = new List<Source>();
        Guid? after = null;
        do
        {
            using var response = await CallAsync("Emenda", "/api/repractice/sources",
                new { studentId, subjects, after, questionIds, examId }, ct);
            var page = await response.Content.ReadFromJsonAsync<Slice>(ct) ?? throw new InvalidDataException();
            if (page.Items.Any(x => x.StudentId != studentId || !subjects.Contains(x.Subject))
                || page.After.HasValue && page.After == after) throw new InvalidDataException();
            result.AddRange(page.Items);
            after = page.After;
        } while (after != null);
        return result;
    }

    private sealed record CatalogRow(Guid Id, Question? Question);
    private sealed record CatalogResponse(bool Success, CatalogRow[] Data);
    public async Task<Dictionary<Guid, Question>> CatalogAsync(IEnumerable<Guid> keys, CancellationToken ct)
    {
        var result = new Dictionary<Guid, Question>();
        foreach (var ids in keys.Where(k => k != Guid.Empty).Distinct().Chunk(100))
        {
            using var response = await CallAsync("Catalog", "/internal/v1/worksheet-catalog/questions/printable", new { ids }, ct);
            var batch = await response.Content.ReadFromJsonAsync<CatalogResponse>(ct);
            if (batch?.Success != true || !batch.Data.Select(x => x.Id).SequenceEqual(ids)) throw new InvalidDataException();
            foreach (var row in batch.Data)
            {
                if (row.Question == null) continue;
                if (row.Question.Id != row.Id || row.Question.AnswerSpaceMm < 0) throw new InvalidDataException();
                result.Add(row.Id, row.Question);
            }
        }
        return result;
    }

    private sealed record LayoutResponse(bool Success, Guid[] Skipped);
    public async Task SaveLayoutAsync(LayoutEdit[] edits, CancellationToken ct)
    {
        using var response = await CallAsync("Catalog", "/internal/v1/worksheet-catalog/questions/print-layout",
            edits, ct, writeLayout: true);
        var result = await response.Content.ReadFromJsonAsync<LayoutResponse>(ct);
        if (result?.Success != true || result.Skipped == null) throw new InvalidDataException();
    }

    public string Link(string token) => Required("PortalUrl").TrimEnd('/') + "/?practice=" + token;
    public static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    public static string FileKey(Guid id) => $"repractice/{id:N}.pdf";

    public async Task<byte[]> PhotoAsync(Paper paper, Guid part, CancellationToken ct)
    {
        using var response = await CallAsync("Student", $"/api/oss/repractice/{paper.Id}/{paper.StudentId}/{part}", null, ct);
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    public Task<HttpResponseMessage> OpenPhotoAsync(Paper paper, Guid part, CancellationToken ct) =>
        CallAsync("Student", $"/api/oss/repractice/{paper.Id}/{paper.StudentId}/{part}", null, ct,
            streamResponse: true);

    public async Task RemoveAsync(JsonElement body, CancellationToken ct)
    {
        using var response = await CallAsync("Student", "/api/oss/homework-images/delete", body, ct);
    }

    public async Task<Guid> PromoteAsync(Paper paper, byte[] image, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(image);
        file.Headers.ContentType = new("image/jpeg");
        form.Add(file, "file", "upload.jpg");
        using var staged = await CallAsync("Student", "/api/oss/stage-image", form, ct);
        var path = (await staged.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("data").GetProperty("stagingPath").GetString()!;
        var part = Guid.ParseExact(path.Split('/')[^2], "N");
        using var result = await CallAsync("Student", "/api/oss/homework-images/promote",
            new { homeworkId = paper.Id, paper.StudentId, partIds = new[] { part.ToString("N") } }, ct);
        var paths = (await result.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("data").GetProperty("imagePaths");
        if (paths[0].GetString() != $"uploads/homework/{paper.Id}/{paper.StudentId}/{part:N}.jpg") throw new InvalidDataException();
        return part;
    }

    public async Task<Dictionary<int,string>> ImagesAsync(byte[] pdf, IEnumerable<int> requested,
        CancellationToken ct, bool preview = false)
    {
        var result = new Dictionary<int,string>();
        foreach (var pages in requested.Distinct().Chunk(6))
        {
            var data = await renderer.RunAsync(new { action = "pages", pdf, pages, preview }, ct);
            var images = JsonSerializer.Deserialize<string[]>(data)!;
            for (int i = 0; i < pages.Length; i++) result.Add(pages[i], images[i]);
        }
        return result;
    }

    public async Task<Result> AnalyzeAsync(Paper paper, Item item, Guid runId, int version, Dictionary<int,string> clean,
        List<Paper> past, bool proposal, CancellationToken ct)
    {
        var pages = new List<object>();
        for (int page = item.Region.Start; page <= item.Region.End; page++)
        {
            var reference = paper.Pages[page];
            var photo = await PhotoAsync(paper, reference.Part, ct);
            if (Digest(photo) != reference.Digest) throw new InvalidDataException();
            pages.Add(new { page, paper = clean[page], photo = "data:image/jpeg;base64," + Convert.ToBase64String(photo) });
        }
        var sources = await SourcesAsync(paper.StudentId, [paper.Subject], ct, [item.Id]);
        var history = sources.Where(x => x.CollectedAt <= paper.SubmittedAt)
            .Select(x => (time: x.CollectedAt, cause: x.RootCause ?? "Cause unavailable"))
            .Concat(past.Where(x => x.Id != paper.Id && x.State == Completed && x.SubmittedAt < paper.SubmittedAt)
                .SelectMany(x => x.Items.Where(i => i.Id == item.Id && i.Result?.Outcome == "wrong")
                    .Select(i => (time: x.SubmittedAt!.Value, cause: i.Result!.Cause))))
            .OrderBy(x => x.time).Select(x => $"{x.time:O} {x.cause}").ToArray();
        using var response = await CallAsync("Tutor", "/api/v1/repractice/assess",
            new { runId, itemId = item.Id, version, item.Number, pages, history, @fixed = proposal ? item.Result!.Parts : null }, ct);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        if (json.GetProperty("runId").GetGuid() != runId || json.GetProperty("itemId").GetGuid() != item.Id ||
            json.GetProperty("version").GetInt32() != version) throw new InvalidDataException();
        string Field(string key) => json.GetProperty(key).GetString() ?? throw new InvalidDataException();
        var parts = proposal ? item.Result!.Parts : json.GetProperty("parts").Deserialize<Part[]>(JsonSerializerOptions.Web)!;
        var crops = proposal ? item.Result!.Crops : json.GetProperty("crops").Deserialize<Crop[]>(JsonSerializerOptions.Web)!;
        if (parts.Length == 0 || crops.Any(b => b.Page < item.Region.Start || b.Page > item.Region.End ||
            b.X < 0 || b.Y < 0 || b.H <= 0 || b.W <= 0 || b.X+b.W > 1 || b.Y+b.H > 1)) throw new InvalidDataException();
        return new(parts, crops, Field("answer"), Field("solution"), Field("cause"), Field("trend"));
    }
}
