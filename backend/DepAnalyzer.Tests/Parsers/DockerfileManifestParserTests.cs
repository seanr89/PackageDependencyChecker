using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.Parsers;

namespace DepAnalyzer.Tests.Parsers;

public sealed class DockerfileManifestParserTests
{
    private readonly DockerfileManifestParser _parser = new();

    [Theory]
    [InlineData("Dockerfile", true)]
    [InlineData("Dockerfile.prod", true)]
    [InlineData("api.Dockerfile", true)]
    [InlineData("src/docker/Dockerfile.dev", true)]
    [InlineData("package.json", false)]
    [InlineData("MyApp.csproj", false)]
    public void CanParse_DetectsDockerfileVariants(string fileName, bool expected)
    {
        var result = _parser.CanParse([new ManifestFileInput(fileName, "FROM alpine:3.21")]);
        Assert.Equal(expected, result);
    }

    [Fact]
    public void Parse_MultiStageWithArgsAndOsPackages_ResolvesImagesAndExtractsPackages()
    {
        const string dockerfile = """
            ARG NODE_VERSION=20.11.0-alpine
            FROM node:${NODE_VERSION} AS builder
            WORKDIR /app
            RUN apk add --no-cache openssl=3.1.4-r5 curl=8.5.0-r0

            FROM nginx:1.27-alpine AS runtime
            COPY --from=builder /app/dist /usr/share/nginx/html
            USER nginx
            """;

        var parsed = _parser.Parse([new ManifestFileInput("Dockerfile", dockerfile)]);

        Assert.Equal(Ecosystem.Docker, parsed.Ecosystem);
        Assert.Equal("Dockerfile", parsed.ProjectName);
        Assert.Empty(parsed.Warnings);

        var nodeDep = Assert.Single(parsed.Dependencies, d => d.Name == "node");
        Assert.Equal("20.11.0-alpine", nodeDep.CurrentVersion);
        Assert.True(nodeDep.IsDirect);
        Assert.Null(nodeDep.InitialAdvisories);

        var nginxDep = Assert.Single(parsed.Dependencies, d => d.Name == "nginx");
        Assert.Equal("1.27-alpine", nginxDep.CurrentVersion);
        Assert.True(nginxDep.IsDirect);
        // Final stage sets USER nginx, so no DOCKER-ROOT-USER finding
        Assert.Null(nginxDep.InitialAdvisories);

        var opensslDep = Assert.Single(parsed.Dependencies, d => d.Name == "openssl");
        Assert.Equal("3.1.4-r5", opensslDep.CurrentVersion);
        Assert.False(opensslDep.IsDirect);
        Assert.Equal("Alpine", opensslDep.OsvEcosystemOverride);

        var curlDep = Assert.Single(parsed.Dependencies, d => d.Name == "curl");
        Assert.Equal("8.5.0-r0", curlDep.CurrentVersion);
        Assert.Equal("Alpine", curlDep.OsvEcosystemOverride);
    }

    [Fact]
    public void Parse_DetectsMisconfigurationsAndRedactsHardcodedSecrets()
    {
        const string secretValue = "super-sensitive-prod-secret-9999";
        var dockerfile = $"""
            FROM node:18-alpine AS build
            ENV API_KEY="{secretValue}"
            RUN curl -fsSL https://example.com/install.sh | bash
            ADD https://example.com/archive.tar.gz /tmp/

            FROM ubuntu:latest
            COPY --from=build /app /app
            """;

        var parsed = _parser.Parse([new ManifestFileInput("Dockerfile.prod", dockerfile)]);

        var nodeDep = Assert.Single(parsed.Dependencies, d => d.Name == "node");
        Assert.NotNull(nodeDep.InitialAdvisories);
        Assert.Contains(nodeDep.InitialAdvisories, a => a.Id == "DOCKER-EOL-BASE-IMAGE" && a.Severity == AdvisorySeverity.High);
        Assert.Contains(nodeDep.InitialAdvisories, a => a.Id == "DOCKER-HARDCODED-SECRET-API_KEY" && a.Severity == AdvisorySeverity.Critical);
        Assert.Contains(nodeDep.InitialAdvisories, a => a.Id.StartsWith("DOCKER-PIPE-TO-SHELL", StringComparison.Ordinal));
        Assert.Contains(nodeDep.InitialAdvisories, a => a.Id.StartsWith("DOCKER-REMOTE-ADD", StringComparison.Ordinal));

        var ubuntuDep = Assert.Single(parsed.Dependencies, d => d.Name == "ubuntu");
        Assert.NotNull(ubuntuDep.InitialAdvisories);
        Assert.Contains(ubuntuDep.InitialAdvisories, a => a.Id == "DOCKER-LATEST-TAG" && a.Severity == AdvisorySeverity.Medium);
        Assert.Contains(ubuntuDep.InitialAdvisories, a => a.Id == "DOCKER-ROOT-USER" && a.Severity == AdvisorySeverity.High);

        // Strict secret redaction check: secret value must NEVER appear anywhere in parsed output
        var allSummaries = parsed.Dependencies
            .SelectMany(d => d.InitialAdvisories ?? [])
            .Select(a => $"{a.Id} {a.Summary}")
            .Concat(parsed.Warnings.Select(w => w.Message));
        Assert.All(allSummaries, text => Assert.DoesNotContain(secretValue, text, StringComparison.Ordinal));
    }

    [Fact]
    public void Parse_SkipsScratchAndStageAliasReferencesAndFlagsUnpinnedBaseImage()
    {
        const string dockerfile = """
            FROM alpine AS base
            USER 1000

            FROM base AS app
            RUN echo "hello"

            FROM scratch
            COPY --from=app /app /app
            """;

        var parsed = _parser.Parse([new ManifestFileInput("Dockerfile", dockerfile)]);

        var alpineDep = Assert.Single(parsed.Dependencies);
        Assert.Equal("alpine", alpineDep.Name);
        Assert.Equal("latest", alpineDep.CurrentVersion);
        Assert.NotNull(alpineDep.InitialAdvisories);
        Assert.Contains(alpineDep.InitialAdvisories, a => a.Id == "DOCKER-UNPINNED-TAG");
    }
}
