using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.Parsers;

namespace DepAnalyzer.Tests.Parsers;

public class NuGetManifestParserTests
{
    private readonly NuGetManifestParser _parser = new();

    [Fact]
    public void CanParse_ReturnsTrueOnlyWhenCsprojPresent()
    {
        Assert.True(_parser.CanParse([new ManifestFileInput("MyApp.csproj", "<Project />")]));
        Assert.True(_parser.CanParse([new ManifestFileInput("src/MyApp/MyApp.CSPROJ", "<Project />")]));
        Assert.False(_parser.CanParse([new ManifestFileInput("package.json", "{}")]));
        Assert.False(_parser.CanParse([new ManifestFileInput("Directory.Packages.props", "<Project />")]));
        Assert.False(_parser.CanParse([]));
    }

    [Fact]
    public void Parse_SingleTargetCsproj_ClassifiesRuntimeDevAndTestScopes()
    {
        const string csproj = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net8.0</TargetFramework>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Newtonsoft.Json" Version="13.0.3" />
                <PackageReference Include="Serilog">
                  <Version>4.0.0</Version>
                </PackageReference>
                <PackageReference Include="SonarAnalyzer.CSharp" Version="9.32.0" PrivateAssets="all" />
                <PackageReference Include="Microsoft.EntityFrameworkCore.Design" Version="8.0.0">
                  <PrivateAssets>all</PrivateAssets>
                </PackageReference>
                <PackageReference Include="xunit" Version="2.9.3" />
                <PackageReference Include="NUnit" Version="4.1.0" />
                <PackageReference Include="MSTest.TestFramework" Version="3.5.0" />
                <PackageReference Include="Moq" Version="4.20.70" />
                <PackageReference Include="coverlet.collector" Version="6.0.4">
                  <PrivateAssets>all</PrivateAssets>
                </PackageReference>
                <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.14.1" />
              </ItemGroup>
            </Project>
            """;

        var result = _parser.Parse([new ManifestFileInput("Sample.Api.csproj", csproj)]);

        Assert.Equal(Ecosystem.NuGet, result.Ecosystem);
        Assert.Equal("Sample.Api", result.ProjectName);
        Assert.Equal("net8.0", result.TargetRuntime);
        Assert.Empty(result.Warnings);
        Assert.Equal(10, result.Dependencies.Count);

        var byName = result.Dependencies.ToDictionary(d => d.Name, StringComparer.OrdinalIgnoreCase);

        Assert.Equal("nuget:newtonsoft.json@13.0.3", byName["Newtonsoft.Json"].Id);
        Assert.Equal(DependencyScope.Runtime, byName["Newtonsoft.Json"].Scope);
        Assert.True(byName["Newtonsoft.Json"].IsDirect);
        Assert.Equal(["Sample.Api", "Newtonsoft.Json"], byName["Newtonsoft.Json"].DependencyChain);

        Assert.Equal("4.0.0", byName["Serilog"].CurrentVersion);
        Assert.Equal(DependencyScope.Runtime, byName["Serilog"].Scope);

        Assert.Equal(DependencyScope.Dev, byName["SonarAnalyzer.CSharp"].Scope);
        Assert.Equal(DependencyScope.Dev, byName["Microsoft.EntityFrameworkCore.Design"].Scope);

        Assert.Equal(DependencyScope.Test, byName["xunit"].Scope);
        Assert.Equal(DependencyScope.Test, byName["NUnit"].Scope);
        Assert.Equal(DependencyScope.Test, byName["MSTest.TestFramework"].Scope);
        Assert.Equal(DependencyScope.Test, byName["Moq"].Scope);
        Assert.Equal(DependencyScope.Test, byName["coverlet.collector"].Scope);
        Assert.Equal(DependencyScope.Test, byName["Microsoft.NET.Test.Sdk"].Scope);
    }

    [Theory]
    [InlineData("net8.0;net10.0", "net8.0")]
    [InlineData("net10.0;net8.0", "net8.0")]
    [InlineData("net8.0;netstandard2.0;net10.0", "netstandard2.0")]
    [InlineData("net8.0;net48", "net48")]
    [InlineData("net8.0;netcoreapp3.1", "netcoreapp3.1")]
    [InlineData("net8.0-windows;net8.0", "net8.0")]
    public void Parse_MultiTargetCsproj_SelectsLowestTfmAsTargetRuntime(string tfms, string expected)
    {
        var csproj = $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFrameworks>{tfms}</TargetFrameworks>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Polly" Version="8.4.1" />
              </ItemGroup>
            </Project>
            """;

        var result = _parser.Parse([new ManifestFileInput("MultiTarget.Lib.csproj", csproj)]);

        Assert.Equal(expected, result.TargetRuntime);
        Assert.Single(result.Dependencies);
    }

    [Fact]
    public void Parse_CpmDirectoryPackagesProps_ResolvesVersionsAndWarnsOnUnresolved()
    {
        const string csproj = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Serilog" />
                <PackageReference Include="newtonsoft.json" />
                <PackageReference Include="Missing.Package" />
                <PackageReference Include="Override.Pkg" VersionOverride="2.3.4" />
              </ItemGroup>
            </Project>
            """;

        const string props = """
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
              </PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="Serilog" Version="4.2.0" />
                <PackageVersion Include="Newtonsoft.Json" Version="13.0.3" />
                <PackageVersion Include="Override.Pkg" Version="1.0.0" />
              </ItemGroup>
            </Project>
            """;

        var result = _parser.Parse([
            new ManifestFileInput("CpmApp.csproj", csproj),
            new ManifestFileInput("Directory.Packages.props", props)
        ]);

        Assert.Equal(3, result.Dependencies.Count);

        var byName = result.Dependencies.ToDictionary(d => d.Name, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("4.2.0", byName["Serilog"].CurrentVersion);
        Assert.Equal("13.0.3", byName["newtonsoft.json"].CurrentVersion);
        Assert.Equal("nuget:newtonsoft.json@13.0.3", byName["newtonsoft.json"].Id);
        Assert.Equal("2.3.4", byName["Override.Pkg"].CurrentVersion);
        Assert.False(byName.ContainsKey("Missing.Package"));

        var warning = Assert.Single(result.Warnings);
        Assert.Equal(WarningCode.CpmVersionUnresolved, warning.Code);
        Assert.Equal(AnalysisStage.Parsing, warning.Stage);
        Assert.Equal("Missing.Package", warning.PackageName);
    }

    [Fact]
    public void Parse_PackageReferenceUpdate_AugmentsIncludeAndAddsStandaloneUpdate()
    {
        const string csproj = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net8.0</TargetFramework>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="StyleCop.Analyzers" Version="1.2.0" />
                <PackageReference Update="StyleCop.Analyzers" PrivateAssets="all" />
                <PackageReference Update="Standalone.Pkg" Version="3.1.0" />
              </ItemGroup>
            </Project>
            """;

        var result = _parser.Parse([new ManifestFileInput("UpdateSample.csproj", csproj)]);

        Assert.Equal(2, result.Dependencies.Count);
        var byName = result.Dependencies.ToDictionary(d => d.Name, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(DependencyScope.Dev, byName["StyleCop.Analyzers"].Scope);
        Assert.Equal("1.2.0", byName["StyleCop.Analyzers"].CurrentVersion);
        Assert.Equal("3.1.0", byName["Standalone.Pkg"].CurrentVersion);
        Assert.Equal(DependencyScope.Runtime, byName["Standalone.Pkg"].Scope);
    }

    [Fact]
    public void Parse_PackagesLockJson_ResolvesTransitivesAndShortestDependencyChain()
    {
        const string csproj = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFrameworks>net10.0;net8.0</TargetFrameworks>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Alpha" Version="1.0.0" />
                <PackageReference Include="Delta" Version="2.0.0" />
                <PackageReference Include="xunit" Version="2.9.3" />
              </ItemGroup>
            </Project>
            """;

        const string lockJson = """
            {
              "version": 1,
              "dependencies": {
                "net8.0": {
                  "Alpha": {
                    "type": "Direct",
                    "requested": "[1.0.0, )",
                    "resolved": "1.0.0",
                    "dependencies": {
                      "Beta": "1.0.0"
                    }
                  },
                  "Beta": {
                    "type": "Transitive",
                    "resolved": "1.0.0",
                    "dependencies": {
                      "Gamma": "1.0.0"
                    }
                  },
                  "Gamma": {
                    "type": "Transitive",
                    "resolved": "1.0.0",
                    "dependencies": {
                      "SharedLeaf": "3.0.0"
                    }
                  },
                  "Delta": {
                    "type": "Direct",
                    "requested": "[2.0.0, )",
                    "resolved": "2.0.0",
                    "dependencies": {
                      "SharedLeaf": "3.0.0"
                    }
                  },
                  "SharedLeaf": {
                    "type": "CentralTransitive",
                    "resolved": "3.0.0"
                  },
                  "xunit": {
                    "type": "Direct",
                    "requested": "[2.9.3, )",
                    "resolved": "2.9.3",
                    "dependencies": {
                      "TestHelper": "1.5.0",
                      "SharedLeaf": "3.0.0"
                    }
                  },
                  "TestHelper": {
                    "type": "Transitive",
                    "resolved": "1.5.0"
                  },
                  "LocalProject": {
                    "type": "Project",
                    "resolved": "1.0.0"
                  }
                },
                "net10.0": {
                  "OnlyNet10": {
                    "type": "Direct",
                    "resolved": "9.0.0"
                  }
                }
              }
            }
            """;

        var result = _parser.Parse([
            new ManifestFileInput("LockApp.csproj", csproj),
            new ManifestFileInput("packages.lock.json", lockJson)
        ]);

        Assert.Equal("net8.0", result.TargetRuntime);
        Assert.Empty(result.Warnings);

        var byName = result.Dependencies.ToDictionary(d => d.Name, StringComparer.OrdinalIgnoreCase);

        // Project references and non-baseline TFM entries excluded
        Assert.False(byName.ContainsKey("LocalProject"));
        Assert.False(byName.ContainsKey("OnlyNet10"));

        // Direct dependencies
        Assert.True(byName["Alpha"].IsDirect);
        Assert.Equal(["LockApp", "Alpha"], byName["Alpha"].DependencyChain);
        Assert.True(byName["Delta"].IsDirect);
        Assert.Equal(["LockApp", "Delta"], byName["Delta"].DependencyChain);
        Assert.True(byName["xunit"].IsDirect);
        Assert.Equal(DependencyScope.Test, byName["xunit"].Scope);

        // Shortest path chosen: LockApp -> Delta -> SharedLeaf (len 3) beats Alpha -> Beta -> Gamma -> SharedLeaf (len 5)
        var sharedLeaf = byName["SharedLeaf"];
        Assert.False(sharedLeaf.IsDirect);
        Assert.Equal("nuget:sharedleaf@3.0.0", sharedLeaf.Id);
        Assert.Equal(["LockApp", "Delta", "SharedLeaf"], sharedLeaf.DependencyChain);
        // Runtime scope wins over Test scope
        Assert.Equal(DependencyScope.Runtime, sharedLeaf.Scope);

        // Transitive reachable only via Test package inherits Test scope
        var testHelper = byName["TestHelper"];
        Assert.False(testHelper.IsDirect);
        Assert.Equal(DependencyScope.Test, testHelper.Scope);
        Assert.Equal(["LockApp", "xunit", "TestHelper"], testHelper.DependencyChain);
    }

    [Fact]
    public void Parse_MalformedInputs_ThrowFormatException()
    {
        Assert.Throws<FormatException>(() => _parser.Parse([]));
        Assert.Throws<FormatException>(() => _parser.Parse([new ManifestFileInput("Bad.csproj", "<Project><Broken")]));
        Assert.Throws<FormatException>(() => _parser.Parse([
            new ManifestFileInput("Ok.csproj", "<Project><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>"),
            new ManifestFileInput("Directory.Packages.props", "<Project><Broken")
        ]));
        Assert.Throws<FormatException>(() => _parser.Parse([
            new ManifestFileInput("Ok.csproj", "<Project><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>"),
            new ManifestFileInput("packages.lock.json", "{ not json")
        ]));
    }

    [Fact]
    public void Parse_NoTargetFrameworkAndMsBuildNamespace_ParsesSuccessfully()
    {
        const string csproj = """
            <Project xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
              <ItemGroup>
                <PackageReference Include="Dapper" Version="2.1.35" />
              </ItemGroup>
            </Project>
            """;

        var result = _parser.Parse([new ManifestFileInput("Legacy.csproj", csproj)]);

        Assert.Null(result.TargetRuntime);
        Assert.Equal("Legacy", result.ProjectName);
        var dep = Assert.Single(result.Dependencies);
        Assert.Equal("nuget:dapper@2.1.35", dep.Id);
        Assert.Equal(DependencyScope.Runtime, dep.Scope);
    }

    [Fact]
    public void Parse_PackagesLockJson_HandlesCyclesAndLongFormTargetKey()
    {
        const string csproj = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net8.0</TargetFramework>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="PkgA" Version="1.0.0" />
              </ItemGroup>
            </Project>
            """;

        const string lockJson = """
            {
              "version": 1,
              "dependencies": {
                ".NETCoreApp,Version=v8.0": {
                  "PkgA": {
                    "type": "Direct",
                    "resolved": "1.0.0",
                    "dependencies": {
                      "PkgB": "1.0.0"
                    }
                  },
                  "PkgB": {
                    "type": "Transitive",
                    "resolved": "1.0.0",
                    "dependencies": {
                      "PkgA": "1.0.0"
                    }
                  }
                }
              }
            }
            """;

        var result = _parser.Parse([
            new ManifestFileInput("CycleApp.csproj", csproj),
            new ManifestFileInput("packages.lock.json", lockJson)
        ]);

        Assert.Equal(2, result.Dependencies.Count);
        var byName = result.Dependencies.ToDictionary(d => d.Name, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(["CycleApp", "PkgA"], byName["PkgA"].DependencyChain);
        Assert.Equal(["CycleApp", "PkgA", "PkgB"], byName["PkgB"].DependencyChain);
        Assert.Equal(DependencyScope.Runtime, byName["PkgB"].Scope);
        Assert.Equal(1, byName["PkgA"].TotalDependencyChainCount);
        Assert.Equal(1, byName["PkgB"].TotalDependencyChainCount);
    }

    [Fact]
    public void Parse_PackagesLockJson_DiamondMultiParentGraph_CapturesAllUniqueChainsAndCapsAtTen()
    {
        var packageRefs = string.Join("\n", Enumerable.Range(1, 12).Select(i =>
            $"<PackageReference Include=\"Parent{i:D2}\" Version=\"1.0.0\" />"));
        var csproj = $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net8.0</TargetFramework>
              </PropertyGroup>
              <ItemGroup>
                {packageRefs}
              </ItemGroup>
            </Project>
            """;

        var lockParents = string.Join(",\n", Enumerable.Range(1, 12).Select(i =>
            $$"""
            "Parent{{i:D2}}": {
              "type": "Direct",
              "resolved": "1.0.0",
              "dependencies": { "SharedLeaf": "1.0.0" }
            }
            """));

        var lockJson = $$"""
            {
              "version": 1,
              "dependencies": {
                "net8.0": {
                  {{lockParents}},
                  "SharedLeaf": {
                    "type": "Transitive",
                    "resolved": "1.0.0"
                  }
                }
              }
            }
            """;

        var result = _parser.Parse([
            new ManifestFileInput("DiamondApp.csproj", csproj),
            new ManifestFileInput("packages.lock.json", lockJson)
        ]);

        var shared = Assert.Single(result.Dependencies, d => d.Name == "SharedLeaf");
        Assert.False(shared.IsDirect);
        Assert.Equal(12, shared.TotalDependencyChainCount);
        Assert.NotNull(shared.DependencyChains);
        Assert.Equal(10, shared.DependencyChains.Count);
        Assert.Equal(["DiamondApp", "Parent01", "SharedLeaf"], shared.DependencyChain);
        Assert.Equal(10, shared.DependencyChains.Select(c => c[1]).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }
}
