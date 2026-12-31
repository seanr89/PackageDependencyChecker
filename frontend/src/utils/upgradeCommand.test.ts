import { describe, expect, it } from 'vitest';
import type { PackageAnalysisResult } from '../types/analysis';
import { getManualUpgradeCommand } from './upgradeCommand';

function makePackage(
  overrides: Partial<PackageAnalysisResult> = {},
): PackageAnalysisResult {
  return {
    id: 'npm:axios@0.27.2',
    name: 'axios',
    ecosystem: 'npm',
    currentVersion: '0.27.2',
    latestVersion: '1.7.9',
    latestCompatibleVersion: undefined,
    semVerJump: 'Major',
    isDirect: true,
    scope: 'runtime',
    dependencyChain: ['app', 'axios'],
    riskLevel: 'High',
    riskScore: 70,
    riskFactors: [],
    securityAdvisories: [],
    breakingChanges: [],
    usageLocations: [],
    ...overrides,
  };
}

describe('getManualUpgradeCommand', () => {
  it('returns null when package is up to date', () => {
    expect(
      getManualUpgradeCommand(
        makePackage({
          semVerJump: 'None',
          currentVersion: '1.7.9',
          latestVersion: '1.7.9',
        }),
      ),
    ).toBeNull();
  });

  it('returns null when currentVersion already matches targetVersion', () => {
    expect(
      getManualUpgradeCommand(
        makePackage({
          semVerJump: 'Major',
          currentVersion: '1.6.8',
          latestVersion: '2.0.0',
          latestCompatibleVersion: '1.6.8',
        }),
      ),
    ).toBeNull();
  });

  it('generates npm install command for direct runtime package using latestCompatibleVersion', () => {
    const result = getManualUpgradeCommand(
      makePackage({
        name: 'axios',
        latestVersion: '1.7.9',
        latestCompatibleVersion: '1.6.8',
      }),
    );

    expect(result).toEqual({
      command: 'npm install axios@1.6.8',
    });
  });

  it('generates npm install --save-dev command for dev and test scoped packages', () => {
    const devResult = getManualUpgradeCommand(
      makePackage({
        name: '@types/node',
        scope: 'dev',
        latestVersion: '22.10.0',
      }),
    );
    expect(devResult).toEqual({
      command: 'npm install --save-dev @types/node@22.10.0',
    });

    const testResult = getManualUpgradeCommand(
      makePackage({
        name: 'vitest',
        scope: 'test',
        latestVersion: '3.0.0',
      }),
    );
    expect(testResult).toEqual({
      command: 'npm install --save-dev vitest@3.0.0',
    });
  });

  it('includes a transitive note for transitive npm packages', () => {
    const result = getManualUpgradeCommand(
      makePackage({
        name: 'follow-redirects',
        isDirect: false,
        latestVersion: '1.15.9',
      }),
    );

    expect(result?.command).toBe('npm install follow-redirects@1.15.9');
    expect(result?.strategy).toBe('override');
    expect(result?.overrideSnippet).toBe('"overrides": { "follow-redirects": "1.15.9" }');
    expect(result?.note).toMatch(/Transitive dependency/i);
  });

  it('recommends upgrading the best direct parent for transitive npm packages with override alternative', () => {
    const result = getManualUpgradeCommand(
      makePackage({
        name: 'follow-redirects',
        isDirect: false,
        latestVersion: '1.15.9',
        parentRecommendations: [
          {
            parentPackageId: 'npm:axios@0.27.2',
            parentName: 'axios',
            parentCurrentVersion: '0.27.2',
            parentLatestVersion: '1.7.9',
            parentLatestCompatibleVersion: '1.7.9',
            parentSemVerJump: 'Major',
            parentRiskLevel: 'Medium',
            parentScope: 'runtime',
            isDirectChild: true,
            resolutionLikelihood: 'bumps-version',
            targetDependencyRange: '^1.15.6',
            summary: 'Upgrading axios bumps follow-redirects.',
            paths: [['axios', 'follow-redirects']],
          },
          {
            parentPackageId: 'npm:old-client@1.0.0',
            parentName: 'old-client',
            parentCurrentVersion: '1.0.0',
            parentLatestVersion: '1.0.0',
            parentSemVerJump: 'None',
            parentRiskLevel: 'Low',
            parentScope: 'runtime',
            isDirectChild: true,
            resolutionLikelihood: 'unlikely',
            summary: 'Already up to date.',
            paths: [['old-client', 'follow-redirects']],
          },
        ],
      }),
    );

    expect(result?.strategy).toBe('parent-upgrade');
    expect(result?.command).toBe('npm install axios@1.7.9');
    expect(result?.recommendedParentName).toBe('axios');
    expect(result?.recommendedParentVersion).toBe('1.7.9');
    expect(result?.overrideSnippet).toBe('"overrides": { "follow-redirects": "1.15.9" }');
    expect(result?.note).toMatch(/1 other direct parent also pulls in this package/i);
  });

  it('falls back to override strategy for transitive npm packages when all parents are unlikely', () => {
    const result = getManualUpgradeCommand(
      makePackage({
        name: 'mini-dep',
        isDirect: false,
        latestVersion: '2.0.0',
        parentRecommendations: [
          {
            parentPackageId: 'npm:pinned-parent@1.0.0',
            parentName: 'pinned-parent',
            parentCurrentVersion: '1.0.0',
            parentLatestVersion: '1.0.0',
            parentSemVerJump: 'None',
            parentRiskLevel: 'Low',
            parentScope: 'runtime',
            isDirectChild: true,
            resolutionLikelihood: 'unlikely',
            summary: 'Already up to date.',
            paths: [['pinned-parent', 'mini-dep']],
          },
        ],
      }),
    );

    expect(result?.strategy).toBe('override');
    expect(result?.command).toBe('npm install mini-dep@2.0.0');
    expect(result?.note).toMatch(/no direct parent upgrade is likely/i);
    expect(result?.overrideSnippet).toBe('"overrides": { "mini-dep": "2.0.0" }');
  });

  it('recommends upgrading the direct parent for transitive NuGet packages with PackageReference fallback', () => {
    const result = getManualUpgradeCommand(
      makePackage({
        id: 'nuget:system.text.json@7.0.0',
        name: 'System.Text.Json',
        ecosystem: 'nuget',
        isDirect: false,
        currentVersion: '7.0.0',
        latestVersion: '8.0.5',
        parentRecommendations: [
          {
            parentPackageId: 'nuget:my.lib@1.0.0',
            parentName: 'My.Lib',
            parentCurrentVersion: '1.0.0',
            parentLatestVersion: '2.0.0',
            parentLatestCompatibleVersion: '2.0.0',
            parentSemVerJump: 'Major',
            parentRiskLevel: 'Low',
            parentScope: 'runtime',
            isDirectChild: true,
            resolutionLikelihood: 'eliminates',
            summary: 'Drops System.Text.Json dependency.',
            paths: [['Api', 'My.Lib', 'System.Text.Json']],
          },
        ],
      }),
      'backend/Api/Api.csproj',
    );

    expect(result?.strategy).toBe('parent-upgrade');
    expect(result?.command).toBe('dotnet add backend/Api/Api.csproj package My.Lib --version 2.0.0');
    expect(result?.overrideCommand).toBe(
      'dotnet add backend/Api/Api.csproj package System.Text.Json --version 8.0.5',
    );
  });

  it('generates dotnet add package command for NuGet without project file', () => {
    const result = getManualUpgradeCommand(
      makePackage({
        id: 'nuget:newtonsoft.json@12.0.3',
        name: 'Newtonsoft.Json',
        ecosystem: 'nuget',
        currentVersion: '12.0.3',
        latestVersion: '13.0.3',
      }),
    );

    expect(result).toEqual({
      command: 'dotnet add package Newtonsoft.Json --version 13.0.3',
    });
  });

  it('includes quoted .csproj path for NuGet when primaryManifestFile is a project file', () => {
    const result = getManualUpgradeCommand(
      makePackage({
        id: 'nuget:serilog@3.1.1',
        name: 'Serilog',
        ecosystem: 'nuget',
        currentVersion: '3.1.1',
        latestVersion: '4.2.0',
      }),
      'src/My App/My App.csproj',
    );

    expect(result).toEqual({
      command: 'dotnet add "src/My App/My App.csproj" package Serilog --version 4.2.0',
    });
  });

  it('omits non-project manifest files like Directory.Packages.props for NuGet', () => {
    const result = getManualUpgradeCommand(
      makePackage({
        id: 'nuget:serilog@3.1.1',
        name: 'Serilog',
        ecosystem: 'nuget',
        currentVersion: '3.1.1',
        latestVersion: '4.2.0',
      }),
      'Directory.Packages.props',
    );

    expect(result).toEqual({
      command: 'dotnet add package Serilog --version 4.2.0',
    });
  });

  it('includes a transitive note for transitive NuGet packages', () => {
    const result = getManualUpgradeCommand(
      makePackage({
        id: 'nuget:system.text.json@7.0.0',
        name: 'System.Text.Json',
        ecosystem: 'nuget',
        isDirect: false,
        currentVersion: '7.0.0',
        latestVersion: '8.0.5',
      }),
      'backend/Api/Api.csproj',
    );

    expect(result?.command).toBe(
      'dotnet add backend/Api/Api.csproj package System.Text.Json --version 8.0.5',
    );
    expect(result?.note).toMatch(/Transitive dependency/i);
  });

  it('generates docker pull command with Dockerfile note for direct Docker base images', () => {
    const result = getManualUpgradeCommand(
      makePackage({
        id: 'docker:node@18-alpine',
        name: 'node',
        ecosystem: 'docker',
        isDirect: true,
        currentVersion: '18-alpine',
        latestVersion: '22-alpine',
      }),
    );

    expect(result).toEqual({
      command: 'docker pull node:22-alpine',
      note: 'Also update the FROM node:22-alpine instruction in your Dockerfile.',
    });
  });

  it('returns null for transitive Docker packages', () => {
    const result = getManualUpgradeCommand(
      makePackage({
        id: 'docker:openssl@3.0.11',
        name: 'openssl',
        ecosystem: 'docker',
        isDirect: false,
        currentVersion: '3.0.11',
        latestVersion: '3.0.15',
      }),
    );

    expect(result).toBeNull();
  });
});
