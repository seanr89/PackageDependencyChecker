using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DepAnalyzer.Api.Services.RepoScanner;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DepAnalyzer.Tests.RepoScanner;

public sealed class RepoPickDirectoryEndpointTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public RepoPickDirectoryEndpointTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task PickDirectory_ReturnsSelectedPath()
    {
        string? capturedInitialPath = null;
        using var factory = _factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IDirectoryPickerService>();
                services.AddSingleton<IDirectoryPickerService>(
                    new StubDirectoryPickerService(initialPath =>
                    {
                        capturedInitialPath = initialPath;
                        return Task.FromResult(new DirectoryPickResult(false, "/repos/sample-app"));
                    }));
            });
        });

        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync(
            "/api/repo/pick-directory",
            new { initialPath = "/repos" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("/repos", capturedInitialPath);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(doc.RootElement.GetProperty("cancelled").GetBoolean());
        Assert.Equal("/repos/sample-app", doc.RootElement.GetProperty("repoPath").GetString());
    }

    [Fact]
    public async Task PickDirectory_ReturnsCancelledResultWhenDialogDismissed()
    {
        using var factory = _factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IDirectoryPickerService>();
                services.AddSingleton<IDirectoryPickerService>(
                    new StubDirectoryPickerService(_ =>
                        Task.FromResult(new DirectoryPickResult(true, null))));
            });
        });

        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/api/repo/pick-directory", new { });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(doc.RootElement.GetProperty("cancelled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("repoPath").ValueKind);
    }

    [Fact]
    public async Task PickDirectory_ReturnsNotImplementedWhenPlatformUnsupported()
    {
        using var factory = _factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IDirectoryPickerService>();
                services.AddSingleton<IDirectoryPickerService>(
                    new StubDirectoryPickerService(_ =>
                        throw new PlatformNotSupportedException("No native folder picker available.")));
            });
        });

        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/api/repo/pick-directory", new { });

        Assert.Equal(HttpStatusCode.NotImplemented, response.StatusCode);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Directory picker unavailable", doc.RootElement.GetProperty("title").GetString());
        Assert.Contains("No native folder picker available.", doc.RootElement.GetProperty("detail").GetString());
    }

    private sealed class StubDirectoryPickerService(
        Func<string?, Task<DirectoryPickResult>> handler) : IDirectoryPickerService
    {
        public Task<DirectoryPickResult> PickDirectoryAsync(
            string? initialPath,
            CancellationToken cancellationToken = default) => handler(initialPath);
    }
}
