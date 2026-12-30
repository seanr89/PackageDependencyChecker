import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import * as analyzerClient from '../api/analyzerClient';
import { ExportMenu } from './ExportMenu';

vi.mock('../api/analyzerClient', async () => {
  const actual = await vi.importActual<typeof analyzerClient>('../api/analyzerClient');
  return {
    ...actual,
    exportReport: vi.fn(),
  };
});

describe('ExportMenu', () => {
  const mockedExportReport = vi.mocked(analyzerClient.exportReport);
  let createObjectUrlSpy: ReturnType<typeof vi.fn>;
  let revokeObjectUrlSpy: ReturnType<typeof vi.fn>;
  let anchorClickSpy: ReturnType<typeof vi.spyOn>;

  beforeEach(() => {
    mockedExportReport.mockReset();
    createObjectUrlSpy = vi.fn(() => 'blob:http://localhost/test-report');
    revokeObjectUrlSpy = vi.fn();
    Object.defineProperty(URL, 'createObjectURL', {
      configurable: true,
      writable: true,
      value: createObjectUrlSpy,
    });
    Object.defineProperty(URL, 'revokeObjectURL', {
      configurable: true,
      writable: true,
      value: revokeObjectUrlSpy,
    });
    anchorClickSpy = vi
      .spyOn(HTMLAnchorElement.prototype, 'click')
      .mockImplementation(() => {});
  });

  afterEach(() => {
    anchorClickSpy.mockRestore();
  });

  it('opens dropdown and closes on Escape or outside click', async () => {
    const user = userEvent.setup();
    render(
      <div>
        <ExportMenu analysisId="analysis-123" />
        <button type="button">Outside</button>
      </div>,
    );

    const trigger = screen.getByRole('button', { name: /Export/i });
    expect(trigger).toHaveAttribute('aria-expanded', 'false');

    await user.click(trigger);
    expect(trigger).toHaveAttribute('aria-expanded', 'true');
    expect(screen.getByLabelText('Minimum Risk Level')).toBeInTheDocument();

    // Close via Escape
    await user.keyboard('{Escape}');
    expect(trigger).toHaveAttribute('aria-expanded', 'false');
    expect(screen.queryByLabelText('Minimum Risk Level')).not.toBeInTheDocument();

    // Reopen and close via outside click
    await user.click(trigger);
    expect(screen.getByLabelText('Minimum Risk Level')).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Outside' }));
    expect(trigger).toHaveAttribute('aria-expanded', 'false');
    expect(screen.queryByLabelText('Minimum Risk Level')).not.toBeInTheDocument();
  });

  it('invokes exportReport with selected format and minRiskLevel and triggers download + revoke', async () => {
    const user = userEvent.setup();
    const fakeBlob = new Blob(['# Report'], { type: 'text/markdown' });
    mockedExportReport.mockResolvedValue({
      blob: fakeBlob,
      filename: 'dependency-risk-report.md',
    });

    render(<ExportMenu analysisId="scan-42" />);

    await user.click(screen.getByRole('button', { name: /Export/i }));
    await user.selectOptions(screen.getByLabelText('Minimum Risk Level'), 'High');
    await user.click(screen.getByRole('button', { name: /Markdown/i }));

    await waitFor(() => {
      expect(mockedExportReport).toHaveBeenCalledWith({
        analysisId: 'scan-42',
        format: 'markdown',
        minRiskLevel: 'High',
      });
    });

    expect(createObjectUrlSpy).toHaveBeenCalledWith(fakeBlob);
    expect(anchorClickSpy).toHaveBeenCalledTimes(1);
    expect(revokeObjectUrlSpy).toHaveBeenCalledWith('blob:http://localhost/test-report');
  });

  it('omits minRiskLevel when All is selected and supports HTML and JSON formats', async () => {
    const user = userEvent.setup();
    mockedExportReport.mockResolvedValueOnce({
      blob: new Blob(['<html></html>'], { type: 'text/html' }),
      filename: 'report.html',
    });
    mockedExportReport.mockResolvedValueOnce({
      blob: new Blob(['{}'], { type: 'application/json' }),
      filename: 'report.json',
    });

    render(<ExportMenu analysisId="scan-99" />);

    await user.click(screen.getByRole('button', { name: /Export/i }));
    await user.click(screen.getByRole('button', { name: /Standalone HTML/i }));

    await waitFor(() => {
      expect(mockedExportReport).toHaveBeenCalledWith({
        analysisId: 'scan-99',
        format: 'html',
      });
    });

    await user.click(screen.getByRole('button', { name: /Export/i }));
    await user.click(screen.getByRole('button', { name: /JSON/i }));

    await waitFor(() => {
      expect(mockedExportReport).toHaveBeenCalledWith({
        analysisId: 'scan-99',
        format: 'json',
      });
    });
  });

  it('shows loading state while exporting and displays role="alert" error when export fails', async () => {
    const user = userEvent.setup();
    let rejectExport!: (reason?: unknown) => void;
    mockedExportReport.mockImplementation(
      () =>
        new Promise((_resolve, reject) => {
          rejectExport = reject;
        }),
    );

    render(<ExportMenu analysisId="scan-err" />);

    await user.click(screen.getByRole('button', { name: /Export/i }));
    const jsonButton = screen.getByRole('button', { name: /JSON/i });
    await user.click(jsonButton);

    expect(screen.getByText('Exporting...')).toBeInTheDocument();
    expect(jsonButton).toBeDisabled();
    expect(screen.getByLabelText('Minimum Risk Level')).toBeDisabled();

    rejectExport(new Error('Report generation failed (500)'));

    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent('Report generation failed (500)');
    expect(screen.getByLabelText('Minimum Risk Level')).not.toBeDisabled();
    expect(createObjectUrlSpy).not.toHaveBeenCalled();
  });

  it('passes projectManifestId and groupByProject when multi-project options are chosen', async () => {
    const user = userEvent.setup();
    mockedExportReport.mockResolvedValue({
      blob: new Blob(['# Report'], { type: 'text/markdown' }),
      filename: 'dependency-report.md',
    });

    const projects = [
      {
        manifestId: 'm-api',
        projectName: 'DepAnalyzer.Api',
        ecosystem: 'nuget' as const,
        primaryManifestFile: 'backend/DepAnalyzer.Api/DepAnalyzer.Api.csproj',
        summary: {
          totalPackages: 5,
          upgradeablePackages: 2,
          riskCounts: { Critical: 0, High: 1, Medium: 1, Low: 3 },
          totalCvesFixedByUpgrades: 1,
        },
      },
      {
        manifestId: 'm-web',
        projectName: 'frontend',
        ecosystem: 'npm' as const,
        primaryManifestFile: 'frontend/package.json',
        summary: {
          totalPackages: 8,
          upgradeablePackages: 3,
          riskCounts: { Critical: 1, High: 0, Medium: 2, Low: 5 },
          totalCvesFixedByUpgrades: 2,
        },
      },
    ];

    render(<ExportMenu analysisId="scan-multi" projects={projects} />);

    await user.click(screen.getByRole('button', { name: /Export/i }));
    await user.selectOptions(screen.getByLabelText('Project'), 'm-web');
    await user.click(screen.getByLabelText('Group report by project'));
    await user.click(screen.getByRole('button', { name: /Markdown/i }));

    await waitFor(() => {
      expect(mockedExportReport).toHaveBeenCalledWith({
        analysisId: 'scan-multi',
        format: 'markdown',
        projectManifestId: 'm-web',
        groupByProject: true,
      });
    });
  });
});
