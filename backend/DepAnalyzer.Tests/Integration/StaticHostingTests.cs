using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace DepAnalyzer.Tests.Integration;

public sealed class StaticHostingTests : IDisposable
{
    private const string IndexHtmlMarker = "SPA_INDEX_TEST_MARKER";
    private const string IndexHtmlContent = $"""
        <!doctype html>
        <html lang="en">
          <head>
            <meta charset="UTF-8" />
            <title>{IndexHtmlMarker}</title>
          </head>
          <body>
            <div id="root">{IndexHtmlMarker}</div>
            <script type="module" src="/assets/app.js"></script>
          </body>
        </html>
        """;

    private const string AppJsContent = "console.log('dep-analyzer-static-asset-ok');";
    private const string AppCssContent = "body { font-family: sans-serif; }";

    private readonly string _tempDistDir;
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public StaticHostingTests()
    {
        _tempDistDir = Path.Combine(Path.GetTempPath(), $"dep-analyzer-dist-{Guid.NewGuid():N}");
        var assetsDir = Path.Combine(_tempDistDir, "assets");
        Directory.CreateDirectory(assetsDir);

        File.WriteAllText(Path.Combine(_tempDistDir, "index.html"), IndexHtmlContent);
        File.WriteAllText(Path.Combine(assetsDir, "app.js"), AppJsContent);
        File.WriteAllText(Path.Combine(assetsDir, "app.css"), AppCssContent);

        _factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((_, config) =>
                {
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["Analyzer:FrontendDistPath"] = _tempDistDir
                    });
                });
            });

        _client = _factory.CreateClient();
    }

    [Fact]
    public async Task Root_ReturnsIndexHtml()
    {
        var response = await _client.GetAsync("/");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains(IndexHtmlMarker, body);
    }

    [Theory]
    [InlineData("/dashboard")]
    [InlineData("/analyses/latest")]
    public async Task NonApiSpaRoute_ReturnsIndexHtml(string route)
    {
        var response = await _client.GetAsync(route);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains(IndexHtmlMarker, body);
    }

    [Fact]
    public async Task StaticAssets_AreServedWithContents()
    {
        var jsResponse = await _client.GetAsync("/assets/app.js");
        Assert.Equal(HttpStatusCode.OK, jsResponse.StatusCode);
        Assert.Equal(AppJsContent, await jsResponse.Content.ReadAsStringAsync());

        var cssResponse = await _client.GetAsync("/assets/app.css");
        Assert.Equal(HttpStatusCode.OK, cssResponse.StatusCode);
        Assert.Equal("text/css", cssResponse.Content.Headers.ContentType?.MediaType);
        Assert.Equal(AppCssContent, await cssResponse.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api/unknown")]
    [InlineData("/api/v1/missing")]
    public async Task UnknownApiRoute_Returns404NotIndexHtml(string route)
    {
        var response = await _client.GetAsync(route);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(IndexHtmlMarker, body);
    }

    [Fact]
    public async Task HealthEndpoint_StillReturnsOk()
    {
        var response = await _client.GetAsync("/api/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Cors_AllowsConfiguredDevOrigin()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/health");
        request.Headers.Add("Origin", "http://localhost:5173");

        var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.TryGetValues("Access-Control-Allow-Origin", out var values));
        Assert.Contains("http://localhost:5173", values);
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();

        if (Directory.Exists(_tempDistDir))
        {
            Directory.Delete(_tempDistDir, recursive: true);
        }
    }
}
