using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.Updates;

namespace DepAnalyzer.Tests.Updates;

public sealed class PostUpdateCommandBuilderTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _subDir;
    private readonly string _outsideDir;

    public PostUpdateCommandBuilderTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"depcheck-cmd-root-{Guid.NewGuid():N}");
        _subDir = Path.Combine(_tempRoot, "apps", "web");
        _outsideDir = Path.Combine(Path.GetTempPath(), $"depcheck-cmd-outside-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_subDir);
        Directory.CreateDirectory(_outsideDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }

        if (Directory.Exists(_outsideDir))
        {
            Directory.Delete(_outsideDir, recursive: true);
        }
    }

    [Fact]
    public void BuildNpmCommands_ProduceAllowlistedSpecs()
    {
        var timeout = TimeSpan.FromSeconds(60);

        var lockOnly = PostUpdateCommandBuilder.BuildNpmLockfileSync(_tempRoot, _subDir, NpmSyncMode.PackageLockOnly, timeout, 4096);
        Assert.Equal("npm", lockOnly.Executable);
        Assert.Equal(["install", "--package-lock-only"], lockOnly.Arguments);

        var fullInstall = PostUpdateCommandBuilder.BuildNpmLockfileSync(_tempRoot, _subDir, NpmSyncMode.FullInstall, timeout, 4096);
        Assert.Equal(["install"], fullInstall.Arguments);

        var build = PostUpdateCommandBuilder.BuildNpmBuild(_tempRoot, _subDir, timeout, 4096);
        Assert.Equal(["run", "build"], build.Arguments);

        var test = PostUpdateCommandBuilder.BuildNpmTest(_tempRoot, _subDir, timeout, 4096);
        Assert.Equal(["test"], test.Arguments);
    }

    [Fact]
    public void BuildDotNetCommands_ProduceAllowlistedSpecs()
    {
        var timeout = TimeSpan.FromSeconds(60);

        var restore = PostUpdateCommandBuilder.BuildDotNetRestore(_tempRoot, _subDir, "Api.csproj", timeout, 4096);
        Assert.Equal("dotnet", restore.Executable);
        Assert.Equal(["restore", "Api.csproj"], restore.Arguments);

        var build = PostUpdateCommandBuilder.BuildDotNetBuild(_tempRoot, _subDir, "Api.csproj", timeout, 4096);
        Assert.Equal(["build", "Api.csproj"], build.Arguments);

        var test = PostUpdateCommandBuilder.BuildDotNetTest(_tempRoot, _subDir, "Api.csproj", timeout, 4096);
        Assert.Equal(["test", "Api.csproj"], test.Arguments);
    }

    [Theory]
    [InlineData("bash", new[] { "-c", "echo hi" })]
    [InlineData("sh", new[] { "-c", "ls" })]
    [InlineData("cmd", new[] { "/c", "dir" })]
    [InlineData("npm", new[] { "install", "evil-pkg" })]
    [InlineData("npm", new[] { "run", "postinstall;rm -rf /" })]
    [InlineData("npm", new[] { "exec", "anything" })]
    [InlineData("dotnet", new[] { "restore", "../Api.csproj" })]
    [InlineData("dotnet", new[] { "restore", "sub/Api.csproj" })]
    [InlineData("dotnet", new[] { "restore", "--source" })]
    [InlineData("dotnet", new[] { "publish", "Api.csproj" })]
    [InlineData("dotnet", new[] { "restore", "Api.csproj\n--bad" })]
    [InlineData("dotnet", new[] { "restore", "Api.sln" })]
    public void ValidateAllowedCommand_RejectsDisallowedCommandsAndArguments(string executable, string[] args)
    {
        Assert.Throws<InvalidOperationException>(() =>
            PostUpdateCommandBuilder.ValidateAllowedCommand(executable, args));
    }

    [Fact]
    public void ValidateWorkingDirectory_RejectsDirectoryOutsideRepoRoot()
    {
        Assert.Throws<InvalidOperationException>(() =>
            PostUpdateCommandBuilder.ValidateWorkingDirectory(_tempRoot, _outsideDir));
    }
}
