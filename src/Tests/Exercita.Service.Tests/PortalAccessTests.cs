using Exercita.Host.PhotoReviews;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ServiceMantle.ApiKey;
using ServiceMantle.ApiKey.Http;

namespace Exercita.Service.Tests;

public sealed class PortalAccessTests
{
    [Theory]
    [InlineData("repractice", "repractice.access")]
    [InlineData("marking-list", "marking.read")]
    [InlineData("marking-reconcile", "marking.write")]
    [InlineData("marking-context", "marking.read")]
    [InlineData("marking-page", "marking.read")]
    [InlineData("marking-pending", "mistake.pending.read")]
    [InlineData("marking-submit", "marking.write")]
    [InlineData("marking-collect", "mistake.collect")]
    [InlineData("marking-recrop", "mistake.recrop")]
    public async Task TrustedPortalRequiresExactCapabilityWithoutLegacyFallback(string operation, string capability)
    {
        const string legacy = "existing-portal-credential-of-sufficient-length";
        var key = ApiCredential.GenerateKey();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PortalAccess:Callers:0:AppId"] = "portal",
            ["PortalAccess:Callers:0:KeyHash"] = ApiCredential.Digest(key),
            ["PortalAccess:Callers:0:Scopes:0"] = capability
        }).Build();
        var services = new ServiceCollection().AddLogging();
        services.AddHomeworkReview(config);
        await using var host = services.BuildServiceProvider();
        async Task<int> Check(string? apiKey, string? bearer, string? scope)
        {
            await using var request = host.CreateAsyncScope();
            var http = new DefaultHttpContext { RequestServices = request.ServiceProvider };
            http.Response.Body = new MemoryStream();
            if (apiKey != null) http.Request.Headers[ApiKeyHandler.Header] = apiKey;
            if (bearer != null) http.Request.Headers.Authorization = "Bearer " + bearer;
            var failure = await PortalAccess.CheckAsync(http, legacy, scope);
            if (failure != null) await failure.ExecuteAsync(http);
            else if (apiKey != null) Assert.Equal("portal", http.User.Identity?.Name);
            return http.Response.StatusCode;
        }

        if (operation != "repractice") Assert.Equal(capability, PortalAccess.Required(operation));
        foreach (var scope in PortalAccess.Catalog.Names)
            Assert.Equal(scope == capability ? 200 : 403, await Check(key, null, scope));
        Assert.Equal(403, await Check(key, null, PortalAccess.Required("unknown")));
        Assert.Equal(401, await Check("other", null, capability));
        Assert.Equal(401, await Check(key + "," + key, null, capability));
        Assert.Equal(401, await Check("", legacy, capability));
        Assert.Equal(401, await Check(key, legacy, capability));
        Assert.Equal(200, await Check(null, legacy, capability));
        Assert.Equal(401, await Check(null, null, capability));
    }
}
