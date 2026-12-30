import { useMemo, useRef, useState } from 'react';
import {
  AlertCircle,
  CheckCircle2,
  FileCode2,
  FolderOpen,
  FolderSearch,
  Layers,
  Loader2,
  Package,
  Search,
  UploadCloud,
  X,
} from 'lucide-react';
import { discoverRepo, pickRepoDirectory, startAnalysisUpload } from '../api/analyzerClient';
import type {
  AnalysisJobAccepted,
  DiscoveredManifest,
  DiscoveredWorkspace,
  Ecosystem,
  WorkspaceKind,
} from '../types/analysis';

interface UploadPanelProps {
  onAnalysisStarted: (accepted: AnalysisJobAccepted) => void;
}

const NPM_FILENAMES = new Set(['package-lock.json', 'package.json']);
const NUGET_COMPANION_FILENAMES = new Set([
  'directory.packages.props',
  'packages.lock.json',
]);

function isDockerfileName(fileName: string): boolean {
  const baseName = fileName.trim().split(/[\\/]/).pop()?.toLowerCase() ?? '';
  if (!baseName) {
    return false;
  }
  return (
    baseName === 'dockerfile' ||
    baseName.startsWith('dockerfile.') ||
    baseName.endsWith('.dockerfile')
  );
}

function classifyFile(fileName: string): Ecosystem | null {
  const baseName = fileName.trim().split(/[\\/]/).pop()?.toLowerCase() ?? '';
  if (!baseName) {
    return null;
  }
  if (NPM_FILENAMES.has(baseName)) {
    return 'npm';
  }
  if (baseName.endsWith('.csproj') || NUGET_COMPANION_FILENAMES.has(baseName)) {
    return 'nuget';
  }
  if (isDockerfileName(baseName)) {
    return 'docker';
  }
  return null;
}

function isCsproj(fileName: string): boolean {
  return fileName.trim().toLowerCase().endsWith('.csproj');
}

function formatFileSize(bytes: number): string {
  if (bytes < 1024) {
    return `${bytes} B`;
  }
  if (bytes < 1024 * 1024) {
    return `${(bytes / 1024).toFixed(1)} KB`;
  }
  return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
}

function EcosystemBadge({ ecosystem }: { ecosystem: Ecosystem }) {
  const styles =
    ecosystem === 'npm'
      ? 'bg-amber-50 text-amber-800 ring-amber-600/20'
      : ecosystem === 'nuget'
        ? 'bg-indigo-50 text-indigo-700 ring-indigo-600/20'
        : 'bg-sky-50 text-sky-700 ring-sky-600/20';
  const label =
    ecosystem === 'npm' ? 'npm' : ecosystem === 'nuget' ? 'NuGet' : 'Docker';
  return (
    <span
      className={`inline-flex items-center rounded-md px-2 py-0.5 text-xs font-medium ring-1 ring-inset ${styles}`}
    >
      {label}
    </span>
  );
}

function WorkspaceKindBadge({ kind }: { kind: WorkspaceKind }) {
  const map: Record<WorkspaceKind, { label: string; style: string }> = {
    'dotnet-solution': {
      label: '.NET Solution',
      style: 'bg-indigo-50 text-indigo-700 ring-indigo-600/20',
    },
    'npm-workspace': {
      label: 'npm Workspace',
      style: 'bg-amber-50 text-amber-800 ring-amber-600/20',
    },
    'pnpm-workspace': {
      label: 'pnpm Workspace',
      style: 'bg-orange-50 text-orange-800 ring-orange-600/20',
    },
    'yarn-workspace': {
      label: 'Yarn Workspace',
      style: 'bg-sky-50 text-sky-700 ring-sky-600/20',
    },
  };
  const { label, style } = map[kind];
  return (
    <span
      className={`inline-flex items-center rounded-md px-2 py-0.5 text-xs font-medium ring-1 ring-inset ${style}`}
    >
      {label}
    </span>
  );
}

export function UploadPanel({ onAnalysisStarted }: UploadPanelProps) {
  const fileInputRef = useRef<HTMLInputElement | null>(null);

  const [stagedFiles, setStagedFiles] = useState<File[]>([]);
  const [rejectedMessages, setRejectedMessages] = useState<string[]>([]);
  const [isDragging, setIsDragging] = useState(false);

  const [repoPath, setRepoPath] = useState('');
  const [discoveredRepoPath, setDiscoveredRepoPath] = useState<string | null>(null);
  const [discoveredManifests, setDiscoveredManifests] = useState<DiscoveredManifest[]>([]);
  const [discoveredWorkspaces, setDiscoveredWorkspaces] = useState<DiscoveredWorkspace[]>([]);
  const [discoveryWarnings, setDiscoveryWarnings] = useState<string[]>([]);
  const [hasSearchedRepo, setHasSearchedRepo] = useState(false);
  const [selectedManifestIds, setSelectedManifestIds] = useState<string[]>([]);
  const [selectedWorkspaceId, setSelectedWorkspaceId] = useState<string | null>(null);
  const [isPickingDirectory, setIsPickingDirectory] = useState(false);
  const [isDiscovering, setIsDiscovering] = useState(false);
  const [discoveryError, setDiscoveryError] = useState<string | null>(null);

  const [isSubmitting, setIsSubmitting] = useState(false);
  const [submitError, setSubmitError] = useState<string | null>(null);

  const fileValidation = useMemo(() => {
    if (stagedFiles.length === 0) {
      return {
        ecosystem: null as Ecosystem | null,
        error: null as string | null,
        notice: null as string | null,
        isValid: false,
      };
    }

    const npmFiles = stagedFiles.filter((file) => classifyFile(file.name) === 'npm');
    const nugetFiles = stagedFiles.filter((file) => classifyFile(file.name) === 'nuget');
    const dockerFiles = stagedFiles.filter((file) => classifyFile(file.name) === 'docker');

    const presentEcosystems: string[] = [];
    if (npmFiles.length > 0) presentEcosystems.push('npm');
    if (nugetFiles.length > 0) presentEcosystems.push('NuGet');
    if (dockerFiles.length > 0) presentEcosystems.push('Docker');

    if (presentEcosystems.length > 1) {
      return {
        ecosystem: null,
        error: `Mixed ${presentEcosystems.join(' and ')} manifests are not supported in a single scan. Remove files from one ecosystem to continue.`,
        notice: null,
        isValid: false,
      };
    }

    if (dockerFiles.length > 0) {
      if (dockerFiles.length > 1) {
        return {
          ecosystem: 'docker' as const,
          error: 'Only a single Dockerfile can be analyzed per scan. Remove extra Dockerfiles.',
          notice: null,
          isValid: false,
        };
      }
      return {
        ecosystem: 'docker' as const,
        error: null,
        notice: null,
        isValid: true,
      };
    }

    if (npmFiles.length > 0) {
      const hasLockfile = npmFiles.some(
        (file) => file.name.toLowerCase() === 'package-lock.json',
      );
      return {
        ecosystem: 'npm' as const,
        error: null,
        notice: hasLockfile
          ? null
          : 'No package-lock.json staged. Direct dependencies will be analyzed with a missing-lockfile warning.',
        isValid: true,
      };
    }

    const csprojCount = nugetFiles.filter((file) => isCsproj(file.name)).length;
    if (csprojCount === 0) {
      return {
        ecosystem: 'nuget' as const,
        error: 'NuGet analysis requires at least one .csproj file alongside companion files.',
        notice: null,
        isValid: false,
      };
    }

    if (csprojCount > 1) {
      return {
        ecosystem: 'nuget' as const,
        error: 'Only a single .csproj file can be analyzed per scan. Remove extra .csproj files.',
        notice: null,
        isValid: false,
      };
    }

    return {
      ecosystem: 'nuget' as const,
      error: null,
      notice: null,
      isValid: true,
    };
  }, [stagedFiles]);

  const selectedManifestSet = useMemo(
    () => new Set(selectedManifestIds),
    [selectedManifestIds],
  );

  const selectedWorkspace = useMemo(
    () => discoveredWorkspaces.find((w) => w.id === selectedWorkspaceId) ?? null,
    [discoveredWorkspaces, selectedWorkspaceId],
  );

  const hasRepoSelection = selectedManifestIds.length > 0 || Boolean(selectedWorkspace);
  const allManifestsSelected =
    discoveredManifests.length > 0 &&
    selectedManifestIds.length === discoveredManifests.length;

  const canSubmit = !isSubmitting && (hasRepoSelection || fileValidation.isValid);

  const ingestFiles = (incoming: FileList | File[]) => {
    const fileArray = Array.from(incoming);
    if (fileArray.length === 0) {
      return;
    }

    const accepted: File[] = [];
    const rejected: string[] = [];

    for (const file of fileArray) {
      if (classifyFile(file.name) !== null) {
        accepted.push(file);
      } else {
        rejected.push(
          `'${file.name}' is not a supported manifest. Accepted: package-lock.json, package.json, .csproj, Directory.Packages.props, packages.lock.json, Dockerfile.`,
        );
      }
    }

    setRejectedMessages(rejected);
    setSubmitError(null);

    if (accepted.length > 0) {
      setSelectedManifestIds([]);
      setSelectedWorkspaceId(null);
      setStagedFiles((prev) => {
        const nextByName = new Map<string, File>();
        for (const existing of prev) {
          nextByName.set(existing.name.toLowerCase(), existing);
        }
        for (const file of accepted) {
          nextByName.set(file.name.toLowerCase(), file);
        }
        return Array.from(nextByName.values());
      });
    }
  };

  const handleFileChange = (event: React.ChangeEvent<HTMLInputElement>) => {
    if (event.target.files) {
      ingestFiles(event.target.files);
      event.target.value = '';
    }
  };

  const handleDrop = (event: React.DragEvent<HTMLDivElement>) => {
    event.preventDefault();
    setIsDragging(false);
    if (event.dataTransfer.files) {
      ingestFiles(event.dataTransfer.files);
    }
  };

  const handleRemoveFile = (fileName: string) => {
    setStagedFiles((prev) => prev.filter((f) => f.name !== fileName));
    setSubmitError(null);
  };

  const handleClearFiles = () => {
    setStagedFiles([]);
    setRejectedMessages([]);
    setSubmitError(null);
  };

  const handleBrowseDirectory = async () => {
    setIsPickingDirectory(true);
    setDiscoveryError(null);
    setSubmitError(null);

    try {
      const result = await pickRepoDirectory(repoPath.trim() || undefined);
      if (!result.cancelled && result.repoPath) {
        setRepoPath(result.repoPath);
      }
    } catch (error) {
      setDiscoveryError(
        error instanceof Error
          ? error.message
          : 'Unable to open the folder picker. Enter the directory path manually.',
      );
    } finally {
      setIsPickingDirectory(false);
    }
  };

  const handleDiscoverProjects = async () => {
    const trimmed = repoPath.trim();
    if (!trimmed) {
      setDiscoveryError('Enter a local repository directory path to discover projects.');
      return;
    }

    setIsDiscovering(true);
    setDiscoveryError(null);
    setSubmitError(null);
    setHasSearchedRepo(false);

    try {
      const response = await discoverRepo(trimmed);
      setDiscoveredRepoPath(response.repoPath);
      setDiscoveredManifests(response.manifests);
      setDiscoveredWorkspaces(response.workspaces ?? []);
      setDiscoveryWarnings(response.warnings ?? []);
      setSelectedManifestIds([]);
      setSelectedWorkspaceId(null);
      setHasSearchedRepo(true);
    } catch (error) {
      setDiscoveredManifests([]);
      setDiscoveredWorkspaces([]);
      setDiscoveryWarnings([]);
      setDiscoveredRepoPath(null);
      setSelectedManifestIds([]);
      setSelectedWorkspaceId(null);
      setDiscoveryError(
        error instanceof Error ? error.message : 'Failed to discover projects in the specified repository.',
      );
    } finally {
      setIsDiscovering(false);
    }
  };

  const handleToggleManifest = (manifestId: string) => {
    setSelectedWorkspaceId(null);
    setSelectedManifestIds((prev) =>
      prev.includes(manifestId)
        ? prev.filter((id) => id !== manifestId)
        : [...prev, manifestId],
    );
    setSubmitError(null);
  };

  const handleSelectWorkspace = (workspace: DiscoveredWorkspace) => {
    if (selectedWorkspaceId === workspace.id) {
      setSelectedWorkspaceId(null);
      setSelectedManifestIds([]);
    } else {
      setSelectedWorkspaceId(workspace.id);
      setSelectedManifestIds(workspace.manifestIds);
    }
    setSubmitError(null);
  };

  const handleToggleSelectAll = () => {
    setSelectedWorkspaceId(null);
    if (allManifestsSelected) {
      setSelectedManifestIds([]);
    } else {
      setSelectedManifestIds(discoveredManifests.map((m) => m.id));
    }
    setSubmitError(null);
  };

  const handleSubmit = async (event: React.FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    if (!canSubmit) {
      return;
    }

    setIsSubmitting(true);
    setSubmitError(null);

    try {
      let accepted: AnalysisJobAccepted;
      if (hasRepoSelection) {
        const effectiveRepoPath = discoveredRepoPath ?? repoPath.trim();
        if (selectedWorkspace) {
          accepted = await startAnalysisUpload({
            repoPath: effectiveRepoPath,
            workspaceId: selectedWorkspace.id,
          });
        } else if (selectedManifestIds.length === 1) {
          accepted = await startAnalysisUpload({
            repoPath: effectiveRepoPath,
            manifestId: selectedManifestIds[0],
          });
        } else {
          accepted = await startAnalysisUpload({
            repoPath: effectiveRepoPath,
            manifestIds: selectedManifestIds,
          });
        }
      } else {
        accepted = await startAnalysisUpload({
          files: stagedFiles,
          repoPath: repoPath.trim() || undefined,
        });
      }
      onAnalysisStarted(accepted);
    } catch (error) {
      setSubmitError(
        error instanceof Error ? error.message : 'Failed to start dependency analysis.',
      );
    } finally {
      setIsSubmitting(false);
    }
  };

  return (
    <form onSubmit={handleSubmit} className="space-y-6">
      <div className="rounded-xl border border-slate-200 bg-white p-6 shadow-sm">
        <div className="mb-5">
          <h2 className="text-lg font-semibold text-slate-900">Analyze Dependency Manifests</h2>
          <p className="mt-1 text-sm text-slate-600">
            Upload npm, NuGet, or Dockerfile manifests directly, or discover a project inside a local repository path.
          </p>
        </div>

        {/* Drag and Drop Zone */}
        <div
          onDragOver={(e) => {
            e.preventDefault();
            setIsDragging(true);
          }}
          onDragLeave={() => setIsDragging(false)}
          onDrop={handleDrop}
          className={`relative rounded-lg border-2 border-dashed p-8 text-center transition-colors ${
            isDragging
              ? 'border-blue-500 bg-blue-50'
              : 'border-slate-300 bg-slate-50/70 hover:border-slate-400'
          }`}
        >
          <input
            ref={fileInputRef}
            id="manifest-file-input"
            type="file"
            multiple
            onChange={handleFileChange}
            className="sr-only"
          />
          <UploadCloud className="mx-auto h-10 w-10 text-slate-400" aria-hidden="true" />
          <p className="mt-3 text-sm font-medium text-slate-800">
            Drag and drop manifest files here, or{' '}
            <button
              type="button"
              onClick={() => fileInputRef.current?.click()}
              className="font-semibold text-blue-600 underline-offset-2 hover:text-blue-700 hover:underline focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500 focus-visible:ring-offset-2 rounded"
            >
              browse files
            </button>
          </p>
          <p className="mt-1.5 text-xs text-slate-500">
            npm: <span className="font-mono">package-lock.json</span>,{' '}
            <span className="font-mono">package.json</span> &middot; NuGet:{' '}
            <span className="font-mono">.csproj</span>,{' '}
            <span className="font-mono">Directory.Packages.props</span>,{' '}
            <span className="font-mono">packages.lock.json</span> &middot; Docker:{' '}
            <span className="font-mono">Dockerfile</span>
          </p>
        </div>

        {/* Rejected File Alerts */}
        {rejectedMessages.length > 0 && (
          <div
            role="alert"
            className="mt-4 flex items-start gap-2.5 rounded-lg border border-rose-200 bg-rose-50 px-4 py-3 text-sm text-rose-800"
          >
            <AlertCircle className="mt-0.5 h-4 w-4 shrink-0 text-rose-600" aria-hidden="true" />
            <ul className="space-y-1">
              {rejectedMessages.map((msg) => (
                <li key={msg}>{msg}</li>
              ))}
            </ul>
          </div>
        )}

        {/* Staged File List */}
        {stagedFiles.length > 0 && (
          <div className="mt-4">
            <div className="mb-2 flex items-center justify-between">
              <h3 className="text-xs font-semibold uppercase tracking-wide text-slate-500">
                Staged Files ({stagedFiles.length})
              </h3>
              <button
                type="button"
                onClick={handleClearFiles}
                className="text-xs font-medium text-slate-500 hover:text-slate-700 focus:outline-none focus-visible:underline"
              >
                Clear all
              </button>
            </div>
            <ul
              aria-label="Staged files"
              className="divide-y divide-slate-200 overflow-hidden rounded-lg border border-slate-200 bg-white"
            >
              {stagedFiles.map((file) => {
                const eco = classifyFile(file.name);
                return (
                  <li
                    key={file.name}
                    className="flex items-center justify-between gap-3 px-3.5 py-2.5 text-sm"
                  >
                    <div className="flex min-w-0 items-center gap-2.5">
                      <FileCode2 className="h-4 w-4 shrink-0 text-slate-400" aria-hidden="true" />
                      <span className="truncate font-mono text-xs font-medium text-slate-800">
                        {file.name}
                      </span>
                      {eco && <EcosystemBadge ecosystem={eco} />}
                      <span className="hidden text-xs text-slate-400 sm:inline">
                        {formatFileSize(file.size)}
                      </span>
                    </div>
                    <button
                      type="button"
                      aria-label={`Remove ${file.name}`}
                      onClick={() => handleRemoveFile(file.name)}
                      className="rounded p-1 text-slate-400 hover:bg-slate-100 hover:text-slate-700 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500"
                    >
                      <X className="h-4 w-4" aria-hidden="true" />
                    </button>
                  </li>
                );
              })}
            </ul>

            {fileValidation.error && (
              <div
                role="alert"
                className="mt-3 flex items-start gap-2 rounded-lg border border-rose-200 bg-rose-50 px-3.5 py-2.5 text-sm text-rose-800"
              >
                <AlertCircle className="mt-0.5 h-4 w-4 shrink-0 text-rose-600" aria-hidden="true" />
                <span>{fileValidation.error}</span>
              </div>
            )}

            {fileValidation.notice && !hasRepoSelection && (
              <div className="mt-3 rounded-lg border border-amber-200 bg-amber-50 px-3.5 py-2.5 text-xs text-amber-800">
                {fileValidation.notice}
              </div>
            )}

            {hasRepoSelection && (
              <p className="mt-2 text-xs text-slate-500">
                {selectedManifestIds.length === 1
                  ? 'A discovered project is currently selected below and will be analyzed instead of the staged uploads.'
                  : `${selectedManifestIds.length} discovered projects are currently selected below and will be analyzed instead of the staged uploads.`}
              </p>
            )}
          </div>
        )}

        {/* Divider */}
        <div className="my-6 border-t border-slate-200" />

        {/* Optional Local Repo Path & Mode B Discovery */}
        <div className="space-y-3">
          <div>
            <label
              htmlFor="repo-path-input"
              className="block text-sm font-medium text-slate-800"
            >
              Local Repository Path <span className="font-normal text-slate-500">(optional)</span>
            </label>
            <p id="repo-path-help" className="mt-0.5 text-xs text-slate-500">
              Attach a local repository to scan source usage for breaking upgrades, or discover manifests directly.
            </p>
          </div>

          <div className="flex flex-col gap-2 sm:flex-row">
            <input
              id="repo-path-input"
              name="repoPath"
              type="text"
              autoCorrect="off"
              autoCapitalize="none"
              spellCheck={false}
              aria-describedby={
                discoveryError ? 'repo-path-help repo-path-error' : 'repo-path-help'
              }
              aria-invalid={discoveryError ? true : undefined}
              value={repoPath}
              onChange={(e) => {
                setRepoPath(e.target.value);
                setDiscoveryError(null);
              }}
              placeholder="/path/to/your/repository"
              className="block flex-1 rounded-lg border border-slate-300 bg-white px-3.5 py-2 font-mono text-sm text-slate-900 placeholder:text-slate-400 focus:border-blue-500 focus:outline-none focus:ring-2 focus:ring-blue-500/20"
            />
            <button
              type="button"
              onClick={handleBrowseDirectory}
              disabled={isPickingDirectory || isDiscovering}
              className="inline-flex items-center justify-center gap-2 rounded-lg border border-slate-300 bg-white px-3.5 py-2 text-sm font-medium text-slate-700 shadow-sm transition-colors hover:bg-slate-50 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500 focus-visible:ring-offset-2 disabled:cursor-not-allowed disabled:opacity-50"
            >
              {isPickingDirectory ? (
                <Loader2 className="h-4 w-4 animate-spin" aria-hidden="true" />
              ) : (
                <FolderOpen className="h-4 w-4" aria-hidden="true" />
              )}
              Browse
            </button>
            <button
              type="button"
              onClick={handleDiscoverProjects}
              disabled={isDiscovering || isPickingDirectory || !repoPath.trim()}
              className="inline-flex items-center justify-center gap-2 rounded-lg border border-slate-300 bg-white px-4 py-2 text-sm font-medium text-slate-700 shadow-sm transition-colors hover:bg-slate-50 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500 focus-visible:ring-offset-2 disabled:cursor-not-allowed disabled:opacity-50"
            >
              {isDiscovering ? (
                <Loader2 className="h-4 w-4 animate-spin" aria-hidden="true" />
              ) : (
                <FolderSearch className="h-4 w-4" aria-hidden="true" />
              )}
              Discover Projects
            </button>
          </div>

          {discoveryError && (
            <div
              id="repo-path-error"
              role="alert"
              className="flex items-start gap-2 rounded-lg border border-rose-200 bg-rose-50 px-3.5 py-2.5 text-sm text-rose-800"
            >
              <AlertCircle className="mt-0.5 h-4 w-4 shrink-0 text-rose-600" aria-hidden="true" />
              <span>{discoveryError}</span>
            </div>
          )}

          {discoveryWarnings.length > 0 && (
            <div className="rounded-lg border border-amber-200 bg-amber-50 px-3.5 py-2.5 text-xs text-amber-900">
              <p className="font-semibold">Discovery warnings</p>
              <ul className="mt-1 list-disc space-y-0.5 pl-4">
                {discoveryWarnings.map((warning) => (
                  <li key={warning}>{warning}</li>
                ))}
              </ul>
            </div>
          )}

          {hasSearchedRepo && discoveredManifests.length === 0 && !discoveryError && (
            <div className="flex items-center gap-2 rounded-lg border border-slate-200 bg-slate-50 px-3.5 py-3 text-sm text-slate-600">
              <Search className="h-4 w-4 text-slate-400" aria-hidden="true" />
              <span>No supported npm or NuGet manifests were found in this directory.</span>
            </div>
          )}

          {discoveredWorkspaces.length > 0 && (
            <fieldset className="space-y-2 pt-1">
              <legend className="text-xs font-semibold uppercase tracking-wide text-slate-500">
                Workspaces &amp; Solutions ({discoveredWorkspaces.length})
              </legend>
              <div className="grid gap-2">
                {discoveredWorkspaces.map((workspace) => {
                  const isSelected = selectedWorkspaceId === workspace.id;
                  return (
                    <button
                      key={workspace.id}
                      type="button"
                      onClick={() => handleSelectWorkspace(workspace)}
                      aria-pressed={isSelected}
                      className={`flex w-full items-start gap-3 rounded-lg border p-3.5 text-left transition-colors focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500 ${
                        isSelected
                          ? 'border-blue-500 bg-blue-50/70 ring-1 ring-blue-500'
                          : 'border-slate-200 bg-white hover:border-slate-300 hover:bg-slate-50/60'
                      }`}
                    >
                      <Layers
                        className={`mt-0.5 h-4 w-4 shrink-0 ${
                          isSelected ? 'text-blue-600' : 'text-slate-500'
                        }`}
                        aria-hidden="true"
                      />
                      <div className="min-w-0 flex-1">
                        <div className="flex flex-wrap items-center gap-2">
                          <span className="font-medium text-slate-900">{workspace.displayName}</span>
                          <WorkspaceKindBadge kind={workspace.kind} />
                          <span className="inline-flex items-center rounded-md bg-slate-100 px-2 py-0.5 text-xs font-medium text-slate-700 ring-1 ring-inset ring-slate-500/20">
                            {workspace.manifestIds.length}{' '}
                            {workspace.manifestIds.length === 1 ? 'project' : 'projects'}
                          </span>
                        </div>
                        <p className="mt-1 truncate font-mono text-xs text-slate-600">
                          {workspace.rootFile}
                        </p>
                      </div>
                    </button>
                  );
                })}
              </div>
            </fieldset>
          )}

          {discoveredManifests.length > 0 && (
            <fieldset className="space-y-2 pt-1">
              <legend className="text-xs font-semibold uppercase tracking-wide text-slate-500">
                Discovered Projects ({discoveredManifests.length})
                {selectedManifestIds.length > 0 && (
                  <span className="ml-1.5 font-normal normal-case text-blue-700">
                    · {selectedManifestIds.length} selected
                  </span>
                )}
              </legend>
              {discoveredManifests.length > 1 && (
                <div className="flex items-center justify-end gap-2">
                  <button
                    type="button"
                    onClick={handleToggleSelectAll}
                    className="rounded-md border border-slate-300 bg-white px-2.5 py-1 text-xs font-medium text-slate-700 shadow-2xs transition-colors hover:bg-slate-50 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500"
                  >
                    {allManifestsSelected ? 'Clear Selection' : 'Scan All'}
                  </button>
                </div>
              )}
              <div className="grid gap-2">
                {discoveredManifests.map((manifest) => {
                  const isSelected = selectedManifestSet.has(manifest.id);
                  return (
                    <label
                      key={manifest.id}
                      className={`flex cursor-pointer items-start gap-3 rounded-lg border p-3.5 transition-colors ${
                        isSelected
                          ? 'border-blue-500 bg-blue-50/60 ring-1 ring-blue-500'
                          : 'border-slate-200 bg-white hover:border-slate-300 hover:bg-slate-50/60'
                      }`}
                    >
                      <input
                        type="checkbox"
                        name="discovered-manifest"
                        value={manifest.id}
                        checked={isSelected}
                        onChange={() => handleToggleManifest(manifest.id)}
                        className="mt-1 h-4 w-4 rounded border-slate-300 text-blue-600 accent-blue-600 focus:ring-blue-500"
                      />
                      <div className="min-w-0 flex-1">
                        <div className="flex flex-wrap items-center gap-2">
                          <Package className="h-4 w-4 shrink-0 text-slate-500" aria-hidden="true" />
                          <span className="font-medium text-slate-900">{manifest.displayName}</span>
                          <EcosystemBadge ecosystem={manifest.ecosystem} />
                          <span
                            className={`inline-flex items-center gap-1 rounded-md px-2 py-0.5 text-xs font-medium ring-1 ring-inset ${
                              manifest.hasLockfile
                                ? 'bg-emerald-50 text-emerald-700 ring-emerald-600/20'
                                : 'bg-amber-50 text-amber-800 ring-amber-600/20'
                            }`}
                          >
                            {manifest.hasLockfile ? (
                              <>
                                <CheckCircle2 className="h-3 w-3" aria-hidden="true" />
                                Lockfile
                              </>
                            ) : (
                              'No lockfile'
                            )}
                          </span>
                        </div>
                        <p className="mt-1 truncate font-mono text-xs text-slate-600">
                          {manifest.primaryFile}
                        </p>
                        {manifest.supportingFiles.length > 0 && (
                          <div className="mt-2 flex flex-wrap gap-1.5">
                            {manifest.supportingFiles.map((supporting) => (
                              <span
                                key={supporting}
                                className="rounded bg-slate-100 px-1.5 py-0.5 font-mono text-[11px] text-slate-600"
                              >
                                {supporting}
                              </span>
                            ))}
                          </div>
                        )}
                      </div>
                    </label>
                  );
                })}
              </div>
            </fieldset>
          )}
        </div>

        {/* Submit Error */}
        {submitError && (
          <div
            role="alert"
            className="mt-5 flex items-start gap-2.5 rounded-lg border border-rose-200 bg-rose-50 px-4 py-3 text-sm text-rose-800"
          >
            <AlertCircle className="mt-0.5 h-4 w-4 shrink-0 text-rose-600" aria-hidden="true" />
            <span>{submitError}</span>
          </div>
        )}

        {/* Primary CTA */}
        <div className="mt-6 flex items-center justify-end gap-3">
          <button
            type="submit"
            disabled={!canSubmit}
            className="inline-flex items-center justify-center gap-2 rounded-lg bg-blue-600 px-5 py-2.5 text-sm font-semibold text-white shadow-sm transition-colors hover:bg-blue-700 focus:outline-none focus-visible:ring-2 focus-visible:ring-blue-500 focus-visible:ring-offset-2 disabled:cursor-not-allowed disabled:bg-slate-300 disabled:text-slate-500"
          >
            {isSubmitting ? (
              <>
                <Loader2 className="h-4 w-4 animate-spin" aria-hidden="true" />
                Starting Analysis...
              </>
            ) : selectedWorkspace ? (
              `Analyze Workspace (${selectedWorkspace.manifestIds.length} ${selectedWorkspace.manifestIds.length === 1 ? 'Project' : 'Projects'})`
            ) : selectedManifestIds.length > 1 ? (
              `Analyze ${selectedManifestIds.length} Projects`
            ) : (
              'Analyze Dependencies'
            )}
          </button>
        </div>
      </div>
    </form>
  );
}
