import type { PackageAnalysisResult } from '../types/analysis';

export interface ManualUpgradeCommand {
  command: string;
  note?: string;
}

const SAFE_SHELL_ARG_PATTERN = /^[a-zA-Z0-9._/@:+-]+$/;
const DOTNET_PROJECT_FILE_PATTERN = /\.(?:cs|fs|vb)proj$/i;

function quoteShellArg(value: string): string {
  if (SAFE_SHELL_ARG_PATTERN.test(value)) {
    return value;
  }
  return `"${value.replace(/(["\\$`])/g, '\\$1')}"`;
}

export function getManualUpgradeCommand(
  pkg: PackageAnalysisResult,
  primaryManifestFile?: string,
): ManualUpgradeCommand | null {
  const targetVersion = pkg.latestCompatibleVersion ?? pkg.latestVersion;
  if (pkg.semVerJump === 'None' || !targetVersion || pkg.currentVersion === targetVersion) {
    return null;
  }

  if (pkg.ecosystem === 'npm') {
    const packageSpec = quoteShellArg(`${pkg.name}@${targetVersion}`);
    if (!pkg.isDirect) {
      return {
        command: `npm install ${packageSpec}`,
        note: 'Transitive dependency — consider updating the parent package or pinning via package.json overrides.',
      };
    }

    const saveFlag = pkg.scope === 'dev' || pkg.scope === 'test' ? ' --save-dev' : '';
    return {
      command: `npm install${saveFlag} ${packageSpec}`,
    };
  }

  if (pkg.ecosystem === 'nuget') {
    const trimmedManifest = primaryManifestFile?.trim();
    const projectArg =
      trimmedManifest && DOTNET_PROJECT_FILE_PATTERN.test(trimmedManifest)
        ? `${quoteShellArg(trimmedManifest)} `
        : '';

    const command = `dotnet add ${projectArg}package ${quoteShellArg(pkg.name)} --version ${quoteShellArg(targetVersion)}`;
    if (!pkg.isDirect) {
      return {
        command,
        note: 'Transitive dependency — running this adds a direct package reference to override the transitive version.',
      };
    }

    return { command };
  }

  if (pkg.ecosystem === 'docker') {
    if (!pkg.isDirect) {
      return null;
    }

    const imageRef = `${pkg.name}:${targetVersion}`;
    return {
      command: `docker pull ${quoteShellArg(imageRef)}`,
      note: `Also update the FROM ${imageRef} instruction in your Dockerfile.`,
    };
  }

  return null;
}
