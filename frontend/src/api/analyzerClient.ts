import type {
  AnalysisJobAccepted,
  AnalysisProgressEvent,
  AnalysisResponse,
  CreateQuickWinsBranchRequest,
  CreateQuickWinsBranchResponse,
  DirectoryPickResponse,
  GitRepoStatusResponse,
  PackageUpdatePreviewResponse,
  PackageUpdateRequest,
  PackageUpdateResponse,
  PackageUpdateRollbackRequest,
  PackageUpdateRollbackResponse,
  PostUpdateVerifyRequest,
  PostUpdateVerifyResponse,
  ReportExportRequest,
  RepoDiscoveryResponse,
} from '../types/analysis';

const API_BASE_URL = (import.meta.env.VITE_API_BASE_URL ?? '').replace(/\/+$/, '');

interface ProblemDetails {
  title?: string;
  detail?: string;
  status?: number;
}

export class ApiError extends Error {
  readonly status: number;
  readonly title?: string;
  readonly detail?: string;

  constructor(status: number, message: string, title?: string, detail?: string) {
    super(message);
    this.name = 'ApiError';
    this.status = status;
    this.title = title;
    this.detail = detail;
  }
}

function buildUrl(path: string): string {
  return `${API_BASE_URL}${path}`;
}

async function parseErrorResponse(response: Response): Promise<ApiError> {
  const fallback = `Request failed with status ${response.status}${response.statusText ? ` (${response.statusText})` : ''}.`;
  const contentType = response.headers.get('content-type') ?? '';

  if (contentType.includes('json')) {
    try {
      const problem = (await response.json()) as ProblemDetails;
      const title = typeof problem.title === 'string' && problem.title.trim() ? problem.title.trim() : undefined;
      const detail = typeof problem.detail === 'string' && problem.detail.trim() ? problem.detail.trim() : undefined;
      const message = detail ?? title ?? fallback;
      return new ApiError(response.status, message, title, detail);
    } catch {
      return new ApiError(response.status, fallback);
    }
  }

  try {
    const text = (await response.text()).trim();
    return new ApiError(response.status, text || fallback);
  } catch {
    return new ApiError(response.status, fallback);
  }
}

function parseContentDispositionFilename(
  headerValue: string | null,
  format: ReportExportRequest['format'],
): string {
  const extensionMap: Record<ReportExportRequest['format'], string> = {
    markdown: 'md',
    html: 'html',
    json: 'json',
  };
  const fallback = `dependency-risk-report.${extensionMap[format]}`;

  if (!headerValue) {
    return fallback;
  }

  const utf8Match = headerValue.match(/filename\*\s*=\s*(?:UTF-8''|utf-8'')([^;\r\n]+)/);
  if (utf8Match?.[1]) {
    try {
      const decoded = decodeURIComponent(utf8Match[1].trim().replace(/^["']|["']$/g, ''));
      const sanitized = decoded.split(/[\\/]/).pop()?.trim();
      if (sanitized) {
        return sanitized;
      }
    } catch {
      // Fall through to standard filename parameter parsing.
    }
  }

  const plainMatch = headerValue.match(/filename\s*=\s*(?:"([^"]+)"|'([^']+)'|([^;\r\n]+))/i);
  const rawFilename = plainMatch?.[1] ?? plainMatch?.[2] ?? plainMatch?.[3];
  const sanitized = rawFilename?.trim().split(/[\\/]/).pop()?.trim();
  return sanitized || fallback;
}

export async function discoverRepo(repoPath: string): Promise<RepoDiscoveryResponse> {
  const response = await fetch(buildUrl('/api/repo/discover'), {
    method: 'POST',
    headers: {
      'Content-Type': 'application/json',
      Accept: 'application/json',
    },
    body: JSON.stringify({ repoPath }),
  });

  if (!response.ok) {
    throw await parseErrorResponse(response);
  }

  return (await response.json()) as RepoDiscoveryResponse;
}

export async function pickRepoDirectory(initialPath?: string): Promise<DirectoryPickResponse> {
  const trimmedInitialPath = initialPath?.trim();
  const response = await fetch(buildUrl('/api/repo/pick-directory'), {
    method: 'POST',
    headers: {
      'Content-Type': 'application/json',
      Accept: 'application/json',
    },
    body: JSON.stringify(trimmedInitialPath ? { initialPath: trimmedInitialPath } : {}),
  });

  if (!response.ok) {
    throw await parseErrorResponse(response);
  }

  return (await response.json()) as DirectoryPickResponse;
}

export interface StartAnalysisUploadInput {
  files?: File[];
  repoPath?: string;
  manifestId?: string;
  manifestIds?: string[];
  workspaceId?: string;
  scanAll?: boolean;
}

export async function startAnalysisUpload(
  input: StartAnalysisUploadInput,
): Promise<AnalysisJobAccepted> {
  const formData = new FormData();

  if (input.files) {
    for (const file of input.files) {
      formData.append('files', file, file.name);
    }
  }

  const trimmedRepoPath = input.repoPath?.trim();
  if (trimmedRepoPath) {
    formData.append('repoPath', trimmedRepoPath);
  }

  const trimmedManifestId = input.manifestId?.trim();
  if (trimmedManifestId) {
    formData.append('manifestId', trimmedManifestId);
  }

  if (input.manifestIds && input.manifestIds.length > 0) {
    for (const id of input.manifestIds) {
      const trimmed = id.trim();
      if (trimmed) {
        formData.append('manifestIds', trimmed);
      }
    }
  }

  const trimmedWorkspaceId = input.workspaceId?.trim();
  if (trimmedWorkspaceId) {
    formData.append('workspaceId', trimmedWorkspaceId);
  }

  if (input.scanAll) {
    formData.append('scanAll', 'true');
  }

  const response = await fetch(buildUrl('/api/analyze/upload'), {
    method: 'POST',
    headers: {
      Accept: 'application/json',
    },
    body: formData,
  });

  if (!response.ok) {
    throw await parseErrorResponse(response);
  }

  return (await response.json()) as AnalysisJobAccepted;
}

export interface AnalysisEventHandlers {
  onProgress: (event: AnalysisProgressEvent) => void;
  onError?: (err: Event) => void;
}

export function subscribeAnalysisEvents(
  analysisId: string,
  handlers: AnalysisEventHandlers,
): () => void {
  const url = buildUrl(`/api/analysis/${encodeURIComponent(analysisId)}/events`);
  const source = new EventSource(url);
  let closed = false;

  const close = () => {
    if (!closed) {
      closed = true;
      source.close();
    }
  };

  const handleProgress = (rawEvent: Event) => {
    if (closed) {
      return;
    }

    const messageEvent = rawEvent as MessageEvent<string>;
    try {
      const parsed = JSON.parse(messageEvent.data) as AnalysisProgressEvent;
      handlers.onProgress(parsed);

      if (parsed.stage === 'completed' || parsed.stage === 'failed') {
        close();
      }
    } catch {
      handlers.onError?.(rawEvent);
    }
  };

  const handleError = (err: Event) => {
    if (closed) {
      return;
    }
    handlers.onError?.(err);
  };

  source.addEventListener('progress', handleProgress);
  source.addEventListener('error', handleError);

  return close;
}

export async function getAnalysis(analysisId: string): Promise<AnalysisResponse> {
  const response = await fetch(buildUrl(`/api/analysis/${encodeURIComponent(analysisId)}`), {
    method: 'GET',
    headers: {
      Accept: 'application/json',
    },
  });

  if (!response.ok) {
    throw await parseErrorResponse(response);
  }

  return (await response.json()) as AnalysisResponse;
}

export async function updateAnalysisPackages(
  analysisId: string,
  request: PackageUpdateRequest,
): Promise<PackageUpdateResponse> {
  const response = await fetch(
    buildUrl(`/api/analysis/${encodeURIComponent(analysisId)}/update`),
    {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        Accept: 'application/json',
      },
      body: JSON.stringify(request),
    },
  );

  if (!response.ok) {
    throw await parseErrorResponse(response);
  }

  return (await response.json()) as PackageUpdateResponse;
}

export async function previewPackageUpdates(
  analysisId: string,
  request: PackageUpdateRequest,
): Promise<PackageUpdatePreviewResponse> {
  const response = await fetch(
    buildUrl(`/api/analysis/${encodeURIComponent(analysisId)}/update/preview`),
    {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        Accept: 'application/json',
      },
      body: JSON.stringify(request),
    },
  );

  if (!response.ok) {
    throw await parseErrorResponse(response);
  }

  return (await response.json()) as PackageUpdatePreviewResponse;
}

export async function verifyPackageUpdates(
  analysisId: string,
  request: PostUpdateVerifyRequest,
): Promise<PostUpdateVerifyResponse> {
  const response = await fetch(
    buildUrl(`/api/analysis/${encodeURIComponent(analysisId)}/update/verify`),
    {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        Accept: 'application/json',
      },
      body: JSON.stringify(request),
    },
  );

  if (!response.ok) {
    throw await parseErrorResponse(response);
  }

  return (await response.json()) as PostUpdateVerifyResponse;
}

export async function rollbackPackageUpdates(
  analysisId: string,
  request: PackageUpdateRollbackRequest,
): Promise<PackageUpdateRollbackResponse> {
  const response = await fetch(
    buildUrl(`/api/analysis/${encodeURIComponent(analysisId)}/update/rollback`),
    {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        Accept: 'application/json',
      },
      body: JSON.stringify(request),
    },
  );

  if (!response.ok) {
    throw await parseErrorResponse(response);
  }

  return (await response.json()) as PackageUpdateRollbackResponse;
}

export async function getGitRepoStatus(
  analysisId: string,
): Promise<GitRepoStatusResponse> {
  const response = await fetch(
    buildUrl(`/api/analysis/${encodeURIComponent(analysisId)}/git/status`),
    {
      method: 'GET',
      headers: {
        Accept: 'application/json',
      },
    },
  );

  if (!response.ok) {
    throw await parseErrorResponse(response);
  }

  return (await response.json()) as GitRepoStatusResponse;
}

export async function createQuickWinsBranch(
  analysisId: string,
  request: CreateQuickWinsBranchRequest,
): Promise<CreateQuickWinsBranchResponse> {
  const response = await fetch(
    buildUrl(`/api/analysis/${encodeURIComponent(analysisId)}/git/quick-wins-branch`),
    {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        Accept: 'application/json',
      },
      body: JSON.stringify(request),
    },
  );

  if (!response.ok) {
    throw await parseErrorResponse(response);
  }

  return (await response.json()) as CreateQuickWinsBranchResponse;
}

export async function exportReport(
  request: ReportExportRequest,
): Promise<{ blob: Blob; filename: string }> {
  const response = await fetch(buildUrl('/api/reports/export'), {
    method: 'POST',
    headers: {
      'Content-Type': 'application/json',
    },
    body: JSON.stringify(request),
  });

  if (!response.ok) {
    throw await parseErrorResponse(response);
  }

  const blob = await response.blob();
  const filename = parseContentDispositionFilename(
    response.headers.get('content-disposition'),
    request.format,
  );

  return { blob, filename };
}
