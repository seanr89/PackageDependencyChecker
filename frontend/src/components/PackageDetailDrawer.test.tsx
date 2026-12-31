import { render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import type { PackageAnalysisResult } from '../types/analysis';
import { PackageDetailDrawer } from './PackageDetailDrawer';

function makePackage(
  overrides: Partial<PackageAnalysisResult> = {},
): PackageAnalysisResult {
  return {
    id: 'npm:axios@0.27.2',
    name: 'axios',
    ecosystem: 'npm',
    currentVersion: '0.27.2',
    latestVersion: '1.7.9',
    latestCompatibleVersion: '1.6.8',
    semVerJump: 'Major',
    isDirect: true,
    scope: 'runtime',
    dependencyChain: ['my-app', 'http-client', 'axios'],
    riskLevel: 'Critical',
    riskScore: 95,
    riskFactors: [
      'Major version jump (+45)',
      'Direct runtime dependency (+15)',
      'Documented breaking changes (+20)',
    ],
    securityAdvisories: [
      {
        id: 'GHSA-wf5p-g6vw-rhxx',
        severity: 'High',
        summary: 'Server-Side Request Forgery in axios',
        fixedInVersion: '1.6.0',
        referenceUrl: 'https://github.com/advisories/GHSA-wf5p-g6vw-rhxx',
      },
    ],
    breakingChanges: [
      {
        version: '1.0.0',
        title: 'Drop default transformRequest behavior',
        description: 'Custom headers now use AxiosHeaders instances.',
        matchedSymbols: ['AxiosHeaders', 'createInstance'],
        sourceUrl: 'https://github.com/axios/axios/releases/tag/v1.0.0',
      },
      {
        version: '1.2.0',
        title: 'Strict URL parsing',
        description: 'Malformed baseURL throws ERR_INVALID_URL.',
        matchedSymbols: ['ERR_INVALID_URL'],
        sourceUrl: 'https://github.com/axios/axios/releases/tag/v1.2.0',
      },
    ],
    usageLocations: [
      {
        filePath: 'src/lib/api.ts',
        lineNumber: 12,
        snippet: "import axios from 'axios';",
      },
    ],
    repositoryUrl: 'https://github.com/axios/axios',
    releaseNotesUrl: 'https://github.com/axios/axios/releases',
    ...overrides,
  };
}

describe('PackageDetailDrawer', () => {
  it('renders nothing when pkg is null', () => {
    const { container } = render(<PackageDetailDrawer pkg={null} onClose={vi.fn()} />);
    expect(container).toBeEmptyDOMElement();
  });

  it('renders all sections, stepping-stone callout, and safe external links', async () => {
    const user = userEvent.setup();
    render(<PackageDetailDrawer pkg={makePackage()} onClose={vi.fn()} />);

    const dialog = screen.getByRole('dialog');
    expect(dialog).toHaveAttribute('aria-modal', 'true');
    expect(dialog).toHaveAttribute('aria-labelledby');
    expect(screen.getByRole('heading', { name: 'axios', level: 2 })).toBeInTheDocument();

    // Header badges & version jump
    expect(within(dialog).getByText('npm')).toBeInTheDocument();
    expect(within(dialog).getByText('Direct')).toBeInTheDocument();
    expect(within(dialog).getByText('runtime')).toBeInTheDocument();
    expect(within(dialog).getByText('0.27.2')).toBeInTheDocument();
    expect(within(dialog).getAllByText('1.7.9').length).toBeGreaterThanOrEqual(1);

    // Stepping-stone callout
    const callout = within(dialog).getByRole('note');
    expect(callout).toHaveTextContent('Compatible stepping-stone');
    expect(callout).toHaveTextContent('1.6.8');

    // External header links
    const registryLink = within(dialog).getByRole('link', { name: /npm Registry/i });
    expect(registryLink).toHaveAttribute('href', 'https://www.npmjs.com/package/axios');
    expect(registryLink).toHaveAttribute('target', '_blank');
    expect(registryLink).toHaveAttribute('rel', 'noopener noreferrer');

    const repoLink = within(dialog).getByRole('link', { name: /Repository/i });
    expect(repoLink).toHaveAttribute('href', 'https://github.com/axios/axios');
    expect(repoLink).toHaveAttribute('rel', 'noopener noreferrer');

    const releaseLink = within(dialog).getByRole('link', { name: /Release Notes/i });
    expect(releaseLink).toHaveAttribute('href', 'https://github.com/axios/axios/releases');
    expect(releaseLink).toHaveAttribute('rel', 'noopener noreferrer');

    // Why this score?
    expect(within(dialog).getByText('95')).toBeInTheDocument();
    expect(within(dialog).getByText('Major version jump (+45)')).toBeInTheDocument();
    expect(within(dialog).getByText('Direct runtime dependency (+15)')).toBeInTheDocument();
    expect(within(dialog).getByText('Documented breaking changes (+20)')).toBeInTheDocument();

    // Breaking changes (expandable details + matchedSymbols)
    expect(within(dialog).getByText('Drop default transformRequest behavior')).toBeInTheDocument();
    expect(within(dialog).getByText('AxiosHeaders')).toBeInTheDocument();
    expect(within(dialog).getByText('createInstance')).toBeInTheDocument();

    const secondSummary = within(dialog).getByText('Strict URL parsing');
    const secondDetails = secondSummary.closest('details');
    expect(secondDetails).not.toHaveAttribute('open');
    await user.click(secondSummary);
    expect(secondDetails).toHaveAttribute('open');
    expect(within(dialog).getByText('ERR_INVALID_URL')).toBeInTheDocument();

    // Security advisories
    expect(within(dialog).getByText('GHSA-wf5p-g6vw-rhxx')).toBeInTheDocument();
    expect(within(dialog).getByText('Server-Side Request Forgery in axios')).toBeInTheDocument();
    expect(within(dialog).getByText(/Fixed in/i)).toHaveTextContent('1.6.0');
    expect(within(dialog).getByRole('link', { name: /Advisory reference/i })).toHaveAttribute(
      'href',
      'https://github.com/advisories/GHSA-wf5p-g6vw-rhxx',
    );

    // Codebase usage
    expect(within(dialog).getByText('src/lib/api.ts:12')).toBeInTheDocument();
    expect(within(dialog).getByText("import axios from 'axios';")).toBeInTheDocument();

    // Dependency path breadcrumb
    const breadcrumb = within(dialog).getByRole('navigation', { name: 'Dependency path' });
    expect(within(breadcrumb).getByText('my-app')).toBeInTheDocument();
    expect(within(breadcrumb).getByText('http-client')).toBeInTheDocument();
    expect(within(breadcrumb).getByText('axios')).toBeInTheDocument();
  });

  it('builds NuGet registry URL and hides stepping-stone callout when compatible equals latest', () => {
    render(
      <PackageDetailDrawer
        pkg={makePackage({
          id: 'nuget:newtonsoft.json@12.0.3',
          name: 'Newtonsoft.Json',
          ecosystem: 'nuget',
          latestVersion: '13.0.3',
          latestCompatibleVersion: '13.0.3',
          isDirect: false,
          scope: 'dev',
        })}
        onClose={vi.fn()}
      />,
    );

    const nugetLink = screen.getByRole('link', { name: /NuGet Gallery/i });
    expect(nugetLink).toHaveAttribute(
      'href',
      'https://www.nuget.org/packages/Newtonsoft.Json',
    );
    expect(screen.getByText('Transitive')).toBeInTheDocument();
    expect(screen.getByText('dev')).toBeInTheDocument();
    expect(screen.queryByRole('note')).not.toBeInTheDocument();
  });

  it('filters out unsafe javascript: and data: URLs from all external links', () => {
    render(
      <PackageDetailDrawer
        pkg={makePackage({
          repositoryUrl: 'javascript:alert(1)',
          releaseNotesUrl: 'data:text/html,<script>alert(1)</script>',
          breakingChanges: [
            {
              version: '2.0.0',
              title: 'Unsafe source link',
              description: 'Should not render anchor',
              matchedSymbols: ['foo'],
              sourceUrl: 'javascript:void(0)',
            },
          ],
          securityAdvisories: [
            {
              id: 'CVE-2026-0001',
              severity: 'Medium',
              summary: 'Unsafe advisory reference',
              referenceUrl: 'javascript:alert(2)',
            },
          ],
        })}
        onClose={vi.fn()}
      />,
    );

    expect(screen.queryByRole('link', { name: /Repository/i })).not.toBeInTheDocument();
    expect(screen.queryByRole('link', { name: /Release Notes/i })).not.toBeInTheDocument();
    expect(screen.queryByRole('link', { name: /View release source/i })).not.toBeInTheDocument();
    expect(screen.queryByRole('link', { name: /Advisory reference/i })).not.toBeInTheDocument();

    // Only the safe npm registry link remains
    const links = screen.getAllByRole('link');
    expect(links).toHaveLength(1);
    expect(links[0]).toHaveAttribute('href', 'https://www.npmjs.com/package/axios');
  });

  it('renders clean empty states when optional sections have no items', () => {
    render(
      <PackageDetailDrawer
        pkg={makePackage({
          riskLevel: 'Low',
          riskScore: 0,
          semVerJump: 'None',
          latestVersion: '0.27.2',
          latestCompatibleVersion: undefined,
          riskFactors: [],
          breakingChanges: [],
          securityAdvisories: [],
          usageLocations: [],
          dependencyChain: [],
          repositoryUrl: undefined,
          releaseNotesUrl: undefined,
        })}
        onClose={vi.fn()}
      />,
    );

    expect(
      screen.getByText(/No specific risk factors recorded/i),
    ).toBeInTheDocument();
    expect(
      screen.getByText(/No breaking changes detected/i),
    ).toBeInTheDocument();
    expect(
      screen.getByText(/No known security advisories/i),
    ).toBeInTheDocument();
    expect(
      screen.getByText(/No codebase usage locations captured/i),
    ).toBeInTheDocument();
    expect(
      screen.getByText(/No dependency chain path recorded/i),
    ).toBeInTheDocument();
  });

  it('closes on close button click, Escape key, and backdrop click', async () => {
    const user = userEvent.setup();
    const onClose = vi.fn();

    render(<PackageDetailDrawer pkg={makePackage()} onClose={onClose} />);

    // Close button
    await user.click(screen.getByRole('button', { name: 'Close package details' }));
    expect(onClose).toHaveBeenCalledTimes(1);

    // Escape key
    await user.keyboard('{Escape}');
    expect(onClose).toHaveBeenCalledTimes(2);

    // Backdrop click
    await user.click(screen.getByTestId('drawer-backdrop'));
    expect(onClose).toHaveBeenCalledTimes(3);
  });

  it('shows copyable manual upgrade command alongside Update action even when canUpdate is false', async () => {
    const user = userEvent.setup();
    const writeText = vi.fn().mockResolvedValue(undefined);
    Object.defineProperty(navigator, 'clipboard', {
      value: { writeText },
      configurable: true,
    });

    render(
      <PackageDetailDrawer
        pkg={makePackage()}
        onClose={vi.fn()}
        canUpdate={false}
        onUpdatePackage={vi.fn()}
      />,
    );

    const updateButton = screen.getByRole('button', { name: /Update to 1\.6\.8/i });
    expect(updateButton).toBeDisabled();

    const commandEl = screen.getByTestId('manual-upgrade-command');
    expect(commandEl).toHaveTextContent('npm install axios@1.6.8');

    const copyButton = screen.getByRole('button', { name: /Copy manual upgrade command/i });
    expect(copyButton).toBeEnabled();

    await user.click(copyButton);
    expect(writeText).toHaveBeenCalledWith('npm install axios@1.6.8');
    expect(await screen.findByText('Copied')).toBeInTheDocument();
  });

  it('renders NuGet command with primaryManifestFile and transitive note', () => {
    render(
      <PackageDetailDrawer
        pkg={makePackage({
          id: 'nuget:newtonsoft.json@12.0.3',
          name: 'Newtonsoft.Json',
          ecosystem: 'nuget',
          currentVersion: '12.0.3',
          latestVersion: '13.0.3',
          latestCompatibleVersion: '13.0.3',
          isDirect: false,
        })}
        onClose={vi.fn()}
        primaryManifestFile="src/Api/Api.csproj"
      />,
    );

    expect(screen.getByTestId('manual-upgrade-command')).toHaveTextContent(
      'dotnet add src/Api/Api.csproj package Newtonsoft.Json --version 13.0.3',
    );
    expect(screen.getByText(/Transitive dependency/i)).toBeInTheDocument();
  });

  it('does not render a manual upgrade command for up-to-date packages', () => {
    render(
      <PackageDetailDrawer
        pkg={makePackage({
          semVerJump: 'None',
          currentVersion: '1.7.9',
          latestVersion: '1.7.9',
          latestCompatibleVersion: '1.7.9',
        })}
        onClose={vi.fn()}
      />,
    );

    expect(screen.queryByTestId('manual-upgrade-command')).not.toBeInTheDocument();
  });

  it('displays package health details, deprecation banner, and safe Scorecard link', () => {
    render(
      <PackageDetailDrawer
        pkg={makePackage({
          health: {
            isDeprecated: true,
            deprecationMessage: 'No longer maintained.',
            alternatePackage: 'undici',
            publishedAtUtc: '2021-05-01T00:00:00Z',
            isStale: true,
            isArchived: true,
            openSsfScore: 4.5,
            openSsfScorecardUrl: 'https://scorecard.dev/viewer/?uri=github.com/axios/axios',
          },
        })}
        onClose={vi.fn()}
      />,
    );

    const deprecationBanner = screen.getByRole('status', { name: 'Deprecation notice' });
    expect(deprecationBanner).toHaveTextContent('No longer maintained.');
    expect(deprecationBanner).toHaveTextContent('undici');

    const healthHeading = screen.getByRole('heading', { name: 'Package Health' });
    expect(healthHeading).toBeInTheDocument();
    expect(screen.getByText('2021-05-01')).toBeInTheDocument();
    expect(screen.getAllByText(/Archived on GitHub/i).length).toBeGreaterThanOrEqual(1);
    expect(screen.getByText('4.5 / 10')).toBeInTheDocument();

    const scorecardLink = screen.getByRole('link', { name: /View Scorecard/i });
    expect(scorecardLink).toHaveAttribute(
      'href',
      'https://scorecard.dev/viewer/?uri=github.com/axios/axios',
    );
    expect(scorecardLink).toHaveAttribute('rel', 'noopener noreferrer');
  });

  it('filters out unsafe javascript: OpenSSF Scorecard URLs', () => {
    render(
      <PackageDetailDrawer
        pkg={makePackage({
          health: {
            isDeprecated: false,
            isStale: false,
            isArchived: false,
            openSsfScore: 7.0,
            openSsfScorecardUrl: 'javascript:alert(1)',
          },
        })}
        onClose={vi.fn()}
      />,
    );

    expect(screen.getByText('7.0 / 10')).toBeInTheDocument();
    expect(screen.queryByRole('link', { name: /View Scorecard/i })).not.toBeInTheDocument();
  });

  it('displays CISA KEV badges, date added, and EPSS score/percentile on advisories', () => {
    render(
      <PackageDetailDrawer
        pkg={makePackage({
          securityAdvisories: [
            {
              id: 'CVE-2024-9999',
              severity: 'High',
              summary: 'Actively exploited SSRF flaw',
              fixedInVersion: '1.6.0',
              isKnownExploited: true,
              kevDateAdded: '2024-03-15',
              epssScore: 0.875,
              epssPercentile: 0.992,
            },
          ],
        })}
        onClose={vi.fn()}
      />,
    );

    const dialog = screen.getByRole('dialog');
    expect(within(dialog).getByText('CISA KEV')).toBeInTheDocument();
    expect(within(dialog).getByText('CISA KEV · Actively Exploited')).toBeInTheDocument();
    expect(within(dialog).getByText('Added 2024-03-15')).toBeInTheDocument();
    expect(within(dialog).getByText('EPSS 87.5%')).toBeInTheDocument();
    expect(within(dialog).getByText('(99.2% percentile)')).toBeInTheDocument();
  });

  it('displays project badge when package belongs to a multi-project scan', () => {
    render(
      <PackageDetailDrawer
        pkg={makePackage({
          projectName: 'DepAnalyzer.Api',
          manifestId: 'm-api',
          manifestFile: 'backend/DepAnalyzer.Api/DepAnalyzer.Api.csproj',
        })}
        onClose={vi.fn()}
      />,
    );

    const dialog = screen.getByRole('dialog');
    expect(within(dialog).getByText('Project: DepAnalyzer.Api')).toBeInTheDocument();
  });

  it('shows Imported in repo status and CVE-only triage note for Patch/Minor vulnerable packages', () => {
    render(
      <PackageDetailDrawer
        pkg={makePackage({
          semVerJump: 'Patch',
          riskLevel: 'Low',
          riskScore: 20,
          breakingChanges: [],
          securityAdvisories: [
            { id: 'GHSA-patch-1', severity: 'High', summary: 'Fixable flaw', fixedInVersion: '0.27.3' },
          ],
          usageLocations: [
            { filePath: 'src/lib/api.ts', lineNumber: 12, snippet: "import axios from 'axios';" },
          ],
        })}
        onClose={vi.fn()}
        usageScanAvailable={true}
      />,
    );

    const dialog = screen.getByRole('dialog');
    expect(within(dialog).getByText('Imported in repo')).toBeInTheDocument();
    const summary = within(dialog).getByRole('status', { name: 'Codebase reachability summary' });
    expect(summary).toHaveTextContent(/1 match across 1 file/i);
    expect(summary).toHaveTextContent(/does not add the \+25/i);
  });

  it('shows No direct imports found with transitive caveat when usage scan ran on vulnerable direct package', () => {
    render(
      <PackageDetailDrawer
        pkg={makePackage({
          semVerJump: 'Patch',
          riskLevel: 'Low',
          riskScore: 20,
          breakingChanges: [],
          securityAdvisories: [
            { id: 'GHSA-unused-1', severity: 'High', summary: 'Issue', fixedInVersion: '0.27.3' },
          ],
          usageLocations: [],
        })}
        onClose={vi.fn()}
        usageScanAvailable={true}
      />,
    );

    const dialog = screen.getByRole('dialog');
    expect(within(dialog).getByText('No direct imports found')).toBeInTheDocument();
    const caveat = within(dialog).getByRole('status', { name: 'No direct imports caveat' });
    expect(caveat).toHaveTextContent(/transitive dependencies/i);
    expect(caveat).toHaveTextContent(/indirect calls/i);
  });

  it('explains direct-only scanning for transitive packages when usage scan ran', () => {
    render(
      <PackageDetailDrawer
        pkg={makePackage({
          isDirect: false,
          semVerJump: 'Patch',
          breakingChanges: [],
          securityAdvisories: [
            { id: 'GHSA-trans-1', severity: 'Medium', summary: 'Issue' },
          ],
          usageLocations: [],
        })}
        onClose={vi.fn()}
        usageScanAvailable={true}
      />,
    );

    expect(
      screen.getByText(/direct import scanning runs for direct npm and NuGet dependencies only/i),
    ).toBeInTheDocument();
  });

  it('renders interactive Why is this installed view with parent recommendations, click-to-jump, and override fallback', async () => {
    const user = userEvent.setup();
    const onSelectPackage = vi.fn();

    const parentA = makePackage({
      id: 'npm:parent-a@1.0.0',
      name: 'parent-a',
      currentVersion: '1.0.0',
      latestVersion: '2.0.0',
      latestCompatibleVersion: '2.0.0',
      isDirect: true,
      riskLevel: 'Low',
      riskScore: 15,
      dependencyChain: ['parent-a'],
      dependencyChains: [['parent-a']],
      totalDependencyChainCount: 1,
    });

    const parentB = makePackage({
      id: 'npm:parent-b@1.0.0',
      name: 'parent-b',
      currentVersion: '1.0.0',
      latestVersion: '1.0.0',
      latestCompatibleVersion: '1.0.0',
      semVerJump: 'None',
      isDirect: true,
      riskLevel: 'Low',
      riskScore: 0,
      dependencyChain: ['parent-b'],
      dependencyChains: [['parent-b']],
      totalDependencyChainCount: 1,
    });

    const leaf = makePackage({
      id: 'npm:shared-leaf@1.0.0',
      name: 'shared-leaf',
      currentVersion: '1.0.0',
      latestVersion: '1.5.0',
      latestCompatibleVersion: '1.5.0',
      semVerJump: 'Minor',
      isDirect: false,
      dependencyChain: ['parent-a', 'shared-leaf'],
      dependencyChains: [
        ['parent-a', 'shared-leaf'],
        ['parent-b', 'mid', 'shared-leaf'],
      ],
      totalDependencyChainCount: 4,
      parentRecommendations: [
        {
          parentPackageId: parentA.id,
          parentName: 'parent-a',
          parentCurrentVersion: '1.0.0',
          parentLatestVersion: '2.0.0',
          parentLatestCompatibleVersion: '2.0.0',
          parentSemVerJump: 'Major',
          parentRiskLevel: 'Low',
          parentScope: 'runtime',
          isDirectChild: true,
          resolutionLikelihood: 'bumps-version',
          targetDependencyRange: '^1.5.0',
          summary: 'Upgrading parent-a to 2.0.0 bumps shared-leaf past 1.0.0.',
          paths: [['parent-a', 'shared-leaf']],
        },
        {
          parentPackageId: parentB.id,
          parentName: 'parent-b',
          parentCurrentVersion: '1.0.0',
          parentLatestVersion: '1.0.0',
          parentLatestCompatibleVersion: '1.0.0',
          parentSemVerJump: 'None',
          parentRiskLevel: 'Low',
          parentScope: 'dev',
          isDirectChild: false,
          resolutionLikelihood: 'unlikely',
          summary: 'parent-b is already up to date.',
          paths: [['parent-b', 'mid', 'shared-leaf']],
        },
      ],
    });

    render(
      <PackageDetailDrawer
        pkg={leaf}
        onClose={vi.fn()}
        allPackages={[parentA, parentB, leaf]}
        onSelectPackage={onSelectPackage}
      />,
    );

    const dialog = screen.getByRole('dialog');
    expect(within(dialog).getByRole('heading', { name: 'Why is this installed?' })).toBeInTheDocument();
    expect(within(dialog).getByText(/2 direct parents · 2 paths/i)).toBeInTheDocument();
    expect(within(dialog).getByText(/Showing 2 of 4 paths/i)).toBeInTheDocument();
    expect(within(dialog).getByText('Likely bumps version')).toBeInTheDocument();
    expect(within(dialog).getByText('Override likely needed')).toBeInTheDocument();
    expect(within(dialog).getByText('range: ^1.5.0')).toBeInTheDocument();

    // Header manual upgrade recommends upgrading parent-a + shows override alternative
    expect(within(dialog).getByText('Recommended: Upgrade direct parent')).toBeInTheDocument();
    expect(within(dialog).getByTestId('manual-upgrade-command')).toHaveTextContent('npm install parent-a@2.0.0');
    expect(within(dialog).getByTestId('manual-override-snippet')).toHaveTextContent('"overrides": { "shared-leaf": "1.5.0" }');

    // Click parent-a jump button
    await user.click(within(dialog).getByRole('button', { name: 'Jump to parent package parent-a' }));
    expect(onSelectPackage).toHaveBeenCalledWith(parentA);

    // Click parent-b jump button inside the path row
    await user.click(within(dialog).getByRole('button', { name: 'Jump to parent-b' }));
    expect(onSelectPackage).toHaveBeenCalledWith(parentB);
  });
});
