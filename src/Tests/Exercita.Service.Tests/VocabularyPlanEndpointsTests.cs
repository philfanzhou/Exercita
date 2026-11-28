using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Exercita.Service;
using Xunit;

namespace Exercita.Service.Tests;

public sealed class VocabularyPlanEndpointsTests
{
    [Theory]
    [InlineData("/api/admin/homework/vocabulary-plan")]
    [InlineData("/api/admin/homework/vocabulary-plan/by-plan-ids")]
    public async Task RetiredRoutesRejectEveryPayloadWithoutRegisteredPersistence(string path)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.MapVocabularyPlanEndpoints();
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        foreach (var payload in new[] { "{}", "not-json", "{\"planIds\":[\"00000000-0000-0000-0000-000000000001\"]}" })
        {
            using var response = await client.PostAsync(path, new StringContent(payload, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Gone, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.False(json.RootElement.GetProperty("success").GetBoolean());
            Assert.Equal("HOMEWORK_VOCABULARY_RETIRED", json.RootElement.GetProperty("errorCode").GetString());
        }
        await app.StopAsync();
    }
}
