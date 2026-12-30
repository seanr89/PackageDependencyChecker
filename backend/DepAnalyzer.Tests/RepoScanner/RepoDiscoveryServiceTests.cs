using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DepAnalyzer.Api.Configuration;
using DepAnalyzer.Api.Endpoints;
using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.RepoScanner;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DepAnalyzer.Tests.RepoScanner;

public sealed class RepoDiscoveryServiceTests : IDisposable
{
    private readonly string _tempRoot;

    public RepoDiscoveryServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"dep-analyzer-discovery-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup.
        }
    }

    [Fact]
    public async Task DiscoverAsync_FindsNpmWithLockfileAndFallbackPackageJsonOnly()
    {
        var withLock = CreateDirectory("apps/web");
        WriteFile("apps/web/package.json", """{ "name": "web", "dependencies": { "lodash": "^4.17.21" } }""");
        WriteFile("apps/web/package-lock.json", """{ "name": "web", "lockfileVersion": 3, "packages": {} }""");

        CreateDirectory("apps/legacy");
        WriteFile("apps/legacy/package.json", """{ "name": "legacy", "dependencies": { "axios": "^1.0.0" } }""");

        var service = CreateService();
        var response = await service.DiscoverAsync(_tempRoot);

        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(_tempRoot)), response.RepoPath);
        Assert.Equal(2, response.Manifests.Count);
        Assert.Empty(response.Warnings);

        var legacy = Assert.Single(response.Manifests, m => m.PrimaryFile == "apps/legacy/package.json");
        Assert.Equal(Ecosystem.Npm, legacy.Ecosystem);
        Assert.False(legacy.HasLockfile);
        Assert.Empty(legacy.SupportingFiles);
        Assert.Equal("apps/legacy", legacy.DisplayName);

        var web = Assert.Single(response.Manifests, m => m.PrimaryFile == "apps/web/package-lock.json");
        Assert.Equal(Ecosystem.Npm, web.Ecosystem);
        Assert.True(web.HasLockfile);
        Assert.Equal(["apps/web/package.json"], web.SupportingFiles);
        Assert.Equal("apps/web", web.DisplayName);

        // Deterministic ID across repeated calls.
        var secondResponse = await service.DiscoverAsync(_tempRoot);
        Assert.Equal(
            response.Manifests.Select(m => m.Id),
            secondResponse.Manifests.Select(m => m.Id));

        Assert.NotNull(withLock);
    }

    [Fact]
    public async Task DiscoverAsync_FindsCsprojWithAncestorCpmAndSiblingLockfile()
    {
        WriteFile("Directory.Packages.props", """<Project><ItemGroup><PackageVersion Include="Newtonsoft.Json" Version="13.0.3" /></ItemGroup></Project>""");
        WriteFile("src/MyApp/MyApp.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
        WriteFile("src/MyApp/packages.lock.json", """{ "version": 1, "dependencies": {} }""");
        WriteFile("src/Worker/Worker.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
        WriteFile("src/Worker/Directory.Packages.props", """<Project><ItemGroup><PackageVersion Include="Serilog" Version="4.0.0" /></ItemGroup></Project>""");

        var service = CreateService();
        var response = await service.DiscoverAsync(_tempRoot);

        Assert.Equal(2, response.Manifests.Count);

        var myApp = Assert.Single(response.Manifests, m => m.DisplayName == "MyApp");
        Assert.Equal(Ecosystem.NuGet, myApp.Ecosystem);
        Assert.Equal("src/MyApp/MyApp.csproj", myApp.PrimaryFile);
        Assert.True(myApp.HasLockfile);
        Assert.Contains("Directory.Packages.props", myApp.SupportingFiles);
        Assert.Contains("src/MyApp/packages.lock.json", myApp.SupportingFiles);

        var worker = Assert.Single(response.Manifests, m => m.DisplayName == "Worker");
        Assert.False(worker.HasLockfile);
        Assert.Equal(["src/Worker/Directory.Packages.props"], worker.SupportingFiles);
    }

    [Fact]
    public async Task DiscoverAsync_DoesNotPairCpmOutsideRepoRoot()
    {
        var outerRoot = CreateDirectory("outer");
        WriteFile("outer/Directory.Packages.props", """<Project />""");
        var repoRoot = CreateDirectory("outer/repo");
        WriteFile("outer/repo/App.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");

        var service = CreateService();
        var response = await service.DiscoverAsync(repoRoot);

        var manifest = Assert.Single(response.Manifests);
        Assert.Empty(manifest.SupportingFiles);
        Assert.NotNull(outerRoot);
    }

    [Fact]
    public async Task DiscoverAsync_SkipsIgnoredDirectories()
    {
        WriteFile("package.json", """{ "name": "root" }""");
        WriteFile("node_modules/pkg/package.json", """{ "name": "ignored-nm" }""");
        WriteFile("bin/Debug/App.csproj", """<Project />""");
        WriteFile("obj/App.csproj", """<Project />""");
        WriteFile(".git/package.json", """{ "name": "ignored-git" }""");
        WriteFile("dist/package.json", """{ "name": "ignored-dist" }""");
        WriteFile("build/package.json", """{ "name": "ignored-build" }""");
        WriteFile(".next/package.json", """{ "name": "ignored-next" }""");
        WriteFile("coverage/package.json", """{ "name": "ignored-cov" }""");

        var service = CreateService();
        var response = await service.DiscoverAsync(_tempRoot);

        var manifest = Assert.Single(response.Manifests);
        Assert.Equal("package.json", manifest.PrimaryFile);
    }

    [Fact]
    public async Task DiscoverAsync_SkipsSymlinkedFilesAndDirectories()
    {
        var outsideDir = Path.Combine(Path.GetTempPath(), $"dep-analyzer-outside-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outsideDir);
        try
        {
            var outsidePkg = Path.Combine(outsideDir, "package.json");
            await File.WriteAllTextAsync(outsidePkg, """{ "name": "outside" }""");

            WriteFile("real/package.json", """{ "name": "real" }""");

            var linkedFile = Path.Combine(_tempRoot, "package.json");
            var linkedDir = Path.Combine(_tempRoot, "linked-dir");

            if (!TryCreateFileSymlink(linkedFile, outsidePkg) || !TryCreateDirectorySymlink(linkedDir, outsideDir))
            {
                return;
            }

            var service = CreateService();
            var response = await service.DiscoverAsync(_tempRoot);

            var manifest = Assert.Single(response.Manifests);
            Assert.Equal("real/package.json", manifest.PrimaryFile);
        }
        finally
        {
            if (Directory.Exists(outsideDir))
            {
                Directory.Delete(outsideDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task DiscoverAsync_EnforcesMaxFilesToScanAndWarns()
    {
        for (var i = 0; i < 6; i++)
        {
            WriteFile($"file-{i}.txt", "hello");
        }

        WriteFile("z-package.json", """{ "name": "late" }""");

        var service = CreateService(new AnalyzerOptions { MaxFilesToScan = 3 });
        var response = await service.DiscoverAsync(_tempRoot);

        Assert.NotEmpty(response.Warnings);
        Assert.Contains(response.Warnings, w => w.Contains("MaxFilesToScan", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DiscoverAsync_RejectsEmptyMissingAndFilePaths()
    {
        var service = CreateService();
        var filePath = WriteFile("not-a-dir.txt", "abc");
        var missingPath = Path.Combine(_tempRoot, "does-not-exist");

        await Assert.ThrowsAsync<ArgumentException>(() => service.DiscoverAsync("   "));
        await Assert.ThrowsAsync<ArgumentException>(() => service.DiscoverAsync(filePath));
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => service.DiscoverAsync(missingPath));
    }

    [Fact]
    public async Task LoadManifestAsync_LoadsPrimaryAndSupportingFiles()
    {
        WriteFile("Directory.Packages.props", "<Project />");
        WriteFile("src/App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        WriteFile("src/App/packages.lock.json", "{}");

        var service = CreateService();
        var discovery = await service.DiscoverAsync(_tempRoot);
        var manifest = Assert.Single(discovery.Manifests);

        var loaded = await service.LoadManifestAsync(_tempRoot, manifest.Id);

        Assert.Equal(manifest.Id, loaded.Manifest.Id);
        Assert.Empty(loaded.Warnings);
        Assert.Equal(3, loaded.Files.Count);
        Assert.Contains(loaded.Files, f => f.FileName == "src/App/App.csproj" && f.Content.Contains("Microsoft.NET.Sdk", StringComparison.Ordinal));
        Assert.Contains(loaded.Files, f => f.FileName == "Directory.Packages.props");
        Assert.Contains(loaded.Files, f => f.FileName == "src/App/packages.lock.json");
    }

    [Fact]
    public async Task LoadManifestAsync_SkipsOversizedFilesWithWarning()
    {
        WriteFile("package.json", new string('a', 50));
        WriteFile("package-lock.json", new string('b', 200));

        var service = CreateService(new AnalyzerOptions { MaxFileSizeBytes = 100 });
        var discovery = await service.DiscoverAsync(_tempRoot);
        var manifest = Assert.Single(discovery.Manifests);

        Assert.Contains(discovery.Warnings, w => w.Contains("MaxFileSizeBytes", StringComparison.OrdinalIgnoreCase));

        var loaded = await service.LoadManifestAsync(_tempRoot, manifest.Id);
        var onlyFile = Assert.Single(loaded.Files);
        Assert.Equal("package.json", onlyFile.FileName);
        Assert.Contains(loaded.Warnings, w => w.Code == WarningCode.InvalidManifestPart);
    }

    [Fact]
    public async Task LoadManifestAsync_ThrowsKeyNotFoundForUnknownId()
    {
        WriteFile("package.json", """{ "name": "app" }""");
        var service = CreateService();

        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.LoadManifestAsync(_tempRoot, "deadbeefdeadbeef"));
    }

    [Fact]
    public async Task PostRepoDiscoverEndpoint_ReturnsDiscoveredManifestsAnd400ForInvalidPaths()
    {
        WriteFile("package.json", """{ "name": "endpoint-test" }""");
        var singleFile = WriteFile("single.txt", "hello");
        var missingPath = Path.Combine(_tempRoot, "missing-dir");

        await using var app = CreateTestWebApp();
        await app.StartAsync();
        using var client = app.GetTestClient();

        // Happy path
        using (var okResponse = await client.PostAsJsonAsync("/api/repo/discover", new { repoPath = _tempRoot }))
        {
            Assert.Equal(HttpStatusCode.OK, okResponse.StatusCode);
            var payload = await okResponse.Content.ReadFromJsonAsync<RepoDiscoveryResponse>(
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.NotNull(payload);
            var manifest = Assert.Single(payload.Manifests);
            Assert.Equal(Ecosystem.Npm, manifest.Ecosystem);
            Assert.Equal("package.json", manifest.PrimaryFile);
        }

        // Empty path -> 400 ProblemDetails
        using (var emptyResponse = await client.PostAsJsonAsync("/api/repo/discover", new { repoPath = "" }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, emptyResponse.StatusCode);
            Assert.Equal("application/problem+json", emptyResponse.Content.Headers.ContentType?.MediaType);
        }

        // Missing directory -> 400 ProblemDetails
        using (var missingResponse = await client.PostAsJsonAsync("/api/repo/discover", new { repoPath = missingPath }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, missingResponse.StatusCode);
            Assert.Equal("application/problem+json", missingResponse.Content.Headers.ContentType?.MediaType);
        }

        // File instead of directory -> 400 ProblemDetails
        using (var fileResponse = await client.PostAsJsonAsync("/api/repo/discover", new { repoPath = singleFile }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, fileResponse.StatusCode);
            Assert.Equal("application/problem+json", fileResponse.Content.Headers.ContentType?.MediaType);
        }
    }

    private static RepoDiscoveryService CreateService(AnalyzerOptions? options = null) =>
        new(Options.Create(options ?? new AnalyzerOptions()));

    private static WebApplication CreateTestWebApp()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.Configure<AnalyzerOptions>(_ => { });
        builder.Services.AddProblemDetails();
        builder.Services.AddSingleton<IRepoDiscoveryService, RepoDiscoveryService>();
        builder.Services.Configure<JsonOptions>(options =>
        {
            options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            options.SerializerOptions.DictionaryKeyPolicy = null;
        });

        var app = builder.Build();
        app.MapRepoEndpoints();
        return app;
    }

    private string CreateDirectory(string relativePath)
    {
        var full = Path.Combine(_tempRoot, relativePath);
        Directory.CreateDirectory(full);
        return full;
    }

    private string WriteFile(string relativePath, string content)
    {
        var full = Path.Combine(_tempRoot, relativePath);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllText(full, content);
        return full;
    }

    private static bool TryCreateFileSymlink(string linkPath, string targetPath)
    {
        try
        {
            File.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    [Fact]
    public async Task DiscoverAsync_DetectsSlnAndSlnxWorkspaces_AndSkipsTraversalPaths()
    {
        WriteFile("src/Api/Api.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\" />");
        WriteFile("src/Core/Core.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        WriteFile("MyApp.sln", """
            Microsoft Visual Studio Solution File, Format Version 12.00
            Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Api", "src\Api\Api.csproj", "{11111111-1111-1111-1111-111111111111}"
            EndProject
            Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Escape", "..\..\outside\Evil.csproj", "{22222222-2222-2222-2222-222222222222}"
            EndProject
            """);
        WriteFile("MyApp.slnx", """
            <Solution>
              <Folder Name="/src/">
                <Project Path="src/Api/Api.csproj" />
                <Project Path="src/Core/Core.csproj" />
              </Folder>
            </Solution>
            """);

        var service = CreateService();
        var response = await service.DiscoverAsync(_tempRoot);

        Assert.NotNull(response.Workspaces);
        var sln = Assert.Single(response.Workspaces, w => w.RootFile == "MyApp.sln");
        Assert.Equal(WorkspaceKind.DotNetSolution, sln.Kind);
        Assert.Single(sln.ManifestIds);

        var slnx = Assert.Single(response.Workspaces, w => w.RootFile == "MyApp.slnx");
        Assert.Equal(WorkspaceKind.DotNetSolution, slnx.Kind);
        Assert.Equal(2, slnx.ManifestIds.Count);

        var batch = await service.LoadManifestsAsync(_tempRoot, [], workspaceId: slnx.Id);
        Assert.Equal("MyApp", batch.WorkspaceName);
        Assert.Equal(2, batch.Manifests.Count);
    }

    [Fact]
    public async Task DiscoverAsync_DetectsNpmYarnAndPnpmWorkspaces_WithNegationPatterns()
    {
        WriteFile("npm-mono/package.json", """{"name":"npm-mono","workspaces":["packages/*","!packages/excluded"]}""");
        WriteFile("npm-mono/packages/ui/package.json", """{"name":"ui"}""");
        WriteFile("npm-mono/packages/excluded/package.json", """{"name":"excluded"}""");

        WriteFile("yarn-mono/package.json", """{"name":"yarn-mono","workspaces":{"packages":["apps/*"]}}""");
        WriteFile("yarn-mono/yarn.lock", "# yarn lockfile v1");
        WriteFile("yarn-mono/apps/web/package.json", """{"name":"web"}""");

        WriteFile("pnpm-mono/pnpm-workspace.yaml", """
            packages:
              - 'libs/*'
              - '!libs/legacy' # comment
            """);
        WriteFile("pnpm-mono/libs/core/package.json", """{"name":"core"}""");
        WriteFile("pnpm-mono/libs/legacy/package.json", """{"name":"legacy"}""");

        var service = CreateService();
        var response = await service.DiscoverAsync(_tempRoot);

        Assert.NotNull(response.Workspaces);

        var npmWs = Assert.Single(response.Workspaces, w => w.Kind == WorkspaceKind.NpmWorkspace);
        Assert.Equal("npm-mono/package.json", npmWs.RootFile);
        Assert.Equal(2, npmWs.ManifestIds.Count); // root + packages/ui (excluded omitted)

        var yarnWs = Assert.Single(response.Workspaces, w => w.Kind == WorkspaceKind.YarnWorkspace);
        Assert.Equal("yarn-mono/package.json", yarnWs.RootFile);
        Assert.Equal(2, yarnWs.ManifestIds.Count); // root + apps/web

        var pnpmWs = Assert.Single(response.Workspaces, w => w.Kind == WorkspaceKind.PnpmWorkspace);
        Assert.Equal("pnpm-mono/pnpm-workspace.yaml", pnpmWs.RootFile);
        Assert.Single(pnpmWs.ManifestIds); // libs/core only (legacy excluded)

        var allBatch = await service.LoadManifestsAsync(_tempRoot, [], scanAll: true);
        Assert.Equal(response.Manifests.Count, allBatch.Manifests.Count);
    }

    private static bool TryCreateDirectorySymlink(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return false;
        }
    }
}
