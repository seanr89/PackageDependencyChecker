import type {
  PackageAnalysisResult,
  ParentResolutionLikelihood,
  ParentUpgradeRecommendation,
  RiskLevel,
} from '../types/analysis';

export interface ManualUpgradeCommand {
  command: string;
  note?: string;
  strategy?: 'parent-upgrade' | 'override';
  recommendedParentName?: string;
  recommendedParentVersion?: string;
  overrideSnippet?: string;
  overrideCommand?: string;
  overrideNote?: string;
}

const SAFE_SHELL_ARG_PATTERN = /^[a-zA-Z0-9._/@:+-]+$/;
const DOTNET_PROJECT_FILE_PATTERN = /\.(?:cs|fs|vb)proj$/i;

const LIKELIHOOD_RANK: Record<ParentResolutionLikelihood, number> = {
  eliminates: 0,
  'bumps-version': 1,
  unknown: 2,
  unlikely: 3,
};

const RISK_RANK: Record<RiskLevel, number> = {
  Low: 0,
  Medium: 1,
  High: 2,
  Critical: 3,
};

function quoteShellArg(value: string): string {
  if (SAFE_SHELL_ARG_PATTERN.test(value)) {
    return value;
  }
  return `"${value.replace(/(["\\$`])/g, '\\$1')}"`;
}

function getParentTargetVersion(rec: ParentUpgradeRecommendation): string {
  return rec.parentLatestCompatibleVersion || rec.parentLatestVersion;
}

function findActionableParentRecommendation(
  pkg: PackageAnalysisResult,
): ParentUpgradeRecommendation | null {
  const recs = pkg.parentRecommendations;
  if (!recs || recs.length === 0) {
    return null;
  }

  const actionable = recs.filter((rec) => {
    const target = getParentTargetVersion(rec);
    return (
      rec.parentSemVerJump !== 'None' &&
      rec.resolutionLikelihood !== 'unlikely' &&
      Boolean(target) &&
      rec.parentCurrentVersion !== target
    );
  });

  if (actionable.length === 0) {
    return null;
  }

  actionable.sort((a, b) => {
    const lCmp = LIKELIHOOD_RANK[a.resolutionLikelihood] - LIKELIHOOD_RANK[b.resolutionLikelihood];
    if (lCmp !== 0) return lCmp;
    const rCmp = RISK_RANK[a.parentRiskLevel] - RISK_RANK[b.parentRiskLevel];
    if (rCmp !== 0) return rCmp;
    return a.parentName.localeCompare(b.parentName, undefined, { sensitivity: 'base' });
  });

  return actionable[0];
}

function buildNpmOverrideSnippet(name: string, targetVersion: string): string {
  return `"overrides": { "${name}": "${targetVersion}" }`;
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
      const overrideSnippet = buildNpmOverrideSnippet(pkg.name, targetVersion);
      const bestParent = findActionableParentRecommendation(pkg);
      if (bestParent) {
        const parentTarget = getParentTargetVersion(bestParent);
        const parentSaveFlag =
          bestParent.parentScope === 'dev' || bestParent.parentScope === 'test' ? ' --save-dev' : '';
        const totalParents = pkg.parentRecommendations?.length ?? 1;
        const multiParentSuffix =
          totalParents > 1
            ? ` ${totalParents - 1} other direct ${totalParents - 1 === 1 ? 'parent also pulls' : 'parents also pull'} in this package.`
            : '';

        return {
          command: `npm install${parentSaveFlag} ${quoteShellArg(`${bestParent.parentName}@${parentTarget}`)}`,
          strategy: 'parent-upgrade',
          recommendedParentName: bestParent.parentName,
          recommendedParentVersion: parentTarget,
          note: `Transitive dependency — upgrading direct parent ${bestParent.parentName} to ${parentTarget} is preferred over adding overrides.${multiParentSuffix}`,
          overrideSnippet,
          overrideNote: 'Alternative: pin this version directly in package.json overrides if the parent upgrade is blocked.',
        };
      }

      const allUnlikely =
        Boolean(pkg.parentRecommendations && pkg.parentRecommendations.length > 0) &&
        pkg.parentRecommendations!.every(
          (rec) => rec.parentSemVerJump === 'None' || rec.resolutionLikelihood === 'unlikely',
        );

      return {
        command: `npm install ${packageSpec}`,
        strategy: 'override',
        note: allUnlikely
          ? 'Transitive dependency — no direct parent upgrade is likely to resolve this version; pin via package.json overrides.'
          : 'Transitive dependency — consider updating the parent package or pinning via package.json overrides.',
        overrideSnippet,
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

    const directOverrideCommand = `dotnet add ${projectArg}package ${quoteShellArg(pkg.name)} --version ${quoteShellArg(targetVersion)}`;
    if (!pkg.isDirect) {
      const bestParent = findActionableParentRecommendation(pkg);
      if (bestParent) {
        const parentTarget = getParentTargetVersion(bestParent);
        const totalParents = pkg.parentRecommendations?.length ?? 1;
        const multiParentSuffix =
          totalParents > 1
            ? ` ${totalParents - 1} other direct ${totalParents - 1 === 1 ? 'parent also pulls' : 'parents also pull'} in this package.`
            : '';

        return {
          command: `dotnet add ${projectArg}package ${quoteShellArg(bestParent.parentName)} --version ${quoteShellArg(parentTarget)}`,
          strategy: 'parent-upgrade',
          recommendedParentName: bestParent.parentName,
          recommendedParentVersion: parentTarget,
          note: `Transitive dependency — upgrading direct parent ${bestParent.parentName} to ${parentTarget} is preferred over adding a direct PackageReference.${multiParentSuffix}`,
          overrideCommand: directOverrideCommand,
          overrideNote: 'Alternative: pin this transitive version by adding a direct PackageReference.',
        };
      }

      const allUnlikely =
        Boolean(pkg.parentRecommendations && pkg.parentRecommendations.length > 0) &&
        pkg.parentRecommendations!.every(
          (rec) => rec.parentSemVerJump === 'None' || rec.resolutionLikelihood === 'unlikely',
        );

      return {
        command: directOverrideCommand,
        strategy: 'override',
        note: allUnlikely
          ? 'Transitive dependency — no direct parent upgrade is likely to resolve this version; running this adds a direct package reference to pin the transitive version.'
          : 'Transitive dependency — running this adds a direct package reference to override the transitive version.',
      };
    }

    return { command: directOverrideCommand };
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
