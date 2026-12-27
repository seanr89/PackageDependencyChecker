import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { AnalysisResponse, PackageAnalysisResult } from '../types/analysis';
import * as analyzerClient from '../api/analyzerClient';
import { QuickWinsBranchModal } from './QuickWinsBranchModal';

vi.mock('../api/analyzerClient', async () => {
  const actual = await vi.importActual<typeof analyzerClient>('../api/analyzerClient');
  return {
    ...actual,
    getGitRepoStatus: vi.fn(),
    createQuickWinsBranch: vi.fn(),
  };
});

const pkg: PackageAnalysisResult = {
  id: 'npm:qs@6.11.0',
  name: 'qs',
  ecosystem: 'npm',
  currentVersion: '6.11.0',
  latestVersion: '6.11.2',
  latestCompatibleVersion: '6.11.2',
  semVerJump: 'Patch',
  isDirect: true,
  scope: 'runtime',
  dependencyChain: ['app', 'qs'],
  riskLevel: 'Low',
  riskScore: 20,
  riskFactors: [],
  securityAdvisories: [
    { id: 'GHSA-1', severity: 'High', summary: 'Prototype pollution', fixedInVersion: '6.11.2' },
  ],
  breakingChanges: [],
  usageLocations: [],
};

const analysis: AnalysisResponse = {
  analysisId: 'scan-1',
  generatedAtUtc: '2026-12-27T12:00:00Z',
  ecosystem: 'npm',
  projectName: 'app',
  repoPath: '/repo/app',
  summary: {
    totalPackages: 1,
    upgradeablePackages: 1,
    riskCounts: { Critical: 0, High: 0, Medium: 0, Low: 1 },
    totalCvesFixedByUpgrades: 1,
  },
  packages: [pkg],
  warnings: [],
};

describe('QuickWinsBranchModal', () => {
  beforeEach(() => {
    vi.clearAllMocks();
  });

  it('warns on dirty working tree and requires explicit confirmation before creating branch', async () => {
    const user = userEvent.setup();
    const onBranchCreated = vi.fn();

    vi.mocked(analyzerClient.getGitRepoStatus).mockResolvedValue({
      isGitRepository: true,
      currentBranch: 'main',
      isDirty: true,
      dirtyFiles: [' M README.md'],
      isDetachedHead: false,
      suggestedBranchName: 'depcheck/quick-wins-2026-12-27',
    });

    vi.mocked(analyzerClient.createQuickWinsBranch).mockResolvedValue({
      branchName: 'depcheck/quick-wins-2026-12-27',
      previousBranch: 'main',
      committed: true,
      commitSha: 'deadbeef',
      modifiedFiles: ['package.json'],
      updateResults: [],
      analysis,
      prTitle: 'chore(deps): apply 1 security Quick Win upgrade',
      prBodyMarkdown: '## Summary\n| `qs` | `6.11.0` | `6.11.2` | Patch | Low (20) |',
      suggestedPushCommand: 'git push -u origin depcheck/quick-wins-2026-12-27',
      suggestedGhPrCommand: 'gh pr create --title "chore(deps): apply 1 security Quick Win upgrade" --body-file pr-body.md',
    });

    render(
      <QuickWinsBranchModal
        isOpen={true}
        analysisId="scan-1"
        analysis={analysis}
        packages={[pkg]}
        isQuickWins={true}
        onClose={vi.fn()}
        onBranchCreated={onBranchCreated}
      />,
    );

    expect(await screen.findByText(/Working tree has uncommitted changes/i)).toBeInTheDocument();
    expect(screen.getByText('M README.md')).toBeInTheDocument();

    const createBtn = screen.getByRole('button', { name: /Create Branch/i });
    expect(createBtn).toBeDisabled();

    await user.click(screen.getByRole('checkbox', { name: /I understand there are uncommitted changes/i }));
    expect(createBtn).toBeEnabled();

    await user.click(createBtn);

    await waitFor(() => {
      expect(analyzerClient.createQuickWinsBranch).toHaveBeenCalledWith(
        'scan-1',
        expect.objectContaining({
          branchName: 'depcheck/quick-wins-2026-12-27',
          allowDirtyWorkingTree: true,
          commitChanges: true,
        }),
      );
    });

    expect(onBranchCreated).toHaveBeenCalledTimes(1);
    expect(await screen.findByText('deadbeef')).toBeInTheDocument();
    expect(screen.getByText('git push -u origin depcheck/quick-wins-2026-12-27')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: /Copy PR Description/i })).toBeInTheDocument();
  });

  it('shows non-Git warning with Copy PR Description fallback when directory is not a Git repo', async () => {
    vi.mocked(analyzerClient.getGitRepoStatus).mockResolvedValue({
      isGitRepository: false,
      currentBranch: null,
      isDirty: false,
      dirtyFiles: [],
      isDetachedHead: false,
      suggestedBranchName: 'depcheck/quick-wins-2026-12-27',
      warningMessage: 'Not a Git repository.',
    });

    render(
      <QuickWinsBranchModal
        isOpen={true}
        analysisId="scan-1"
        analysis={analysis}
        packages={[pkg]}
        isQuickWins={true}
        onClose={vi.fn()}
        onBranchCreated={vi.fn()}
      />,
    );

    expect(await screen.findByText('Not a Git repository.')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: /Create Branch/i })).toBeDisabled();
    expect(screen.getByRole('button', { name: /Copy PR Description/i })).toBeEnabled();
  });
});
