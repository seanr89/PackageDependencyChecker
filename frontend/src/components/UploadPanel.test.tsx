import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import * as analyzerClient from '../api/analyzerClient';
import { UploadPanel } from './UploadPanel';

vi.mock('../api/analyzerClient', async () => {
  const actual = await vi.importActual<typeof import('../api/analyzerClient')>(
    '../api/analyzerClient',
  );
  return {
    ...actual,
    discoverRepo: vi.fn(),
    pickRepoDirectory: vi.fn(),
    startAnalysisUpload: vi.fn(),
  };
});

const mockedDiscoverRepo = vi.mocked(analyzerClient.discoverRepo);
const mockedPickRepoDirectory = vi.mocked(analyzerClient.pickRepoDirectory);
const mockedStartAnalysisUpload = vi.mocked(analyzerClient.startAnalysisUpload);

function createFile(name: string, content = '{}', type = 'application/json'): File {
  return new File([content], name, { type });
}

describe('UploadPanel', () => {
  beforeEach(() => {
    vi.resetAllMocks();
  });

  it('disables submit initially until valid files or a discovered project are selected', () => {
    render(<UploadPanel onAnalysisStarted={vi.fn()} />);

    const submitButton = screen.getByRole('button', { name: /analyze dependencies/i });
    expect(submitButton).toBeDisabled();
  });

  it('accepts valid npm manifests, shows missing lockfile notice for package.json alone, and submits', async () => {
    const user = userEvent.setup();
    const onAnalysisStarted = vi.fn();
    mockedStartAnalysisUpload.mockResolvedValue({
      analysisId: 'job-123',
      status: 'queued',
      eventsUrl: '/api/analysis/job-123/events',
      resultUrl: '/api/analysis/job-123',
    });

    const { container } = render(<UploadPanel onAnalysisStarted={onAnalysisStarted} />);
    const input = container.querySelector('input[type="file"]') as HTMLInputElement;
    const packageJson = createFile('package.json', '{"name":"demo"}');

    fireEvent.change(input, { target: { files: [packageJson] } });

    const stagedList = screen.getByRole('list', { name: /staged files/i });
    expect(within(stagedList).getByText('package.json')).toBeInTheDocument();
    expect(screen.getByText(/missing-lockfile warning/i)).toBeInTheDocument();

    const submitButton = screen.getByRole('button', { name: /analyze dependencies/i });
    expect(submitButton).toBeEnabled();

    await user.type(screen.getByLabelText(/local repository path/i), '/tmp/my-app');
    await user.click(submitButton);

    await waitFor(() => {
      expect(mockedStartAnalysisUpload).toHaveBeenCalledWith({
        files: [packageJson],
        repoPath: '/tmp/my-app',
      });
    });
    expect(onAnalysisStarted).toHaveBeenCalledWith(
      expect.objectContaining({ analysisId: 'job-123' }),
    );
  });

  it('supports multi-file NuGet staging including Directory.Packages.props and requires a .csproj', async () => {
    const user = userEvent.setup();
    const { container } = render(<UploadPanel onAnalysisStarted={vi.fn()} />);
    const input = container.querySelector('input[type="file"]') as HTMLInputElement;
    const submitButton = screen.getByRole('button', { name: /analyze dependencies/i });

    const propsFile = createFile(
      'Directory.Packages.props',
      '<Project />',
      'application/xml',
    );
    const lockFile = createFile('packages.lock.json', '{}');

    // Stage companion files first without .csproj
    fireEvent.change(input, { target: { files: [propsFile, lockFile] } });

    const stagedList = screen.getByRole('list', { name: /staged files/i });
    expect(within(stagedList).getByText('Directory.Packages.props')).toBeInTheDocument();
    expect(within(stagedList).getByText('packages.lock.json')).toBeInTheDocument();
    expect(screen.getByRole('alert')).toHaveTextContent(/requires at least one \.csproj/i);
    expect(submitButton).toBeDisabled();

    // Add .csproj to complete the NuGet manifest set
    const csprojFile = createFile('MyApp.csproj', '<Project />', 'application/xml');
    fireEvent.change(input, { target: { files: [csprojFile] } });

    expect(within(stagedList).getByText('MyApp.csproj')).toBeInTheDocument();
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
    expect(submitButton).toBeEnabled();

    // Remove one companion file and verify staging updates cleanly
    await user.click(screen.getByRole('button', { name: /remove packages\.lock\.json/i }));
    expect(within(stagedList).queryByText('packages.lock.json')).not.toBeInTheDocument();
    expect(within(stagedList).getByText('Directory.Packages.props')).toBeInTheDocument();
    expect(submitButton).toBeEnabled();
  });

  it('rejects unsupported file extensions and filenames with inline validation', () => {
    const { container } = render(<UploadPanel onAnalysisStarted={vi.fn()} />);
    const input = container.querySelector('input[type="file"]') as HTMLInputElement;

    const badText = createFile('notes.txt', 'hello', 'text/plain');
    const badJson = createFile('tsconfig.json', '{}', 'application/json');
    fireEvent.change(input, { target: { files: [badText, badJson] } });

    const alert = screen.getByRole('alert');
    expect(alert).toHaveTextContent(/notes\.txt/i);
    expect(alert).toHaveTextContent(/tsconfig\.json/i);
    expect(screen.getByRole('button', { name: /analyze dependencies/i })).toBeDisabled();
  });

  it('rejects mixed npm and NuGet files and re-enables submit once resolved', async () => {
    const user = userEvent.setup();
    const { container } = render(<UploadPanel onAnalysisStarted={vi.fn()} />);
    const input = container.querySelector('input[type="file"]') as HTMLInputElement;

    const npmLock = createFile('package-lock.json', '{}');
    const csproj = createFile('Api.csproj', '<Project />', 'application/xml');

    fireEvent.change(input, { target: { files: [npmLock, csproj] } });

    expect(screen.getByRole('alert')).toHaveTextContent(/mixed npm and nuget/i);
    expect(screen.getByRole('button', { name: /analyze dependencies/i })).toBeDisabled();

    await user.click(screen.getByRole('button', { name: /remove api\.csproj/i }));

    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: /analyze dependencies/i })).toBeEnabled();
  });

  it('supports Mode B repo discovery and analyzes a selected project without uploaded files', async () => {
    const user = userEvent.setup();
    const onAnalysisStarted = vi.fn();

    mockedDiscoverRepo.mockResolvedValue({
      repoPath: '/repos/sample-monorepo',
      manifests: [
        {
          id: 'web-npm',
          ecosystem: 'npm',
          displayName: 'Web App',
          primaryFile: 'frontend/package-lock.json',
          supportingFiles: ['frontend/package.json'],
          hasLockfile: true,
        },
        {
          id: 'api-nuget',
          ecosystem: 'nuget',
          displayName: 'Backend API',
          primaryFile: 'src/Api/Api.csproj',
          supportingFiles: ['Directory.Packages.props'],
          hasLockfile: false,
        },
      ],
      warnings: ['Skipped 1 unreadable directory.'],
    });

    mockedStartAnalysisUpload.mockResolvedValue({
      analysisId: 'mode-b-job',
      status: 'queued',
      eventsUrl: '/api/analysis/mode-b-job/events',
      resultUrl: '/api/analysis/mode-b-job',
    });

    render(<UploadPanel onAnalysisStarted={onAnalysisStarted} />);

    await user.type(
      screen.getByLabelText(/local repository path/i),
      '/repos/sample-monorepo',
    );
    await user.click(screen.getByRole('button', { name: /discover projects/i }));

    await waitFor(() => {
      expect(mockedDiscoverRepo).toHaveBeenCalledWith('/repos/sample-monorepo');
    });

    const discoveredGroup = screen.getByRole('group', { name: /discovered projects/i });
    expect(within(discoveredGroup).getByText('Web App')).toBeInTheDocument();
    expect(within(discoveredGroup).getByText('Backend API')).toBeInTheDocument();
    expect(within(discoveredGroup).getByText('Directory.Packages.props')).toBeInTheDocument();
    expect(within(discoveredGroup).getByText('Lockfile')).toBeInTheDocument();
    expect(within(discoveredGroup).getByText('No lockfile')).toBeInTheDocument();
    expect(screen.getByText(/skipped 1 unreadable directory/i)).toBeInTheDocument();

    const submitButton = screen.getByRole('button', { name: /analyze dependencies/i });
    expect(submitButton).toBeDisabled();

    await user.click(screen.getByLabelText(/backend api/i));
    expect(submitButton).toBeEnabled();

    await user.click(submitButton);

    await waitFor(() => {
      expect(mockedStartAnalysisUpload).toHaveBeenCalledWith({
        repoPath: '/repos/sample-monorepo',
        manifestId: 'api-nuget',
      });
    });
    expect(onAnalysisStarted).toHaveBeenCalledWith(
      expect.objectContaining({ analysisId: 'mode-b-job' }),
    );
  });

  it('surfaces API error details when discovery fails', async () => {
    const user = userEvent.setup();
    mockedDiscoverRepo.mockRejectedValue(
      new analyzerClient.ApiError(400, 'Repository directory does not exist.'),
    );

    render(<UploadPanel onAnalysisStarted={vi.fn()} />);

    await user.type(screen.getByLabelText(/local repository path/i), '/nope');
    await user.click(screen.getByRole('button', { name: /discover projects/i }));

    await waitFor(() => {
      expect(screen.getByRole('alert')).toHaveTextContent(
        'Repository directory does not exist.',
      );
    });
  });

  it('populates Local Repository Path from the native directory picker and ignores cancellation', async () => {
    const user = userEvent.setup();
    mockedPickRepoDirectory
      .mockResolvedValueOnce({ cancelled: false, repoPath: '/Users/dev/my-repo' })
      .mockResolvedValueOnce({ cancelled: true, repoPath: null });

    render(<UploadPanel onAnalysisStarted={vi.fn()} />);

    const pathInput = screen.getByLabelText(/local repository path/i);
    const browseButton = screen.getByRole('button', { name: /^browse$/i });

    await user.click(browseButton);

    await waitFor(() => {
      expect(mockedPickRepoDirectory).toHaveBeenCalledWith(undefined);
      expect(pathInput).toHaveValue('/Users/dev/my-repo');
    });

    // Clicking Browse again passes the current path as initialPath; cancellation preserves it
    await user.click(browseButton);

    await waitFor(() => {
      expect(mockedPickRepoDirectory).toHaveBeenLastCalledWith('/Users/dev/my-repo');
      expect(pathInput).toHaveValue('/Users/dev/my-repo');
    });
  });

  it('surfaces an inline alert when the directory picker fails', async () => {
    const user = userEvent.setup();
    mockedPickRepoDirectory.mockRejectedValue(
      new analyzerClient.ApiError(501, 'No native folder picker is available.'),
    );

    render(<UploadPanel onAnalysisStarted={vi.fn()} />);

    await user.click(screen.getByRole('button', { name: /^browse$/i }));

    await waitFor(() => {
      expect(screen.getByRole('alert')).toHaveTextContent(
        'No native folder picker is available.',
      );
    });
  });

  it('accepts Dockerfile uploads and rejects mixing Docker with npm manifests', async () => {
    const user = userEvent.setup();
    const { container } = render(<UploadPanel onAnalysisStarted={vi.fn()} />);
    const input = container.querySelector('input[type="file"]') as HTMLInputElement;

    const dockerfile = createFile('Dockerfile.prod', 'FROM node:20-alpine\nUSER node', 'text/plain');
    fireEvent.change(input, { target: { files: [dockerfile] } });

    const stagedList = screen.getByRole('list', { name: /staged files/i });
    expect(within(stagedList).getByText('Dockerfile.prod')).toBeInTheDocument();
    expect(within(stagedList).getByText('Docker')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: /analyze dependencies/i })).toBeEnabled();

    const pkgJson = createFile('package.json', '{}');
    fireEvent.change(input, { target: { files: [pkgJson] } });

    expect(screen.getByRole('alert')).toHaveTextContent(/mixed npm and docker/i);
    expect(screen.getByRole('button', { name: /analyze dependencies/i })).toBeDisabled();

    await user.click(screen.getByRole('button', { name: /remove package\.json/i }));
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: /analyze dependencies/i })).toBeEnabled();
  });

  it('supports discovering workspaces, Scan All, and multi-manifest submission in Mode B', async () => {
    const user = userEvent.setup();
    const onAnalysisStarted = vi.fn();

    mockedDiscoverRepo.mockResolvedValue({
      repoPath: '/repos/full-stack',
      manifests: [
        {
          id: 'm-api',
          ecosystem: 'nuget',
          displayName: 'DepAnalyzer.Api',
          primaryFile: 'backend/DepAnalyzer.Api/DepAnalyzer.Api.csproj',
          supportingFiles: [],
          hasLockfile: false,
        },
        {
          id: 'm-web',
          ecosystem: 'npm',
          displayName: 'frontend',
          primaryFile: 'frontend/package-lock.json',
          supportingFiles: ['frontend/package.json'],
          hasLockfile: true,
        },
      ],
      workspaces: [
        {
          id: 'ws-sln',
          kind: 'dotnet-solution',
          displayName: 'PackageDependencyChecker',
          rootFile: 'PackageDependencyChecker.slnx',
          manifestIds: ['m-api'],
        },
      ],
      warnings: [],
    });
    mockedStartAnalysisUpload.mockResolvedValue({
      analysisId: 'job-multi',
      status: 'queued',
      eventsUrl: '/api/analysis/job-multi/events',
      resultUrl: '/api/analysis/job-multi',
    });

    render(<UploadPanel onAnalysisStarted={onAnalysisStarted} />);

    await user.type(screen.getByLabelText(/local repository path/i), '/repos/full-stack');
    await user.click(screen.getByRole('button', { name: /discover projects/i }));

    await waitFor(() => {
      expect(screen.getByText('PackageDependencyChecker.slnx')).toBeInTheDocument();
    });

    // Click workspace card -> submits workspaceId
    const wsBtn = screen.getByRole('button', { name: /PackageDependencyChecker/i });
    await user.click(wsBtn);
    expect(wsBtn).toHaveAttribute('aria-pressed', 'true');
    expect(screen.getByRole('button', { name: /Analyze Workspace \(1 Project\)/i })).toBeEnabled();

    await user.click(screen.getByRole('button', { name: /Analyze Workspace/i }));
    await waitFor(() => {
      expect(mockedStartAnalysisUpload).toHaveBeenCalledWith({
        repoPath: '/repos/full-stack',
        workspaceId: 'ws-sln',
      });
    });

    // Click Scan All -> submits both manifestIds
    await user.click(screen.getByRole('button', { name: /^Scan All$/i }));
    await user.click(screen.getByRole('button', { name: /Analyze 2 Projects/i }));

    await waitFor(() => {
      expect(mockedStartAnalysisUpload).toHaveBeenLastCalledWith({
        repoPath: '/repos/full-stack',
        manifestIds: ['m-api', 'm-web'],
      });
    });
  });
});
