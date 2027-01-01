import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { AnalysisResponse, PackageAnalysisResult } from '../types/analysis';
import * as analyzerClient from '../api/analyzerClient';
import { PackageUpdateModal } from './PackageUpdateModal';

vi.mock('../api/analyzerClient', async () => {
  const actual = await vi.importActual<typeof analyzerClient>('../api/analyzerClient');
  return {
    ...actual,
    previewPackageUpdates: vi.fn(),
    updateAnalysisPackages: vi.fn(),
    verifyPackageUpdates: vi.fn(),
    rollbackPackageUpdates: vi.fn(),
  };
});

const pkg: PackageAnalysisResult = {
  id: 'npm:lodash@4.17.20',
  name: 'lodash',
  ecosystem: 'npm',
  currentVersion: '4.17.20',
  latestVersion: '4.17.21',
  latestCompatibleVersion: '4.17.21',
  semVerJump: 'Patch',
  isDirect: true,
  scope: 'runtime',
  dependencyChain: ['lodash'],
  riskLevel: 'Low',
  riskScore: 20,
  riskFactors: [],
  securityAdvisories: [],
  breakingChanges: [],
  usageLocations: [],
};

const analysis: AnalysisResponse = {
  analysisId: 'scan-1',
  generatedAtUtc: '2026-12-27T12:00:00Z',
  ecosystem: 'npm',
  projectName: 'web',
  repoPath: '/repo/web',
  summary: {
    totalPackages: 1,
    upgradeablePackages: 1,
    riskCounts: { Critical: 0, High: 0, Medium: 0, Low: 1 },
    totalCvesFixedByUpgrades: 0,
  },
  packages: [pkg],
  warnings: [],
};

describe('PackageUpdateModal', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.mocked(analyzerClient.previewPackageUpdates).mockResolvedValue({
      results: [
        {
          packageId: pkg.id,
          packageName: pkg.name,
          status: 'updated',
          previousVersion: '4.17.20',
          updatedVersion: '4.17.21',
          modifiedFiles: ['package.json'],
          message: 'Updated lodash',
        },
      ],
      fileDiffs: [
        {
          filePath: 'package.json',
          ecosystem: 'npm',
          unifiedDiff: '--- a/package.json\n+++ b/package.json',
          lines: [
            { kind: 'context', oldLineNumber: 3, newLineNumber: 3, content: '  "dependencies": {' },
            { kind: 'removed', oldLineNumber: 4, newLineNumber: null, content: '    "lodash": "^4.17.20"' },
            { kind: 'added', oldLineNumber: null, newLineNumber: 4, content: '    "lodash": "^4.17.21"' },
            { kind: 'context', oldLineNumber: 5, newLineNumber: 5, content: '  }' },
          ],
          additions: 1,
          deletions: 1,
        },
      ],
      hasChanges: true,
    });
  });

  it('renders manifest diff preview without applying until user confirms', async () => {
    render(
      <PackageUpdateModal
        isOpen={true}
        analysisId="scan-1"
        packages={[pkg]}
        onClose={vi.fn()}
        onAnalysisUpdated={vi.fn()}
        onRollbackComplete={vi.fn()}
      />,
    );

    expect(await screen.findByText('package.json')).toBeInTheDocument();
    expect(screen.getByText('"lodash": "^4.17.20"')).toBeInTheDocument();
    expect(screen.getByText('"lodash": "^4.17.21"')).toBeInTheDocument();
    expect(analyzerClient.updateAnalysisPackages).not.toHaveBeenCalled();

    // Verification checkboxes default to unchecked
    expect(screen.getByRole('checkbox', { name: /Sync lockfile/i })).not.toBeChecked();
    expect(screen.getByRole('checkbox', { name: /Run build/i })).not.toBeChecked();
    expect(screen.getByRole('checkbox', { name: /Run tests/i })).not.toBeChecked();
  });

  it('runs apply then opt-in verify and displays captured stdout and refreshed lockfile notice', async () => {
    const user = userEvent.setup();
    const onAnalysisUpdated = vi.fn();

    vi.mocked(analyzerClient.updateAnalysisPackages).mockResolvedValue({
      results: [
        {
          packageId: pkg.id,
          packageName: pkg.name,
          status: 'updated',
          previousVersion: '4.17.20',
          updatedVersion: '4.17.21',
          modifiedFiles: ['package.json'],
          message: 'Updated lodash',
        },
      ],
      analysis,
      rollbackId: 'rb-123',
    });

    vi.mocked(analyzerClient.verifyPackageUpdates).mockResolvedValue({
      verification: {
        succeeded: true,
        lockfileRefreshed: true,
        refreshedLockfiles: ['package-lock.json'],
        steps: [
          {
            kind: 'lockfile-sync',
            ecosystem: 'npm',
            workingDirectory: '.',
            command: 'npm install --package-lock-only',
            status: 'succeeded',
            exitCode: 0,
            durationMs: 420,
            stdout: 'added 1 package, audited 50 packages',
            stderr: '',
          },
        ],
      },
      analysis,
      rollbackId: 'rb-123',
    });

    render(
      <PackageUpdateModal
        isOpen={true}
        analysisId="scan-1"
        packages={[pkg]}
        onClose={vi.fn()}
        onAnalysisUpdated={onAnalysisUpdated}
        onRollbackComplete={vi.fn()}
      />,
    );

    await screen.findByText('package.json');
    await user.click(screen.getByRole('checkbox', { name: /Sync lockfile/i }));

    // npm mode radio appears
    expect(screen.getByRole('radio', { name: /npm install --package-lock-only/i })).toBeChecked();
    await user.click(screen.getByRole('button', { name: /Apply & Verify/i }));

    await waitFor(() => {
      expect(analyzerClient.updateAnalysisPackages).toHaveBeenCalledTimes(1);
      expect(analyzerClient.verifyPackageUpdates).toHaveBeenCalledWith('scan-1', {
        rollbackId: 'rb-123',
        modifiedFiles: ['package.json'],
        verification: {
          syncLockfile: true,
          npmSyncMode: 'package-lock-only',
          runBuild: false,
          runTests: false,
        },
      });
    });

    expect(await screen.findByText(/Refreshed and re-scored lockfile/i)).toBeInTheDocument();
    expect(screen.getByText('added 1 package, audited 50 packages')).toBeInTheDocument();
    expect(onAnalysisUpdated).toHaveBeenCalledTimes(1);
  });

  it('shows failure alert with stderr and reverts changes via one-click rollback', async () => {
    const user = userEvent.setup();
    const onRollbackComplete = vi.fn();

    vi.mocked(analyzerClient.updateAnalysisPackages).mockResolvedValue({
      results: [
        {
          packageId: pkg.id,
          packageName: pkg.name,
          status: 'updated',
          previousVersion: '4.17.20',
          updatedVersion: '4.17.21',
          modifiedFiles: ['package.json'],
          message: 'Updated lodash',
        },
      ],
      analysis,
      rollbackId: 'rb-fail',
    });

    vi.mocked(analyzerClient.verifyPackageUpdates).mockResolvedValue({
      verification: {
        succeeded: false,
        lockfileRefreshed: false,
        refreshedLockfiles: [],
        steps: [
          {
            kind: 'test',
            ecosystem: 'npm',
            workingDirectory: '.',
            command: 'npm test',
            status: 'failed',
            exitCode: 1,
            durationMs: 900,
            stdout: '',
            stderr: 'AssertionError: expected true to be false',
            message: 'Exited with code 1.',
          },
        ],
      },
      analysis,
      rollbackId: 'rb-fail',
    });

    vi.mocked(analyzerClient.rollbackPackageUpdates).mockResolvedValue({
      rollbackId: 'rb-fail',
      restoredFiles: ['package.json'],
      removedFiles: [],
      analysis,
      message: 'Reverted 1 modified file(s).',
    });

    render(
      <PackageUpdateModal
        isOpen={true}
        analysisId="scan-1"
        packages={[pkg]}
        onClose={vi.fn()}
        onAnalysisUpdated={vi.fn()}
        onRollbackComplete={onRollbackComplete}
      />,
    );

    await screen.findByText('package.json');
    await user.click(screen.getByRole('checkbox', { name: /Run tests/i }));
    await user.click(screen.getByRole('button', { name: /Apply & Verify/i }));

    expect(await screen.findByText(/Verification failed after updating 1 package/i)).toBeInTheDocument();
    expect(screen.getByText('AssertionError: expected true to be false')).toBeVisible();

    await user.click(screen.getByRole('button', { name: /Revert Manifest Changes/i }));

    await waitFor(() => {
      expect(analyzerClient.rollbackPackageUpdates).toHaveBeenCalledWith('scan-1', {
        rollbackId: 'rb-fail',
      });
    });

    expect(onRollbackComplete).toHaveBeenCalledTimes(1);
    expect(await screen.findByText('Reverted 1 modified file(s).')).toBeInTheDocument();
  });
});
