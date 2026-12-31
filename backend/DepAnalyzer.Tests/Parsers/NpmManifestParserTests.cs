using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.Parsers;

namespace DepAnalyzer.Tests.Parsers;

public class NpmManifestParserTests
{
    private readonly NpmManifestParser _parser = new();

    [Fact]
    public void CanParse_DetectsNpmManifestsAndRejectsOthers()
    {
        Assert.Equal(Ecosystem.Npm, _parser.Ecosystem);
        Assert.True(_parser.CanParse([new ManifestFileInput("package-lock.json", "{}")]));
        Assert.True(_parser.CanParse([new ManifestFileInput("frontend/package.json", "{}")]));
        Assert.False(_parser.CanParse([new ManifestFileInput("App.csproj", "<Project />")]));
        Assert.False(_parser.CanParse([]));
    }

    [Fact]
    public void Parse_LockfileV2_InfersDirectAndTransitiveDependenciesAndEnginesNode()
    {
        const string lockfileV2 = """
        {
          "name": "web-app",
          "lockfileVersion": 2,
          "requires": true,
          "packages": {
            "": {
              "name": "web-app",
              "version": "1.0.0",
              "dependencies": {
                "express": "^4.18.2"
              },
              "devDependencies": {
                "vitest": "^1.0.0"
              },
              "engines": {
                "node": ">=20.0.0"
              }
            },
            "node_modules/express": {
              "version": "4.18.2",
              "dependencies": {
                "debug": "2.6.9"
              }
            },
            "node_modules/debug": {
              "version": "2.6.9"
            },
            "node_modules/vitest": {
              "version": "1.2.0",
              "dev": true,
              "dependencies": {
                "vite": "^5.0.0"
              }
            },
            "node_modules/vite": {
              "version": "5.0.10",
              "dev": true
            }
          }
        }
        """;

        var result = _parser.Parse([new ManifestFileInput("package-lock.json", lockfileV2)]);

        Assert.Equal(Ecosystem.Npm, result.Ecosystem);
        Assert.Equal("web-app", result.ProjectName);
        Assert.Equal(">=20.0.0", result.TargetRuntime);
        Assert.Empty(result.Warnings);
        Assert.Equal(4, result.Dependencies.Count);

        var express = Assert.Single(result.Dependencies, d => d.Id == "npm:express@4.18.2");
        Assert.True(express.IsDirect);
        Assert.Equal(DependencyScope.Runtime, express.Scope);
        Assert.Equal(["express"], express.DependencyChain);

        var debug = Assert.Single(result.Dependencies, d => d.Id == "npm:debug@2.6.9");
        Assert.False(debug.IsDirect);
        Assert.Equal(DependencyScope.Runtime, debug.Scope);
        Assert.Equal(["express", "debug"], debug.DependencyChain);

        var vitest = Assert.Single(result.Dependencies, d => d.Id == "npm:vitest@1.2.0");
        Assert.True(vitest.IsDirect);
        Assert.Equal(DependencyScope.Dev, vitest.Scope);
        Assert.Equal(["vitest"], vitest.DependencyChain);

        var vite = Assert.Single(result.Dependencies, d => d.Id == "npm:vite@5.0.10");
        Assert.False(vite.IsDirect);
        Assert.Equal(DependencyScope.Dev, vite.Scope);
        Assert.Equal(["vitest", "vite"], vite.DependencyChain);
    }

    [Fact]
    public void Parse_LockfileV3WithCompanionPackageJson_MergesDirectScopesAndEngines()
    {
        const string lockfileV3 = """
        {
          "name": "lockfile-name",
          "lockfileVersion": 3,
          "requires": true,
          "packages": {
            "": {
              "name": "lockfile-name",
              "dependencies": {
                "@scope/core": "^2.0.0"
              }
            },
            "node_modules/@scope/core": {
              "version": "2.1.0",
              "dev": true,
              "dependencies": {
                "shared": "1.0.0"
              }
            },
            "node_modules/shared": {
              "version": "1.0.0",
              "dev": true
            },
            "node_modules/eslint": {
              "version": "8.57.0",
              "dev": true
            },
            "node_modules/local-pkg": {
              "resolved": "packages/local-pkg",
              "link": true
            }
          }
        }
        """;

        const string packageJson = """
        {
          "name": "companion-app",
          "engines": {
            "node": ">=18.18.0 <22"
          },
          "dependencies": {
            "@scope/core": "^2.0.0"
          },
          "devDependencies": {
            "eslint": "^8.57.0"
          }
        }
        """;

        var result = _parser.Parse([
            new ManifestFileInput("apps/web/package-lock.json", lockfileV3),
            new ManifestFileInput("apps/web/package.json", packageJson)
        ]);

        Assert.Equal("companion-app", result.ProjectName);
        Assert.Equal(">=18.18.0 <22", result.TargetRuntime);
        Assert.Empty(result.Warnings);
        Assert.Equal(3, result.Dependencies.Count);

        var core = Assert.Single(result.Dependencies, d => d.Id == "npm:@scope/core@2.1.0");
        Assert.True(core.IsDirect);
        Assert.Equal(DependencyScope.Runtime, core.Scope);
        Assert.Equal(["@scope/core"], core.DependencyChain);

        var shared = Assert.Single(result.Dependencies, d => d.Id == "npm:shared@1.0.0");
        Assert.False(shared.IsDirect);
        Assert.Equal(DependencyScope.Runtime, shared.Scope);
        Assert.Equal(["@scope/core", "shared"], shared.DependencyChain);

        var eslint = Assert.Single(result.Dependencies, d => d.Id == "npm:eslint@8.57.0");
        Assert.True(eslint.IsDirect);
        Assert.Equal(DependencyScope.Dev, eslint.Scope);
        Assert.Equal(["eslint"], eslint.DependencyChain);
    }

    [Fact]
    public void Parse_DeduplicatesSameNameVersionWithShortestChainAndElevatedScope_KeepsDistinctVersions()
    {
        const string lockfileV3 = """
        {
          "name": "dedupe-app",
          "lockfileVersion": 3,
          "packages": {
            "": {
              "dependencies": {
                "app-lib": "^1.0.0"
              },
              "devDependencies": {
                "test-tool": "^1.0.0"
              }
            },
            "node_modules/test-tool": {
              "version": "1.0.0",
              "dev": true,
              "dependencies": {
                "semver": "5.7.2"
              }
            },
            "node_modules/test-tool/node_modules/semver": {
              "version": "5.7.2",
              "dev": true
            },
            "node_modules/app-lib": {
              "version": "1.0.0",
              "dependencies": {
                "mid-lib": "1.0.0",
                "semver": "7.5.4"
              }
            },
            "node_modules/mid-lib": {
              "version": "1.0.0",
              "dependencies": {
                "semver": "5.7.2"
              }
            },
            "node_modules/mid-lib/node_modules/semver": {
              "version": "5.7.2"
            },
            "node_modules/semver": {
              "version": "7.5.4"
            }
          }
        }
        """;

        var result = _parser.Parse([new ManifestFileInput("package-lock.json", lockfileV3)]);

        var semver5 = Assert.Single(result.Dependencies, d => d.Id == "npm:semver@5.7.2");
        Assert.False(semver5.IsDirect);
        // Runtime wins over Dev, while shortest chain (length 2 via test-tool) is preserved.
        Assert.Equal(DependencyScope.Runtime, semver5.Scope);
        Assert.Equal(["test-tool", "semver"], semver5.DependencyChain);

        var semver7 = Assert.Single(result.Dependencies, d => d.Id == "npm:semver@7.5.4");
        Assert.False(semver7.IsDirect);
        Assert.Equal(DependencyScope.Runtime, semver7.Scope);
        Assert.Equal(["app-lib", "semver"], semver7.DependencyChain);
    }

    [Fact]
    public void Parse_DuplicateNestedWithoutDirectEntry_MergesDirectFlagWhenOneOccurrenceIsDirect()
    {
        const string lockfile = """
        {
          "name": "mixed-direct",
          "lockfileVersion": 3,
          "packages": {
            "": {
              "dependencies": {
                "SharedPkg": "^1.2.3",
                "parent": "^1.0.0"
              }
            },
            "node_modules/SharedPkg": {
              "version": "1.2.3"
            },
            "node_modules/parent": {
              "version": "1.0.0",
              "dependencies": {
                "sharedpkg": "1.2.3"
              }
            },
            "node_modules/parent/node_modules/sharedpkg": {
              "version": "1.2.3"
            }
          }
        }
        """;

        var result = _parser.Parse([new ManifestFileInput("package-lock.json", lockfile)]);

        var shared = Assert.Single(result.Dependencies, d => d.Id == "npm:sharedpkg@1.2.3");
        Assert.True(shared.IsDirect);
        Assert.Equal(DependencyScope.Runtime, shared.Scope);
        Assert.Equal(["SharedPkg"], shared.DependencyChain);
    }

    [Fact]
    public void Parse_PackageJsonOnly_NormalizesSemVerRangesAndEmitsLockfileMissingWarning()
    {
        const string packageJson = """
        {
          "name": "fallback-app",
          "engines": {
            "node": ">=20"
          },
          "dependencies": {
            "react": "^18.2.0",
            "lodash": "~4.17.21",
            "axios": ">=1.6.0 <2.0.0",
            "dayjs": "1.11.10"
          },
          "devDependencies": {
            "typescript": "^5.4.0-beta",
            "react": "^18.2.0",
            "eslint": "8.x"
          }
        }
        """;

        var result = _parser.Parse([new ManifestFileInput("package.json", packageJson)]);

        Assert.Equal(Ecosystem.Npm, result.Ecosystem);
        Assert.Equal("fallback-app", result.ProjectName);
        Assert.Equal(">=20", result.TargetRuntime);

        var warning = Assert.Single(result.Warnings);
        Assert.Equal(WarningCode.LockfileMissing, warning.Code);
        Assert.Equal(AnalysisStage.Parsing, warning.Stage);

        Assert.Equal(6, result.Dependencies.Count);

        var react = Assert.Single(result.Dependencies, d => d.Id == "npm:react@18.2.0");
        Assert.True(react.IsDirect);
        Assert.Equal(DependencyScope.Runtime, react.Scope);
        Assert.Equal(["react"], react.DependencyChain);

        Assert.Contains(result.Dependencies, d => d.Id == "npm:lodash@4.17.21" && d.Scope == DependencyScope.Runtime);
        Assert.Contains(result.Dependencies, d => d.Id == "npm:axios@1.6.0" && d.Scope == DependencyScope.Runtime);
        Assert.Contains(result.Dependencies, d => d.Id == "npm:dayjs@1.11.10" && d.Scope == DependencyScope.Runtime);
        Assert.Contains(result.Dependencies, d => d.Id == "npm:typescript@5.4.0-beta" && d.Scope == DependencyScope.Dev);
        Assert.Contains(result.Dependencies, d => d.Id == "npm:eslint@8.0.0" && d.Scope == DependencyScope.Dev);
    }

    [Fact]
    public void Parse_MalformedJson_ThrowsFormatException()
    {
        var ex = Assert.Throws<FormatException>(() =>
            _parser.Parse([new ManifestFileInput("package-lock.json", "{ not valid json")]));

        Assert.Contains("package-lock.json", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parse_UnsupportedLockfileVersion_ThrowsFormatException()
    {
        const string lockfileV1 = """
        {
          "name": "legacy-app",
          "lockfileVersion": 1,
          "dependencies": {
            "lodash": {
              "version": "4.17.21"
            }
          }
        }
        """;

        var ex = Assert.Throws<FormatException>(() =>
            _parser.Parse([new ManifestFileInput("package-lock.json", lockfileV1)]));

        Assert.Contains("lockfileVersion", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("2", ex.Message);
        Assert.Contains("3", ex.Message);
    }

    [Fact]
    public void Parse_MissingPackagesMap_ThrowsFormatException()
    {
        const string lockfileNoPackages = """
        {
          "name": "broken-lock",
          "lockfileVersion": 3
        }
        """;

        var ex = Assert.Throws<FormatException>(() =>
            _parser.Parse([new ManifestFileInput("package-lock.json", lockfileNoPackages)]));

        Assert.Contains("packages", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parse_NoSupportedFiles_ThrowsFormatException()
    {
        Assert.Throws<FormatException>(() =>
            _parser.Parse([new ManifestFileInput("MyApp.csproj", "<Project />")]));
    }

    [Theory]
    [InlineData("^1.2.3", "1.2.3")]
    [InlineData("~2.4.1", "2.4.1")]
    [InlineData(">=18.2.0", "18.2.0")]
    [InlineData(">=18.2.0 <19.0.0", "18.2.0")]
    [InlineData("1.2.3", "1.2.3")]
    [InlineData("v1.2.3", "1.2.3")]
    [InlineData("1.2.x", "1.2.0")]
    [InlineData("1.*", "1.0.0")]
    [InlineData("1.2", "1.2.0")]
    [InlineData("1.2.3-rc.1+build.4", "1.2.3-rc.1+build.4")]
    [InlineData("^1.0.0 || ^2.0.0", "1.0.0")]
    [InlineData("npm:lodash@^4.17.21", "4.17.21")]
    [InlineData("*", "0.0.0")]
    [InlineData("latest", "0.0.0")]
    public void Parse_PackageJsonOnly_NormalizesCommonSemVerRanges(string range, string expectedVersion)
    {
        var packageJson = $$"""
        {
          "name": "range-test",
          "dependencies": {
            "sample-pkg": "{{range}}"
          }
        }
        """;

        var result = _parser.Parse([new ManifestFileInput("package.json", packageJson)]);

        var dep = Assert.Single(result.Dependencies);
        Assert.Equal(expectedVersion, dep.CurrentVersion);
        Assert.Equal($"npm:sample-pkg@{expectedVersion}", dep.Id);
    }

    [Fact]
    public void Parse_DiamondMultiParentGraph_CapturesAllUniqueChainsAndKeepsShortestFirst()
    {
        const string lockfile = """
        {
          "name": "diamond-app",
          "lockfileVersion": 3,
          "packages": {
            "": {
              "dependencies": {
                "parent-a": "^1.0.0",
                "parent-b": "^1.0.0",
                "parent-c": "^1.0.0"
              }
            },
            "node_modules/parent-a": {
              "version": "1.0.0",
              "dependencies": {
                "mid": "1.0.0"
              }
            },
            "node_modules/mid": {
              "version": "1.0.0",
              "dependencies": {
                "leaf": "1.0.0"
              }
            },
            "node_modules/parent-b": {
              "version": "1.0.0",
              "dependencies": {
                "leaf": "1.0.0"
              }
            },
            "node_modules/parent-c": {
              "version": "1.0.0",
              "dependencies": {
                "leaf": "1.0.0"
              }
            },
            "node_modules/parent-c/node_modules/leaf": {
              "version": "1.0.0"
            },
            "node_modules/leaf": {
              "version": "1.0.0"
            }
          }
        }
        """;

        var result = _parser.Parse([new ManifestFileInput("package-lock.json", lockfile)]);

        var leaf = Assert.Single(result.Dependencies, d => d.Id == "npm:leaf@1.0.0");
        Assert.False(leaf.IsDirect);
        Assert.Equal(["parent-b", "leaf"], leaf.DependencyChain);
        Assert.Equal(3, leaf.TotalDependencyChainCount);
        Assert.NotNull(leaf.DependencyChains);
        Assert.Equal(3, leaf.DependencyChains.Count);
        Assert.Contains(leaf.DependencyChains, c => c.SequenceEqual(["parent-a", "mid", "leaf"]));
        Assert.Contains(leaf.DependencyChains, c => c.SequenceEqual(["parent-b", "leaf"]));
        Assert.Contains(leaf.DependencyChains, c => c.SequenceEqual(["parent-c", "leaf"]));
    }

    [Fact]
    public void Parse_CapsChainsAtTenWhilePrioritizingDistinctDirectParents()
    {
        var rootDeps = string.Join(",\n", Enumerable.Range(1, 12).Select(i => $"\"parent-{i:D2}\": \"1.0.0\""));
        var parentEntries = string.Join(",\n", Enumerable.Range(1, 12).Select(i =>
            $$"""
            "node_modules/parent-{{i:D2}}": {
              "version": "1.0.0",
              "dependencies": { "shared": "1.0.0" }
            }
            """));

        var lockfile = $$"""
        {
          "name": "fan-in-app",
          "lockfileVersion": 3,
          "packages": {
            "": {
              "dependencies": {
                {{rootDeps}}
              }
            },
            {{parentEntries}},
            "node_modules/shared": {
              "version": "1.0.0"
            }
          }
        }
        """;

        var result = _parser.Parse([new ManifestFileInput("package-lock.json", lockfile)]);
        var shared = Assert.Single(result.Dependencies, d => d.Id == "npm:shared@1.0.0");

        Assert.Equal(12, shared.TotalDependencyChainCount);
        Assert.NotNull(shared.DependencyChains);
        Assert.Equal(10, shared.DependencyChains.Count);
        Assert.Equal(10, shared.DependencyChains.Select(c => c[0]).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(shared.DependencyChain, shared.DependencyChains[0]);
    }

    [Fact]
    public void Parse_CyclicGraph_TerminatesCleanlyWithoutDuplicateCyclePaths()
    {
        const string lockfile = """
        {
          "name": "cycle-app",
          "lockfileVersion": 3,
          "packages": {
            "": {
              "dependencies": { "pkg-a": "1.0.0" }
            },
            "node_modules/pkg-a": {
              "version": "1.0.0",
              "dependencies": { "pkg-b": "1.0.0" }
            },
            "node_modules/pkg-b": {
              "version": "1.0.0",
              "dependencies": { "pkg-a": "1.0.0" }
            }
          }
        }
        """;

        var result = _parser.Parse([new ManifestFileInput("package-lock.json", lockfile)]);

        var pkgA = Assert.Single(result.Dependencies, d => d.Id == "npm:pkg-a@1.0.0");
        Assert.Equal(["pkg-a"], pkgA.DependencyChain);
        Assert.Equal(1, pkgA.TotalDependencyChainCount);

        var pkgB = Assert.Single(result.Dependencies, d => d.Id == "npm:pkg-b@1.0.0");
        Assert.Equal(["pkg-a", "pkg-b"], pkgB.DependencyChain);
        Assert.Equal(1, pkgB.TotalDependencyChainCount);
    }
}
