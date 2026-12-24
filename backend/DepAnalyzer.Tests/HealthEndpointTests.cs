using System.Net;
using System.Text.Json;
using DepAnalyzer.Api.Configuration;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DepAnalyzer.Tests;

public sealed class HealthEndpointTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public HealthEndpointTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task GetHealth_ReturnsOkWithStatusOk()
    {
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync("/api/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task GetHealth_AllowsCorsFromFrontendDevOrigin()
    {
        using var client = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/health");
        request.Headers.Add("Origin", "http://localhost:5173");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.TryGetValues("Access-Control-Allow-Origin", out var values));
        Assert.Contains("http://localhost:5173", values);
    }

    [Fact]
    public void AnalyzerOptions_BindFromAppSettings()
    {
        var options = _factory.Services.GetRequiredService<IOptions<AnalyzerOptions>>().Value;

        Assert.Equal(8, options.MaxConcurrentRequests);
        Assert.Equal(15, options.PackageCacheTtlMinutes);
        Assert.Equal(60, options.AnalysisRetentionMinutes);
        Assert.Equal(25, options.MaxTransitiveChangelogLookups);
        Assert.Equal(5000, options.MaxFilesToScan);
        Assert.Equal(1_048_576, options.MaxFileSizeBytes);
        Assert.Equal(20, options.MaxUsageLocationsPerPackage);
        Assert.Equal(["http://localhost:5173"], options.AllowedCorsOrigins);
    }
}
