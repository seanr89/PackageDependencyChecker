import { useState } from 'react';
import { render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import type {
  AnalysisSummary,
  PackageAnalysisResult,
  RiskLevel,
} from '../types/analysis';
import type { CveSeverityBucket } from '../utils/risk';
import { DependencyTable } from './DependencyTable';
import { SummaryCards } from './SummaryCards';

function makePkg(overrides: Partial<PackageAnalysisResult>): PackageAnalysisResult {
  const name = overrides.name ?? 'pkg';
  const currentVersion = overrides.currentVersion ?? '1.0.0';
  return {
    id: `npm:${name.toLowerCase()}@${currentVersion}`,
    name,
    ecosystem: 'npm',
    currentVersion,
    latestVersion: '2.0.0',
    semVerJump: 'Major',
    isDirect: true,
    scope: 'runtime',
    dependencyChain: [name],
    riskLevel: 'High',
    riskScore: 60,
    riskFactors: [],
    securityAdvisories: [],
    breakingChanges: [],
    usageLocations: [],
    ...overrides,
  };
}

const SAMPLE_PACKAGES: PackageAnalysisResult[] = [
  makePkg({
    name: 'transitive-tie',
    isDirect: false,
    riskLevel: 'High',
    riskScore: 60,
    currentVersion: '1.2.0',
    latestVersion: '2.0.0',
    latestCompatibleVersion: '2.0.0',
    semVerJump: 'Major',
    breakingChanges: [
      { version: '2.0.0', title: 'Dropped Node 16', description: 'Needs Node 18', matchedSymbols: [] },
    ],
  }),
  makePkg({
    name: 'direct-tie',
    isDirect: true,
    riskLevel: 'High',
    riskScore: 60,
    currentVersion: '3.0.0',
    latestVersion: '5.0.0',
    latestCompatibleVersion: '4.2.1',
    semVerJump: 'Major',
    usageLocations: [
      { filePath: 'src/a.ts', lineNumber: 1, snippet: "import x from 'direct-tie';" },
      { filePath: 'src/a.ts', lineNumber: 12, snippet: 'x.run();' },
      { filePath: 'src/b.ts', lineNumber: 3, snippet: "import y from 'direct-tie';" },
    ],
  }),
  makePkg({
    name: 'critical-pkg',
    isDirect: true,
    riskLevel: 'Critical',
    riskScore: 95,
    currentVersion: '1.0.0',
    latestVersion: '3.0.0',
    semVerJump: 'Major',
  }),
  makePkg({
    name: 'quick-win-pkg',
    isDirect: false,
    scope: 'dev',
    riskLevel: 'Low',
    riskScore: 5,
    currentVersion: '2.1.0',
    latestVersion: '2.1.3',
    semVerJump: 'Patch',
    securityAdvisories: [
      { id: 'GHSA-qw', severity: 'High', summary: 'Fixable advisory', fixedInVersion: '2.1.2' },
    ],
  }),
  makePkg({
    name: 'unpatched-latest-cve',
    isDirect: true,
    riskLevel: 'Low',
    riskScore: 0,
    currentVersion: '4.0.0',
    latestVersion: '4.0.0',
    semVerJump: 'None',
    securityAdvisories: [
      { id: 'GHSA-none', severity: 'Critical', summary: 'No upstream fix yet' },
    ],
  }),
];

const SAMPLE_SUMMARY: AnalysisSummary = {
  totalPackages: SAMPLE_PACKAGES.length,
  upgradeablePackages: 4,
  riskCounts: {
    Critical: 1,
    High: 2,
    Medium: 0,
    Low: 2,
  },
  totalCvesFixedByUpgrades: 1,
};

function DashboardHarness({
  packages = SAMPLE_PACKAGES,
  summary = SAMPLE_SUMMARY,
  onSelectPackage = vi.fn(),
  canUpdatePackages,
  updatingPackageIds,
  onUpdatePackages,
  onCopyQuickWinsPr,
  onOpenQuickWinsBranch,
  onCopyPrDescription,
  usageScanAvailable = false,
}: {
  packages?: PackageAnalysisResult[];
  summary?: AnalysisSummary;
  onSelectPackage?: (pkg: PackageAnalysisResult) => void;
  canUpdatePackages?: boolean;
  updatingPackageIds?: ReadonlySet<string>;
  onUpdatePackages?: (packages: PackageAnalysisResult[]) => void | Promise<void>;
  onCopyQuickWinsPr?: () => void;
  onOpenQuickWinsBranch?: () => void;
  onCopyPrDescription?: (packages: PackageAnalysisResult[]) => void | Promise<void>;
  usageScanAvailable?: boolean;
}) {
  const [searchQuery, setSearchQuery] = useState('');
  const [riskTierFilter, setRiskTierFilter] = useState<RiskLevel | null>(null);
  const [cveSeverityFilter, setCveSeverityFilter] =
    useState<CveSeverityBucket | null>(null);
  const [quickWinsOnly, setQuickWinsOnly] = useState(false);
  const [upgradeableOnly, setUpgradeableOnly] = useState(false);
  const [directOnly, setDirectOnly] = useState(false);
  const [hasCvesOnly, setHasCvesOnly] = useState(false);
  const [kevOnly, setKevOnly] = useState(false);
  const [usedInCodeOnly, setUsedInCodeOnly] = useState(false);
  const [deprecatedOnly, setDeprecatedOnly] = useState(false);
  const [staleOnly, setStaleOnly] = useState(false);
  const [archivedOnly, setArchivedOnly] = useState(false);
  const [selectedPackageId, setSelectedPackageId] = useState<string | null>(null);

  const clearAll = () => {
    setSearchQuery('');
    setRiskTierFilter(null);
    setCveSeverityFilter(null);
    setQuickWinsOnly(false);
    setUpgradeableOnly(false);
    setDirectOnly(false);
    setHasCvesOnly(false);
    setKevOnly(false);
    setUsedInCodeOnly(false);
    setDeprecatedOnly(false);
    setStaleOnly(false);
    setArchivedOnly(false);
  };

  return (
    <div>
      <SummaryCards
        summary={summary}
        packages={packages}
        riskTierFilter={riskTierFilter}
        quickWinsOnly={quickWinsOnly}
        kevOnly={kevOnly}
        onToggleRiskTier={(level) =>
          setRiskTierFilter((prev) => (prev === level ? null : level))
        }
        onToggleQuickWins={() => setQuickWinsOnly((prev) => !prev)}
        onToggleKev={() => setKevOnly((prev) => !prev)}
        canCreateGitBranch={canUpdatePackages}
        onCopyQuickWinsPr={onCopyQuickWinsPr}
        onOpenQuickWinsBranch={onOpenQuickWinsBranch}
      />
      <DependencyTable
        packages={packages}
        searchQuery={searchQuery}
        riskTierFilter={riskTierFilter}
        cveSeverityFilter={cveSeverityFilter}
        quickWinsOnly={quickWinsOnly}
        upgradeableOnly={upgradeableOnly}
        directOnly={directOnly}
        hasCvesOnly={hasCvesOnly}
        kevOnly={kevOnly}
        usedInCodeOnly={usedInCodeOnly}
        deprecatedOnly={deprecatedOnly}
        staleOnly={staleOnly}
        archivedOnly={archivedOnly}
        usageScanAvailable={usageScanAvailable}
        selectedPackageId={selectedPackageId}
        onSearchChange={setSearchQuery}
        onToggleUpgradeable={() => setUpgradeableOnly((prev) => !prev)}
        onToggleDirect={() => setDirectOnly((prev) => !prev)}
        onToggleHasCves={() => setHasCvesOnly((prev) => !prev)}
        onToggleKev={() => setKevOnly((prev) => !prev)}
        onToggleUsedInCode={() => setUsedInCodeOnly((prev) => !prev)}
        onToggleDeprecated={() => setDeprecatedOnly((prev) => !prev)}
        onToggleStale={() => setStaleOnly((prev) => !prev)}
        onToggleArchived={() => setArchivedOnly((prev) => !prev)}
        onSelectAllChip={clearAll}
        onClearRiskFilter={() => setRiskTierFilter(null)}
        onClearCveFilter={() => setCveSeverityFilter(null)}
        onClearQuickWins={() => setQuickWinsOnly(false)}
        onClearKev={() => setKevOnly(false)}
        onClearUsedInCode={() => setUsedInCodeOnly(false)}
        onClearAllFilters={clearAll}
        onSelectPackage={(pkg) => {
          setSelectedPackageId(pkg.id);
          onSelectPackage(pkg);
        }}
        canUpdatePackages={canUpdatePackages}
        updatingPackageIds={updatingPackageIds}
        onUpdatePackages={onUpdatePackages}
        onCopyPrDescription={onCopyPrDescription}
      />
    </div>
  );
}

describe('DependencyTable & SummaryCards', () => {
  it('sorts by riskScore desc then isDirect desc by default and renders stepping-stone version & usage file count', () => {
    render(<DashboardHarness />);

    const rows = screen.getAllByRole('row').slice(1); // skip header row
    const orderedIds = rows.map((row) => row.getAttribute('data-package-id'));

    expect(orderedIds).toEqual([
      'npm:critical-pkg@1.0.0', // 95
      'npm:direct-tie@3.0.0', // 60, direct
      'npm:transitive-tie@1.2.0', // 60, transitive
      'npm:quick-win-pkg@2.1.0', // 5
      'npm:unpatched-latest-cve@4.0.0', // 0
    ]);

    // Stepping-stone compatible version shown only when different from latestVersion
    const directRow = rows[1];
    expect(within(directRow).getByText('Compatible:')).toBeInTheDocument();
    expect(within(directRow).getByText('4.2.1')).toBeInTheDocument();
    // 3 usage hits across 2 unique files nested inside Upgrade Risk cell
    expect(within(directRow).getByText('2 files')).toBeInTheDocument();

    const transitiveRow = rows[2];
    expect(within(transitiveRow).queryByText('Compatible:')).not.toBeInTheDocument();
    expect(within(transitiveRow).getByText('Transitive')).toBeInTheDocument();
    // Breaking changes nested inside Upgrade Risk cell
    expect(within(transitiveRow).getByText('1 breaking')).toBeInTheDocument();

    // Secondary columns are nested rather than standalone column headers
    expect(
      screen.queryByRole('columnheader', { name: /usage matches/i }),
    ).not.toBeInTheDocument();
    expect(
      screen.queryByRole('columnheader', { name: /breaking changes/i }),
    ).not.toBeInTheDocument();
    expect(
      screen.queryByRole('columnheader', { name: /^health$/i }),
    ).not.toBeInTheDocument();

    // dev badge shown for quick-win-pkg
    expect(within(rows[3]).getByText('dev')).toBeInTheDocument();
  });

  it('hides Usage Matches column and nested file badges when no package has usage locations', () => {
    const noUsage = SAMPLE_PACKAGES.map((pkg) => ({ ...pkg, usageLocations: [] }));
    render(<DashboardHarness packages={noUsage} />);

    expect(
      screen.queryByRole('columnheader', { name: /usage matches/i }),
    ).not.toBeInTheDocument();
    expect(screen.queryByText(/\d+ files?/)).not.toBeInTheDocument();
  });

  it('supports case-insensitive search and filter chips with empty state', async () => {
    const user = userEvent.setup();
    render(<DashboardHarness />);

    const search = screen.getByRole('searchbox', { name: /search packages/i });
    await user.type(search, 'QUICK-WIN');
    expect(screen.getByText('quick-win-pkg')).toBeInTheDocument();
    expect(screen.queryByText('critical-pkg')).not.toBeInTheDocument();

    await user.clear(search);
    await user.click(screen.getByRole('button', { name: 'Upgradeable Only' }));
    expect(screen.queryByText('unpatched-latest-cve')).not.toBeInTheDocument();
    expect(screen.getByText('quick-win-pkg')).toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: 'Direct Only' }));
    expect(screen.queryByText('quick-win-pkg')).not.toBeInTheDocument();
    expect(screen.getByText('direct-tie')).toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: 'Has CVEs' }));
    expect(
      screen.getByText('No packages match the current filters'),
    ).toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: 'All' }));
    expect(screen.getByText('unpatched-latest-cve')).toBeInTheDocument();
  });

  it('filters by clicking SummaryCards KPI card and clears on second click', async () => {
    const user = userEvent.setup();
    render(<DashboardHarness />);

    const highCard = screen.getByRole('button', { name: /high risk/i });
    expect(highCard).toHaveAttribute('aria-pressed', 'false');

    await user.click(highCard);
    expect(highCard).toHaveAttribute('aria-pressed', 'true');
    expect(screen.getByText('direct-tie')).toBeInTheDocument();
    expect(screen.getByText('transitive-tie')).toBeInTheDocument();
    expect(screen.queryByText('critical-pkg')).not.toBeInTheDocument();
    expect(screen.queryByText('quick-win-pkg')).not.toBeInTheDocument();

    await user.click(highCard);
    expect(highCard).toHaveAttribute('aria-pressed', 'false');
    expect(screen.getByText('critical-pkg')).toBeInTheDocument();
  });

  it('Quick Wins toggle shows only Low-risk upgradeable packages with CVEs and strictly excludes semVerJump None', async () => {
    const user = userEvent.setup();
    render(<DashboardHarness />);

    const quickWinsButton = screen.getByRole('button', { name: /quick wins/i });
    // Count must be 1 (quick-win-pkg), NOT 2 (unpatched-latest-cve has semVerJump === 'None')
    expect(within(quickWinsButton).getByText('1')).toBeInTheDocument();

    await user.click(quickWinsButton);
    expect(quickWinsButton).toHaveAttribute('aria-pressed', 'true');
    expect(screen.getByText('quick-win-pkg')).toBeInTheDocument();
    expect(screen.queryByText('unpatched-latest-cve')).not.toBeInTheDocument();
    expect(screen.queryByText('critical-pkg')).not.toBeInTheDocument();
    expect(screen.queryByText('direct-tie')).not.toBeInTheDocument();
  });

  it('invokes onSelectPackage on row click and Enter key', async () => {
    const user = userEvent.setup();
    const onSelectPackage = vi.fn();
    render(<DashboardHarness onSelectPackage={onSelectPackage} />);

    const rows = screen.getAllByRole('row').slice(1);
    await user.click(rows[0]);
    expect(onSelectPackage).toHaveBeenCalledTimes(1);
    expect(onSelectPackage).toHaveBeenLastCalledWith(
      expect.objectContaining({ name: 'critical-pkg' }),
    );
    expect(rows[0]).toHaveAttribute('aria-selected', 'true');

    rows[1].focus();
    await user.keyboard('{Enter}');
    expect(onSelectPackage).toHaveBeenCalledTimes(2);
    expect(onSelectPackage).toHaveBeenLastCalledWith(
      expect.objectContaining({ name: 'direct-tie' }),
    );
  });

  it('supports updating individual records and bulk updating selected records without opening the drawer', async () => {
    const user = userEvent.setup();
    const onSelectPackage = vi.fn();
    const onUpdatePackages = vi.fn();

    render(
      <DashboardHarness
        onSelectPackage={onSelectPackage}
        canUpdatePackages={true}
        onUpdatePackages={onUpdatePackages}
      />,
    );

    // Update a single record individually
    const updateCriticalBtn = screen.getByRole('button', {
      name: /update critical-pkg to 3\.0\.0/i,
    });
    await user.click(updateCriticalBtn);

    expect(onUpdatePackages).toHaveBeenCalledTimes(1);
    expect(onUpdatePackages).toHaveBeenLastCalledWith([
      expect.objectContaining({ name: 'critical-pkg' }),
    ]);
    expect(onSelectPackage).not.toHaveBeenCalled();

    // Up-to-date package checkbox should be disabled
    expect(screen.getByRole('checkbox', { name: /select unpatched-latest-cve/i })).toBeDisabled();

    // Select two records and trigger bulk update
    await user.click(screen.getByRole('checkbox', { name: /select critical-pkg/i }));
    await user.click(screen.getByRole('checkbox', { name: /select direct-tie/i }));
    expect(onSelectPackage).not.toHaveBeenCalled();

    const bulkButton = screen.getByRole('button', { name: /update selected \(2\)/i });
    await user.click(bulkButton);

    expect(onUpdatePackages).toHaveBeenCalledTimes(2);
    expect(onUpdatePackages).toHaveBeenLastCalledWith(
      expect.arrayContaining([
        expect.objectContaining({ name: 'critical-pkg' }),
        expect.objectContaining({ name: 'direct-tie' }),
      ]),
    );
  });

  it('supports select-all for visible upgradeable packages and disables update controls when no repo path is linked', async () => {
    const user = userEvent.setup();
    const onUpdatePackages = vi.fn();

    const { rerender } = render(
      <DashboardHarness
        canUpdatePackages={false}
        onUpdatePackages={onUpdatePackages}
      />,
    );

    expect(
      screen.getByRole('button', { name: /update critical-pkg to 3\.0\.0/i }),
    ).toBeDisabled();
    expect(
      screen.getByRole('checkbox', { name: /select all upgradeable packages/i }),
    ).toBeDisabled();

    rerender(
      <DashboardHarness
        canUpdatePackages={true}
        onUpdatePackages={onUpdatePackages}
      />,
    );

    const selectAll = screen.getByRole('checkbox', {
      name: /select all upgradeable packages/i,
    });
    await user.click(selectAll);

    // 4 of 5 sample packages are upgradeable
    expect(
      screen.getByRole('button', { name: /update selected \(4\)/i }),
    ).toBeInTheDocument();
  });

  it('displays deprecation messages, health badges, and filters by Deprecated, Stale, and Archived', async () => {
    const user = userEvent.setup();
    const healthPackages: PackageAnalysisResult[] = [
      makePkg({
        name: 'deprecated-pkg',
        riskLevel: 'Low',
        riskScore: 10,
        semVerJump: 'Patch',
        health: {
          isDeprecated: true,
          deprecationMessage: 'Replaced by modern-pkg.',
          alternatePackage: 'modern-pkg',
          isStale: false,
          isArchived: false,
          openSsfScore: 3.2,
        },
      }),
      makePkg({
        name: 'archived-pkg',
        riskLevel: 'Medium',
        riskScore: 30,
        semVerJump: 'Minor',
        health: {
          isDeprecated: false,
          isStale: true,
          isArchived: true,
          publishedAtUtc: '2021-04-10T00:00:00Z',
          openSsfScore: 8.1,
        },
      }),
      makePkg({
        name: 'healthy-pkg',
        riskLevel: 'Low',
        riskScore: 5,
        semVerJump: 'Patch',
        health: {
          isDeprecated: false,
          isStale: false,
          isArchived: false,
          publishedAtUtc: '2026-01-01T00:00:00Z',
          openSsfScore: 9.0,
        },
      }),
    ];

    render(<DashboardHarness packages={healthPackages} />);

    expect(screen.getByText(/Deprecated: Replaced by modern-pkg\./i)).toBeInTheDocument();
    expect(screen.getByText('Scorecard 3.2/10')).toBeInTheDocument();
    expect(screen.getByText('Scorecard 8.1/10')).toBeInTheDocument();

    const deprecatedChip = screen.getByRole('button', { name: 'Deprecated' });
    await user.click(deprecatedChip);
    expect(screen.getByText('deprecated-pkg')).toBeInTheDocument();
    expect(screen.queryByText('archived-pkg')).not.toBeInTheDocument();
    expect(screen.queryByText('healthy-pkg')).not.toBeInTheDocument();

    await user.click(deprecatedChip);
    const staleChip = screen.getByRole('button', { name: 'Stale' });
    await user.click(staleChip);
    expect(screen.getByText('archived-pkg')).toBeInTheDocument();
    expect(screen.queryByText('deprecated-pkg')).not.toBeInTheDocument();

    await user.click(staleChip);
    const archivedChip = screen.getByRole('button', { name: 'Archived' });
    await user.click(archivedChip);
    expect(screen.getByText('archived-pkg')).toBeInTheDocument();
    expect(screen.queryByText('healthy-pkg')).not.toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: 'All' }));
    expect(screen.getByText('healthy-pkg')).toBeInTheDocument();
  });

  it('wires Quick Wins PR copy, branch creation, and bulk Copy PR Description actions', async () => {
    const user = userEvent.setup();
    const onCopyQuickWinsPr = vi.fn();
    const onOpenQuickWinsBranch = vi.fn();
    const onCopyPrDescription = vi.fn();

    render(
      <DashboardHarness
        canUpdatePackages={true}
        onUpdatePackages={vi.fn()}
        onCopyQuickWinsPr={onCopyQuickWinsPr}
        onOpenQuickWinsBranch={onOpenQuickWinsBranch}
        onCopyPrDescription={onCopyPrDescription}
      />,
    );

    await user.click(screen.getByRole('button', { name: /Copy Quick Wins PR/i }));
    expect(onCopyQuickWinsPr).toHaveBeenCalledTimes(1);

    await user.click(screen.getByRole('button', { name: /Create Quick Wins Branch/i }));
    expect(onOpenQuickWinsBranch).toHaveBeenCalledTimes(1);

    await user.click(screen.getByRole('checkbox', { name: /select critical-pkg/i }));
    await user.click(screen.getByRole('button', { name: /Copy PR Description/i }));
    expect(onCopyPrDescription).toHaveBeenCalledWith([
      expect.objectContaining({ name: 'critical-pkg' }),
    ]);
  });

  it('displays CISA KEV pill, Peak EPSS, filters by KEV, and sorts by EPSS column', async () => {
    const user = userEvent.setup();
    const exploitPackages: PackageAnalysisResult[] = [
      makePkg({
        name: 'low-epss-pkg',
        riskScore: 60,
        securityAdvisories: [
          {
            id: 'CVE-2024-0001',
            severity: 'High',
            summary: 'Low exploitability',
            isKnownExploited: false,
            epssScore: 0.052,
            epssPercentile: 0.712,
          },
        ],
      }),
      makePkg({
        name: 'kev-high-epss-pkg',
        riskScore: 20,
        riskLevel: 'Low',
        semVerJump: 'Patch',
        securityAdvisories: [
          {
            id: 'CVE-2024-9999',
            severity: 'Medium',
            summary: 'Actively exploited flaw',
            isKnownExploited: true,
            epssScore: 0.915,
            epssPercentile: 0.996,
            kevDateAdded: '2024-05-01',
          },
        ],
      }),
      makePkg({
        name: 'clean-pkg',
        riskScore: 10,
        riskLevel: 'Low',
        semVerJump: 'Patch',
        securityAdvisories: [],
      }),
    ];

    render(<DashboardHarness packages={exploitPackages} />);

    // SummaryCards pills
    const kevSummaryBtn = screen.getByRole('button', { name: /Actively Exploited \(KEV\)/i });
    expect(kevSummaryBtn).toHaveTextContent('1');
    expect(screen.getByText('Peak EPSS')).toBeInTheDocument();
    expect(screen.getAllByText('91.5%').length).toBeGreaterThanOrEqual(2);
    expect(screen.getByText('99.6% pct')).toBeInTheDocument();
    expect(screen.getByText('5.2%')).toBeInTheDocument();

    // EPSS header info tooltip is linked via aria-describedby and separate from sort button
    const epssInfoBtn = screen.getByRole('button', { name: 'About EPSS scores' });
    const tooltipId = epssInfoBtn.getAttribute('aria-describedby');
    expect(tooltipId).toBeTruthy();
    const tooltip = document.getElementById(tooltipId!);
    expect(tooltip).toHaveAttribute('role', 'tooltip');
    expect(tooltip).toHaveTextContent(/30 days/i);
    expect(tooltip).toHaveTextContent(/Exploit Prediction Scoring System/i);

    // Sort by EPSS descending (first click on unsorted column sorts desc or asc; check both)
    const epssHeaderBtn = screen.getByRole('button', { name: 'EPSS' });
    await user.click(epssHeaderBtn);
    let ordered = screen
      .getAllByRole('row')
      .slice(1)
      .map((row) => row.getAttribute('data-package-id'));
    if (ordered[0] !== 'npm:kev-high-epss-pkg@1.0.0') {
      await user.click(epssHeaderBtn);
      ordered = screen
        .getAllByRole('row')
        .slice(1)
        .map((row) => row.getAttribute('data-package-id'));
    }
    expect(ordered[0]).toBe('npm:kev-high-epss-pkg@1.0.0');
    expect(ordered[1]).toBe('npm:low-epss-pkg@1.0.0');

    // Toggle CISA KEV filter chip
    const kevChip = screen.getByRole('button', { name: 'CISA KEV' });
    await user.click(kevChip);
    expect(screen.getByText('kev-high-epss-pkg')).toBeInTheDocument();
    expect(screen.queryByText('low-epss-pkg')).not.toBeInTheDocument();
    expect(screen.queryByText('clean-pkg')).not.toBeInTheDocument();

    // Remove via removable pill
    await user.click(screen.getByRole('button', { name: 'Remove CISA KEV filter' }));
    expect(screen.getByText('low-epss-pkg')).toBeInTheDocument();
    expect(screen.getByText('clean-pkg')).toBeInTheDocument();

    // Toggle via SummaryCards KEV pill
    await user.click(kevSummaryBtn);
    expect(screen.getByText('kev-high-epss-pkg')).toBeInTheDocument();
    expect(screen.queryByText('low-epss-pkg')).not.toBeInTheDocument();
  });

  it('supports project filtering, project badge display, and Group by Project mode', async () => {
    const user = userEvent.setup();
    const projects = [
      {
        manifestId: 'm-api',
        projectName: 'DepAnalyzer.Api',
        ecosystem: 'nuget' as const,
        primaryManifestFile: 'backend/DepAnalyzer.Api/DepAnalyzer.Api.csproj',
        summary: {
          totalPackages: 1,
          upgradeablePackages: 1,
          riskCounts: { Critical: 0, High: 1, Medium: 0, Low: 0 },
          totalCvesFixedByUpgrades: 0,
        },
      },
      {
        manifestId: 'm-web',
        projectName: 'frontend',
        ecosystem: 'npm' as const,
        primaryManifestFile: 'frontend/package.json',
        summary: {
          totalPackages: 1,
          upgradeablePackages: 1,
          riskCounts: { Critical: 0, High: 0, Medium: 0, Low: 1 },
          totalCvesFixedByUpgrades: 0,
        },
      },
    ];
    const multiPackages: PackageAnalysisResult[] = [
      makePkg({
        id: 'm-api::nuget:newtonsoft.json@12.0.3',
        name: 'Newtonsoft.Json',
        ecosystem: 'nuget',
        riskLevel: 'High',
        riskScore: 60,
        projectName: 'DepAnalyzer.Api',
        manifestId: 'm-api',
        manifestFile: 'backend/DepAnalyzer.Api/DepAnalyzer.Api.csproj',
      }),
      makePkg({
        id: 'm-web::npm:lodash@4.17.20',
        name: 'lodash',
        ecosystem: 'npm',
        riskLevel: 'Low',
        riskScore: 20,
        projectName: 'frontend',
        manifestId: 'm-web',
        manifestFile: 'frontend/package.json',
      }),
    ];

    function MultiProjectHarness() {
      const [projectFilter, setProjectFilter] = useState<string | null>(null);
      return (
        <DependencyTable
          packages={multiPackages}
          projects={projects}
          projectFilter={projectFilter}
          onProjectFilterChange={setProjectFilter}
          searchQuery=""
          riskTierFilter={null}
          cveSeverityFilter={null}
          quickWinsOnly={false}
          upgradeableOnly={false}
          directOnly={false}
          hasCvesOnly={false}
          selectedPackageId={null}
          onSearchChange={vi.fn()}
          onToggleUpgradeable={vi.fn()}
          onToggleDirect={vi.fn()}
          onToggleHasCves={vi.fn()}
          onSelectAllChip={vi.fn()}
          onClearRiskFilter={vi.fn()}
          onClearCveFilter={vi.fn()}
          onClearQuickWins={vi.fn()}
          onClearAllFilters={() => setProjectFilter(null)}
          onSelectPackage={vi.fn()}
        />
      );
    }

    render(<MultiProjectHarness />);

    expect(screen.getByText('Newtonsoft.Json')).toBeInTheDocument();
    expect(screen.getByText('lodash')).toBeInTheDocument();

    // Toggle Group by Project
    const groupBtn = screen.getByRole('button', { name: /Group by Project/i });
    await user.click(groupBtn);
    expect(groupBtn).toHaveAttribute('aria-pressed', 'true');
    expect(screen.getByText('backend/DepAnalyzer.Api/DepAnalyzer.Api.csproj')).toBeInTheDocument();
    expect(screen.getByText('frontend/package.json')).toBeInTheDocument();

    // Filter to frontend project
    await user.selectOptions(screen.getByLabelText('Filter by project'), 'm-web');
    expect(screen.getByText('lodash')).toBeInTheDocument();
    expect(screen.queryByText('Newtonsoft.Json')).not.toBeInTheDocument();

    // Remove via removable pill
    await user.click(screen.getByRole('button', { name: 'Remove project filter frontend' }));
    expect(screen.getByText('Newtonsoft.Json')).toBeInTheDocument();
  });

  it('shows Imported in repo vs No direct imports found badges and filters with Used in code chip', async () => {
    const user = userEvent.setup();
    const reachPackages: PackageAnalysisResult[] = [
      makePkg({
        name: 'vuln-imported',
        isDirect: true,
        riskLevel: 'Low',
        riskScore: 20,
        semVerJump: 'Patch',
        securityAdvisories: [
          { id: 'GHSA-1', severity: 'High', summary: 'Issue', fixedInVersion: '1.0.1' },
        ],
        usageLocations: [
          { filePath: 'src/app.ts', lineNumber: 1, snippet: "import x from 'vuln-imported';" },
        ],
      }),
      makePkg({
        name: 'vuln-unused',
        isDirect: true,
        riskLevel: 'Low',
        riskScore: 20,
        semVerJump: 'Patch',
        securityAdvisories: [
          { id: 'GHSA-2', severity: 'Medium', summary: 'Issue', fixedInVersion: '1.0.1' },
        ],
        usageLocations: [],
      }),
      makePkg({
        name: 'vuln-transitive',
        isDirect: false,
        riskLevel: 'Low',
        riskScore: 5,
        semVerJump: 'Patch',
        securityAdvisories: [
          { id: 'GHSA-3', severity: 'Medium', summary: 'Issue', fixedInVersion: '1.0.1' },
        ],
        usageLocations: [],
      }),
      makePkg({
        name: 'clean-minor',
        isDirect: true,
        riskLevel: 'Medium',
        riskScore: 30,
        semVerJump: 'Minor',
        securityAdvisories: [],
        usageLocations: [],
      }),
    ];

    const { rerender } = render(
      <DashboardHarness packages={reachPackages} usageScanAvailable={true} />,
    );

    const rows = screen.getAllByRole('row').slice(1);
    const importedRow = rows.find((r) => r.getAttribute('data-package-id') === 'npm:vuln-imported@1.0.0')!;
    const unusedRow = rows.find((r) => r.getAttribute('data-package-id') === 'npm:vuln-unused@1.0.0')!;
    const transRow = rows.find((r) => r.getAttribute('data-package-id') === 'npm:vuln-transitive@1.0.0')!;
    const cleanRow = rows.find((r) => r.getAttribute('data-package-id') === 'npm:clean-minor@1.0.0')!;

    expect(within(importedRow).getByText('Imported in repo')).toBeInTheDocument();
    expect(within(importedRow).getByText('1 file')).toBeInTheDocument();

    const noImportsBadge = within(unusedRow).getByText('No direct imports found');
    expect(noImportsBadge).toBeInTheDocument();
    expect(noImportsBadge).toHaveAttribute('title', expect.stringMatching(/transitive/i));

    expect(within(transRow).queryByText('No direct imports found')).not.toBeInTheDocument();
    expect(within(cleanRow).queryByText('No direct imports found')).not.toBeInTheDocument();

    // Filter with Used in code chip and combine with Has CVEs
    const usedChip = screen.getByRole('button', { name: 'Used in code' });
    await user.click(usedChip);
    expect(usedChip).toHaveAttribute('aria-pressed', 'true');
    expect(screen.getByText('vuln-imported')).toBeInTheDocument();
    expect(screen.queryByText('vuln-unused')).not.toBeInTheDocument();
    expect(screen.queryByText('clean-minor')).not.toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: 'Remove Used in code filter' }));
    expect(screen.getByText('vuln-unused')).toBeInTheDocument();

    // When usage scan is unavailable, "No direct imports found" must not render
    rerender(<DashboardHarness packages={reachPackages} usageScanAvailable={false} />);
    expect(screen.queryByText('No direct imports found')).not.toBeInTheDocument();
    expect(screen.getByText('Imported in repo')).toBeInTheDocument();
  });
});
