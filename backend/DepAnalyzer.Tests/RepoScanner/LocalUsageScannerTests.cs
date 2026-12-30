using DepAnalyzer.Api.Configuration;
using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.RepoScanner;
using Microsoft.Extensions.Options;

namespace DepAnalyzer.Tests.RepoScanner;

public sealed class LocalUsageScannerTests : IDisposable
{
    private readonly string _tempRoot;

    public LocalUsageScannerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"dep-analyzer-usage-{Guid.NewGuid():N}");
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
    public async Task ScanAsync_MatchesNpmImportRequireSubpathAndMultiline()
    {
        WriteFile(
            "src/index.ts",
            """
            import axios from 'axios';
            import {
              debounce,
              throttle
            } from "lodash/fp";
            import 'lodash/core';
            const other = require('axios-retry');
            const real = require("axios/lib/core");
            import type { AxiosInstance } from 'axios';
            """);

        WriteFile(
            "src/helper.cjs",
            """
            const lodash = require('lodash');
            const ignored = require('lodash-es');
            """);

        var targets = new[]
        {
            CreateTarget("npm:axios@0.27.2", "axios", Ecosystem.Npm, isDirect: true, SemVerJump.Major),
            CreateTarget("npm:lodash@4.17.20", "lodash", Ecosystem.Npm, isDirect: true, SemVerJump.Minor, [
                new BreakingChangeItem("5.0.0", "Breaking", "desc", [])
            ])
        };

        var scanner = CreateScanner();
        var result = await scanner.ScanAsync(_tempRoot, targets);

        Assert.Empty(result.Warnings);

        var axiosHits = result.LocationsByPackage["npm:axios@0.27.2"];
        Assert.Equal(3, axiosHits.Count);
        Assert.Contains(axiosHits, h => h.FilePath == "src/index.ts" && h.LineNumber == 1 && h.Snippet.Contains("import axios from 'axios'"));
        Assert.Contains(axiosHits, h => h.FilePath == "src/index.ts" && h.LineNumber == 8 && h.Snippet.Contains("require(\"axios/lib/core\")"));
        Assert.Contains(axiosHits, h => h.FilePath == "src/index.ts" && h.LineNumber == 9 && h.Snippet.Contains("import type { AxiosInstance } from 'axios'"));
        Assert.DoesNotContain(axiosHits, h => h.Snippet.Contains("axios-retry"));

        var lodashHits = result.LocationsByPackage["npm:lodash@4.17.20"];
        Assert.Equal(3, lodashHits.Count);
        Assert.Contains(lodashHits, h => h.FilePath == "src/index.ts" && h.LineNumber == 2 && h.Snippet.Contains("lodash/fp"));
        Assert.Contains(lodashHits, h => h.FilePath == "src/index.ts" && h.LineNumber == 6 && h.Snippet.Contains("import 'lodash/core'"));
        Assert.Contains(lodashHits, h => h.FilePath == "src/helper.cjs" && h.LineNumber == 1 && h.Snippet.Contains("require('lodash')"));
        Assert.DoesNotContain(lodashHits, h => h.Snippet.Contains("lodash-es"));
    }

    [Fact]
    public async Task ScanAsync_MatchesNuGetUsingGlobalUsingAndMatchedSymbolsWordBoundary()
    {
        WriteFile(
            "src/GlobalUsings.cs",
            """
            global using Newtonsoft.Json;
            global using Newtonsoft.JsonSchema;
            """);

        WriteFile(
            "src/Service.cs",
            """
            using Newtonsoft.Json.Linq;
            using Microsoft.Extensions.Logging;

            public sealed class Service
            {
                public void Run()
                {
                    LegacyDeserialize();
                    MyLegacyDeserialize();
                    LegacyDeserializeV2();
                }
            }
            """);

        var targets = new[]
        {
            CreateTarget(
                "nuget:newtonsoft.json@12.0.3",
                "Newtonsoft.Json",
                Ecosystem.NuGet,
                isDirect: true,
                SemVerJump.Major,
                [new BreakingChangeItem("13.0.0", "Removed API", "LegacyDeserialize removed", ["LegacyDeserialize"])]),
            CreateTarget(
                "nuget:microsoft.extensions.logging.abstractions@7.0.0",
                "Microsoft.Extensions.Logging.Abstractions",
                Ecosystem.NuGet,
                isDirect: true,
                SemVerJump.Major)
        };

        var scanner = CreateScanner();
        var result = await scanner.ScanAsync(_tempRoot, targets);

        var newtonsoftHits = result.LocationsByPackage["nuget:newtonsoft.json@12.0.3"];
        Assert.Equal(3, newtonsoftHits.Count);
        Assert.Contains(newtonsoftHits, h => h.FilePath == "src/GlobalUsings.cs" && h.LineNumber == 1);
        Assert.DoesNotContain(newtonsoftHits, h => h.Snippet.Contains("JsonSchema"));
        Assert.Contains(newtonsoftHits, h => h.FilePath == "src/Service.cs" && h.LineNumber == 1);
        Assert.Contains(newtonsoftHits, h => h.FilePath == "src/Service.cs" && h.LineNumber == 8 && h.Snippet == "LegacyDeserialize();");
        Assert.DoesNotContain(newtonsoftHits, h => h.Snippet.Contains("MyLegacyDeserialize"));
        Assert.DoesNotContain(newtonsoftHits, h => h.Snippet.Contains("LegacyDeserializeV2"));

        var loggingHits = result.LocationsByPackage["nuget:microsoft.extensions.logging.abstractions@7.0.0"];
        var loggingHit = Assert.Single(loggingHits);
        Assert.Equal("src/Service.cs", loggingHit.FilePath);
        Assert.Equal(2, loggingHit.LineNumber);
    }

    [Fact]
    public async Task ScanAsync_IgnoresNonDirectAndMinorWithoutBreakingChanges()
    {
        WriteFile(
            "src/app.ts",
            """
            import transitive from 'transitive-pkg';
            import minorOnly from 'minor-only';
            import majorDirect from 'major-direct';
            """);

        var targets = new[]
        {
            CreateTarget("npm:transitive-pkg@1.0.0", "transitive-pkg", Ecosystem.Npm, isDirect: false, SemVerJump.Major),
            CreateTarget("npm:minor-only@1.0.0", "minor-only", Ecosystem.Npm, isDirect: true, SemVerJump.Minor),
            CreateTarget("npm:major-direct@1.0.0", "major-direct", Ecosystem.Npm, isDirect: true, SemVerJump.Major)
        };

        var scanner = CreateScanner();
        var result = await scanner.ScanAsync(_tempRoot, targets);

        var onlyKey = Assert.Single(result.LocationsByPackage.Keys);
        Assert.Equal("npm:major-direct@1.0.0", onlyKey);
    }

    [Fact]
    public async Task ScanAsync_CapsLocationsAtConfiguredMaxPerPackage()
    {
        var lines = Enumerable.Range(1, 30)
            .Select(i => $"import x{i} from 'big-pkg/mod-{i}';");
        WriteFile("src/many.ts", string.Join('\n', lines));

        var targets = new[]
        {
            CreateTarget("npm:big-pkg@1.0.0", "big-pkg", Ecosystem.Npm, isDirect: true, SemVerJump.Major)
        };

        var scanner = CreateScanner(new AnalyzerOptions { MaxUsageLocationsPerPackage = 20 });
        var result = await scanner.ScanAsync(_tempRoot, targets);

        var hits = result.LocationsByPackage["npm:big-pkg@1.0.0"];
        Assert.Equal(20, hits.Count);
        Assert.Equal(1, hits[0].LineNumber);
        Assert.Equal(20, hits[^1].LineNumber);
    }

    [Fact]
    public async Task ScanAsync_SkipsOversizedFilesAndIgnoredDirectories()
    {
        WriteFile("src/small.ts", "import target from 'target-pkg';");
        WriteFile("src/large.ts", "import target from 'target-pkg';\n" + new string('/', 300));
        WriteFile("node_modules/a/index.js", "require('target-pkg');");
        WriteFile("dist/bundle.js", "require('target-pkg');");
        WriteFile("build/out.js", "require('target-pkg');");
        WriteFile(".next/page.js", "require('target-pkg');");
        WriteFile("coverage/report.js", "require('target-pkg');");
        WriteFile("bin/app.cs", "using TargetPkg;");
        WriteFile("obj/gen.cs", "using TargetPkg;");
        WriteFile(".git/hook.js", "require('target-pkg');");

        var targets = new[]
        {
            CreateTarget("npm:target-pkg@1.0.0", "target-pkg", Ecosystem.Npm, isDirect: true, SemVerJump.Major),
            CreateTarget("nuget:targetpkg@1.0.0", "TargetPkg", Ecosystem.NuGet, isDirect: true, SemVerJump.Major)
        };

        var scanner = CreateScanner(new AnalyzerOptions { MaxFileSizeBytes = 150 });
        var result = await scanner.ScanAsync(_tempRoot, targets);

        var npmHits = Assert.Single(result.LocationsByPackage["npm:target-pkg@1.0.0"]);
        Assert.Equal("src/small.ts", npmHits.FilePath);
        Assert.False(result.LocationsByPackage.ContainsKey("nuget:targetpkg@1.0.0"));
    }

    [Fact]
    public async Task ScanAsync_SkipsSymlinks()
    {
        var outsideDir = Path.Combine(Path.GetTempPath(), $"dep-analyzer-usage-outside-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outsideDir);
        try
        {
            var outsideFile = Path.Combine(outsideDir, "secret.ts");
            await File.WriteAllTextAsync(outsideFile, "import pkg from 'sym-pkg';");

            WriteFile("src/local.ts", "import pkg from 'sym-pkg';");
            var linkFile = Path.Combine(_tempRoot, "src", "linked.ts");
            var linkDir = Path.Combine(_tempRoot, "linked-dir");

            if (!TryCreateFileSymlink(linkFile, outsideFile) || !TryCreateDirectorySymlink(linkDir, outsideDir))
            {
                return;
            }

            var targets = new[]
            {
                CreateTarget("npm:sym-pkg@1.0.0", "sym-pkg", Ecosystem.Npm, isDirect: true, SemVerJump.Major)
            };

            var scanner = CreateScanner();
            var result = await scanner.ScanAsync(_tempRoot, targets);

            var hit = Assert.Single(result.LocationsByPackage["npm:sym-pkg@1.0.0"]);
            Assert.Equal("src/local.ts", hit.FilePath);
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
    public async Task ScanAsync_EmitsUsageScanTruncatedWhenMaxFilesToScanReached()
    {
        for (var i = 0; i < 8; i++)
        {
            WriteFile($"src/f{i}.ts", "import pkg from 'cap-pkg';");
        }

        var targets = new[]
        {
            CreateTarget("npm:cap-pkg@1.0.0", "cap-pkg", Ecosystem.Npm, isDirect: true, SemVerJump.Major)
        };

        var scanner = CreateScanner(new AnalyzerOptions { MaxFilesToScan = 3 });
        var result = await scanner.ScanAsync(_tempRoot, targets);

        var warning = Assert.Single(result.Warnings);
        Assert.Equal(WarningCode.UsageScanTruncated, warning.Code);
        Assert.Equal(AnalysisStage.Usage, warning.Stage);
        Assert.Equal(3, result.LocationsByPackage["npm:cap-pkg@1.0.0"].Count);
    }

    [Fact]
    public async Task ScanAsync_ScansVulnerableDirectPackagesAcrossAllSemVerJumps_AndSkipsTransitive()
    {
        WriteFile(
            "src/app.ts",
            """
            import patchVuln from 'patch-vuln';
            import minorVuln from 'minor-vuln';
            import noneVuln from 'none-vuln';
            import preVuln from 'pre-vuln';
            import transVuln from 'trans-vuln';
            import cleanMinor from 'clean-minor';
            """);

        WriteFile(
            "src/Service.cs",
            """
            using VulnNuget.Client;
            public class Service { }
            """);

        var targets = new[]
        {
            CreateTarget("npm:patch-vuln@1.0.0", "patch-vuln", Ecosystem.Npm, isDirect: true, SemVerJump.Patch, hasSecurityAdvisories: true),
            CreateTarget("npm:minor-vuln@1.0.0", "minor-vuln", Ecosystem.Npm, isDirect: true, SemVerJump.Minor, hasSecurityAdvisories: true),
            CreateTarget("npm:none-vuln@1.0.0", "none-vuln", Ecosystem.Npm, isDirect: true, SemVerJump.None, hasSecurityAdvisories: true),
            CreateTarget("npm:pre-vuln@1.0.0", "pre-vuln", Ecosystem.Npm, isDirect: true, SemVerJump.Prerelease, hasSecurityAdvisories: true),
            CreateTarget("npm:trans-vuln@1.0.0", "trans-vuln", Ecosystem.Npm, isDirect: false, SemVerJump.Patch, hasSecurityAdvisories: true),
            CreateTarget("npm:clean-minor@1.0.0", "clean-minor", Ecosystem.Npm, isDirect: true, SemVerJump.Minor, hasSecurityAdvisories: false),
            CreateTarget("nuget:vulnnuget.client@1.0.0", "VulnNuget.Client", Ecosystem.NuGet, isDirect: true, SemVerJump.Patch, hasSecurityAdvisories: true)
        };

        var scanner = CreateScanner();
        var result = await scanner.ScanAsync(_tempRoot, targets);

        Assert.Empty(result.Warnings);
        Assert.Equal(5, result.LocationsByPackage.Count);
        Assert.Single(result.LocationsByPackage["npm:patch-vuln@1.0.0"]);
        Assert.Single(result.LocationsByPackage["npm:minor-vuln@1.0.0"]);
        Assert.Single(result.LocationsByPackage["npm:none-vuln@1.0.0"]);
        Assert.Single(result.LocationsByPackage["npm:pre-vuln@1.0.0"]);
        Assert.Single(result.LocationsByPackage["nuget:vulnnuget.client@1.0.0"]);
        Assert.False(result.LocationsByPackage.ContainsKey("npm:trans-vuln@1.0.0"));
        Assert.False(result.LocationsByPackage.ContainsKey("npm:clean-minor@1.0.0"));
    }

    [Fact]
    public async Task ScanAsync_EnforcesCapsAndGuardrailsForVulnerableOnlyTargets()
    {
        var lines = Enumerable.Range(1, 30)
            .Select(i => $"import x{i} from 'vuln-big/mod-{i}';");
        WriteFile("src/many.ts", string.Join('\n', lines));
        WriteFile("src/large.ts", "import x from 'vuln-big';\n" + new string('/', 300));
        WriteFile("node_modules/ignored/index.js", "require('vuln-big');");

        for (var i = 0; i < 6; i++)
        {
            WriteFile($"src/extra-{i}.ts", "import x from 'vuln-big';");
        }

        var targets = new[]
        {
            CreateTarget("npm:vuln-big@1.0.0", "vuln-big", Ecosystem.Npm, isDirect: true, SemVerJump.Patch, hasSecurityAdvisories: true)
        };

        var capScanner = CreateScanner(new AnalyzerOptions { MaxUsageLocationsPerPackage = 20, MaxFileSizeBytes = 1024 * 1024 });
        var capResult = await capScanner.ScanAsync(_tempRoot, targets);
        Assert.Equal(20, capResult.LocationsByPackage["npm:vuln-big@1.0.0"].Count);
        Assert.DoesNotContain(capResult.LocationsByPackage["npm:vuln-big@1.0.0"], h => h.FilePath.Contains("node_modules"));

        var sizeAndCountScanner = CreateScanner(new AnalyzerOptions { MaxFilesToScan = 3, MaxFileSizeBytes = 150 });
        var truncatedResult = await sizeAndCountScanner.ScanAsync(_tempRoot, targets);
        var warning = Assert.Single(truncatedResult.Warnings);
        Assert.Equal(WarningCode.UsageScanTruncated, warning.Code);
        Assert.Equal(AnalysisStage.Usage, warning.Stage);
    }

    private static LocalUsageScanner CreateScanner(AnalyzerOptions? options = null) =>
        new(Options.Create(options ?? new AnalyzerOptions()));

    private static UsageScanTarget CreateTarget(
        string key,
        string name,
        Ecosystem ecosystem,
        bool isDirect,
        SemVerJump jump,
        IReadOnlyList<BreakingChangeItem>? breakingChanges = null,
        bool hasSecurityAdvisories = false) =>
        new(key, name, ecosystem, isDirect, jump, breakingChanges ?? [], hasSecurityAdvisories);

    private void WriteFile(string relativePath, string content)
    {
        var full = Path.Combine(_tempRoot, relativePath);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllText(full, content);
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
