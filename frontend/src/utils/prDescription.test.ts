import { describe, expect, it } from 'vitest';
import type { AnalysisResponse, PackageAnalysisResult } from '../types/analysis';
import { generatePrDescription } from './prDescription';

const baseAnalysis: Pick<AnalysisResponse, 'projectName' | 'ecosystem' | 'targetRuntime'> = {
  projectName: 'sample-app',
  ecosystem: 'npm',
  targetRuntime: 'node >=20',
};

const samplePkg: PackageAnalysisResult = {
  id: 'npm:qs@6.11.0',
  name: 'qs',
  ecosystem: 'npm',
  currentVersion: '6.11.0',
  latestVersion: '6.12.0',
  latestCompatibleVersion: '6.11.2',
  semVerJump: 'Patch',
  isDirect: false,
  scope: 'runtime',
  dependencyChain: ['sample-app', 'qs'],
  riskLevel: 'Low',
  riskScore: 5,
  riskFactors: [],
  securityAdvisories: [
    {
      id: 'GHSA-1111',
      severity: 'High',
      summary: 'Prototype pollution',
      fixedInVersion: '6.11.2',
      referenceUrl: 'https://osv.dev/vulnerability/GHSA-1111',
    },
  ],
  breakingChanges: [
    {
      version: '6.11.2',
      title: 'Strict parsing',
      description: 'Rejects deep keys',
      matchedSymbols: ['parse'],
      sourceUrl: 'https://github.com/ljharb/qs/releases/tag/v6.11.2',
    },
  ],
  usageLocations: [],
};

describe('generatePrDescription', () => {
  it('generates structured GFM for Quick Wins including table, CVEs, breaking changes, and checklist', () => {
    const pr = generatePrDescription(baseAnalysis, [samplePkg], { isQuickWins: true });

    expect(pr.title).toBe('chore(deps): apply 1 security Quick Win upgrade');
    expect(pr.body).toContain('| `qs` | `6.11.0` | `6.11.2` | Patch | Low (5) |');
    expect(pr.body).toContain('[GHSA-1111](https://osv.dev/vulnerability/GHSA-1111)');
    expect(pr.body).toContain('Matched symbols: `parse`');
    expect(pr.body).toContain('Run `npm install`');
  });

  it('escapes untrusted HTML, pipes, backticks, newlines, and rejects unsafe URLs', () => {
    const pr = generatePrDescription(baseAnalysis, [
      {
        ...samplePkg,
        name: 'evil|pkg`x',
        securityAdvisories: [
          {
            id: 'GHSA-evil',
            severity: 'Critical',
            summary: '<script>alert(1)</script>\nnext',
            referenceUrl: 'javascript:alert(2)',
          },
        ],
        breakingChanges: [
          {
            version: '1.0.0',
            title: '<b>Bad</b>',
            description: 'oops',
            matchedSymbols: ['fn`1'],
            sourceUrl: 'data:text/html,xss',
          },
        ],
        health: {
          isDeprecated: true,
          deprecationMessage: '<img src=x>',
          alternatePackage: 'alt`pkg',
          isStale: true,
          isArchived: false,
        },
      },
    ]);

    expect(pr.body).not.toContain('<script>');
    expect(pr.body).not.toContain('<b>Bad</b>');
    expect(pr.body).not.toContain('<img ');
    expect(pr.body).not.toContain('javascript:');
    expect(pr.body).not.toContain('data:text/html');
    expect(pr.body).toContain('&lt;script&gt;alert(1)&lt;/script&gt; next');
    expect(pr.body).toContain("evil\\|pkg'x");
    expect(pr.body).toContain("`fn'1`");
    expect(pr.body).toContain("`alt'pkg`");
  });

  it('includes Imported in repo tag on advisories when usageLocations are present', () => {
    const pr = generatePrDescription(baseAnalysis, [
      {
        ...samplePkg,
        usageLocations: [
          { filePath: 'src/a.ts', lineNumber: 1, snippet: "import qs from 'qs';" },
          { filePath: 'src/b.ts', lineNumber: 2, snippet: "import qs from 'qs';" },
        ],
      },
    ]);

    expect(pr.body).toContain('· Imported in repo (2 files):');
  });
});
