import { useState } from 'react';
import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it } from 'vitest';
import type { PackageAnalysisResult, RiskLevel } from '../types/analysis';
import type { CveSeverityBucket } from '../utils/risk';
import { DependencyTable } from './DependencyTable';
import { RiskMatrix } from './RiskMatrix';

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

const MATRIX_PACKAGES: PackageAnalysisResult[] = [
  makePkg({
    name: 'crit-crit',
    riskLevel: 'Critical',
    riskScore: 90,
    securityAdvisories: [
      { id: 'GHSA-1', severity: 'Critical', summary: 'RCE flaw' },
    ],
  }),
  makePkg({
    name: 'high-none',
    riskLevel: 'High',
    riskScore: 60,
    securityAdvisories: [],
  }),
  makePkg({
    name: 'low-high-upgradeable',
    riskLevel: 'Low',
    riskScore: 10,
    semVerJump: 'Patch',
    latestVersion: '1.0.1',
    securityAdvisories: [
      { id: 'GHSA-2', severity: 'High', summary: 'Prototype pollution' },
    ],
  }),
  makePkg({
    name: 'low-med-none',
    riskLevel: 'Low',
    riskScore: 0,
    semVerJump: 'None',
    latestVersion: '1.0.0',
    securityAdvisories: [
      { id: 'GHSA-3', severity: 'Medium', summary: 'Unpatched advisory' },
    ],
  }),
  makePkg({
    name: 'low-none',
    riskLevel: 'Low',
    riskScore: 5,
    semVerJump: 'Patch',
    latestVersion: '1.0.2',
    securityAdvisories: [],
  }),
];

function CrossFilterHarness() {
  const [riskTierFilter, setRiskTierFilter] = useState<RiskLevel | null>(null);
  const [cveSeverityFilter, setCveSeverityFilter] =
    useState<CveSeverityBucket | null>(null);

  const handleSelectCell = (risk: RiskLevel, cve: CveSeverityBucket) => {
    if (riskTierFilter === risk && cveSeverityFilter === cve) {
      setRiskTierFilter(null);
      setCveSeverityFilter(null);
      return;
    }
    setRiskTierFilter(risk);
    setCveSeverityFilter(cve);
  };

  return (
    <div>
      <RiskMatrix
        packages={MATRIX_PACKAGES}
        riskTierFilter={riskTierFilter}
        cveSeverityFilter={cveSeverityFilter}
        onSelectCell={handleSelectCell}
        onClearMatrixFilter={() => {
          setRiskTierFilter(null);
          setCveSeverityFilter(null);
        }}
      />
      <DependencyTable
        packages={MATRIX_PACKAGES}
        searchQuery=""
        riskTierFilter={riskTierFilter}
        cveSeverityFilter={cveSeverityFilter}
        quickWinsOnly={false}
        upgradeableOnly={false}
        directOnly={false}
        hasCvesOnly={false}
        selectedPackageId={null}
        onSearchChange={() => {}}
        onToggleUpgradeable={() => {}}
        onToggleDirect={() => {}}
        onToggleHasCves={() => {}}
        onSelectAllChip={() => {
          setRiskTierFilter(null);
          setCveSeverityFilter(null);
        }}
        onClearRiskFilter={() => setRiskTierFilter(null)}
        onClearCveFilter={() => setCveSeverityFilter(null)}
        onClearQuickWins={() => {}}
        onClearAllFilters={() => {
          setRiskTierFilter(null);
          setCveSeverityFilter(null);
        }}
        onSelectPackage={() => {}}
      />
    </div>
  );
}

describe('RiskMatrix', () => {
  it('renders a 4x5 matrix with accurate bucket counts and highlights Quick Wins cells', () => {
    const { container } = render(<CrossFilterHarness />);

    const cells = container.querySelectorAll('button[data-risk][data-cve]');
    expect(cells).toHaveLength(20);

    // Quick Wins accent strictly on Low Risk x (Critical, High, Medium, Low) CVE columns
    const quickWinCells = container.querySelectorAll('button[data-quick-win="true"]');
    expect(quickWinCells).toHaveLength(4);
    expect(
      container.querySelector('button[data-risk="Low"][data-cve="None"]'),
    ).not.toHaveAttribute('data-quick-win');
    expect(
      container.querySelector('button[data-risk="Critical"][data-cve="Critical"]'),
    ).not.toHaveAttribute('data-quick-win');

    // Bucket counts
    expect(
      container.querySelector('button[data-risk="Critical"][data-cve="Critical"]'),
    ).toHaveTextContent('1');
    expect(
      container.querySelector('button[data-risk="High"][data-cve="None"]'),
    ).toHaveTextContent('1');
    expect(
      container.querySelector('button[data-risk="Low"][data-cve="High"]'),
    ).toHaveTextContent('1');
    expect(
      container.querySelector('button[data-risk="Low"][data-cve="Medium"]'),
    ).toHaveTextContent('1');
    expect(
      container.querySelector('button[data-risk="Low"][data-cve="None"]'),
    ).toHaveTextContent('1');
    expect(
      container.querySelector('button[data-risk="Medium"][data-cve="Low"]'),
    ).toHaveTextContent('0');
  });

  it('cross-filters DependencyTable on cell click and clears filter on second click', async () => {
    const user = userEvent.setup();
    const { container } = render(<CrossFilterHarness />);

    // Initially all 5 packages appear
    expect(screen.getByText('crit-crit')).toBeInTheDocument();
    expect(screen.getByText('high-none')).toBeInTheDocument();
    expect(screen.getByText('low-high-upgradeable')).toBeInTheDocument();
    expect(screen.getByText('low-med-none')).toBeInTheDocument();
    expect(screen.getByText('low-none')).toBeInTheDocument();

    const lowHighCell = container.querySelector(
      'button[data-risk="Low"][data-cve="High"]',
    ) as HTMLButtonElement;
    expect(lowHighCell).toHaveAttribute('aria-pressed', 'false');

    // First click cross-filters to Low + High
    await user.click(lowHighCell);
    expect(lowHighCell).toHaveAttribute('aria-pressed', 'true');
    expect(screen.getByText('low-high-upgradeable')).toBeInTheDocument();
    expect(screen.queryByText('crit-crit')).not.toBeInTheDocument();
    expect(screen.queryByText('high-none')).not.toBeInTheDocument();
    expect(screen.queryByText('low-med-none')).not.toBeInTheDocument();
    expect(screen.queryByText('low-none')).not.toBeInTheDocument();

    // Second click on same active cell clears both filters
    await user.click(lowHighCell);
    expect(lowHighCell).toHaveAttribute('aria-pressed', 'false');
    expect(screen.getByText('crit-crit')).toBeInTheDocument();
    expect(screen.getByText('high-none')).toBeInTheDocument();
    expect(screen.getByText('low-high-upgradeable')).toBeInTheDocument();
    expect(screen.getByText('low-med-none')).toBeInTheDocument();
    expect(screen.getByText('low-none')).toBeInTheDocument();
  });
});
