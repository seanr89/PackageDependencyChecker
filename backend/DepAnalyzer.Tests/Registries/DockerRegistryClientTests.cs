using System.Net;
using System.Text;
using DepAnalyzer.Api.Configuration;
using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.Registries;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace DepAnalyzer.Tests.Registries;

public sealed class DockerRegistryClientTests
{
    [Fact]
    public async Task LookupAsync_DockerHubOfficialImage_MatchesVariantAndReturnsLatest()
    {
        const string hubPayload = """
            {
              "results": [
                { "name": "22.12.0-alpine" },
                { "name": "22.12.0-bookworm" },
                { "name": "23.0.0-alpha-alpine" },
                { "name": "20.11.0-alpine" }
              ]
            }
            """;

        var client = CreateClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(hubPayload, Encoding.UTF8, "application/json")
        });

        var batch = await client.LookupAsync(
        [
            new RegistryLookupQuery("docker:node@20.11.0-alpine", "node", Ecosystem.Docker, "20.11.0-alpine")
        ]);

        Assert.Empty(batch.Warnings);
        var result = batch.Results["docker:node@20.11.0-alpine"];
        Assert.False(result.LookupFailed);
        Assert.Equal("22.12.0-alpine", result.LatestVersion);
        Assert.Equal("https://hub.docker.com/_/node", result.RepositoryUrl);
    }

    [Fact]
    public async Task LookupAsync_McrImage_QueriesMicrosoftRegistry()
    {
        const string mcrPayload = """
            {
              "name": "dotnet/aspnet",
              "tags": ["8.0", "9.0", "10.0-preview", "8.0-alpine", "9.0-alpine"]
            }
            """;

        Uri? requestedUri = null;
        var client = CreateClient(req =>
        {
            requestedUri = req.RequestUri;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(mcrPayload, Encoding.UTF8, "application/json")
            };
        });

        var batch = await client.LookupAsync(
        [
            new RegistryLookupQuery(
                "docker:mcr.microsoft.com/dotnet/aspnet@8.0-alpine",
                "mcr.microsoft.com/dotnet/aspnet",
                Ecosystem.Docker,
                "8.0-alpine")
        ]);

        Assert.Equal("https://mcr.microsoft.com/v2/dotnet/aspnet/tags/list", requestedUri?.ToString());
        var result = batch.Results["docker:mcr.microsoft.com/dotnet/aspnet@8.0-alpine"];
        Assert.Equal("9.0-alpine", result.LatestVersion);
    }

    [Fact]
    public async Task LookupAsync_HttpFailure_EmitsNonFatalWarningAndKeepsCurrentVersion()
    {
        var client = CreateClient(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests));

        var batch = await client.LookupAsync(
        [
            new RegistryLookupQuery("docker:nginx@1.25", "nginx", Ecosystem.Docker, "1.25")
        ]);

        var warning = Assert.Single(batch.Warnings);
        Assert.Equal(WarningCode.RegistryLookupFailed, warning.Code);
        var result = batch.Results["docker:nginx@1.25"];
        Assert.True(result.LookupFailed);
        Assert.Equal("1.25", result.LatestVersion);
    }

    private static DockerRegistryClient CreateClient(Func<HttpRequestMessage, HttpResponseMessage> handler)
    {
        var httpClient = new HttpClient(new StubMessageHandler(handler));
        var factory = new StubHttpClientFactory(httpClient);
        var cache = new MemoryCache(new MemoryCacheOptions());
        var options = Options.Create(new AnalyzerOptions());
        return new DockerRegistryClient(factory, cache, options);
    }

    private sealed class StubMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(handler(request));
    }

    private sealed class StubHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }
}
