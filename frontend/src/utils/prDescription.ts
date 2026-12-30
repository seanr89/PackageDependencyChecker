import type {
  AnalysisResponse,
  Ecosystem,
  PackageAnalysisResult,
} from '../types/analysis';

export interface GeneratedPrDescription {
  title: string;
  body: string;
}

function formatEpssPercent(score?: number | null): string | null {
  if (score === null || score === undefined || Number.isNaN(score)) {
    return null;
  }
  if (score > 0 && score < 0.001) {
    return '<0.1%';
  }
  return `${(score * 100).toFixed(1)}%`;
}

function formatEcosystemLabel(ecosystem: Ecosystem): string {
  switch (ecosystem) {
    case 'npm':
      return 'npm';
    case 'nuget':
      return 'NuGet';
    case 'docker':
      return 'Docker';
    default:
      return ecosystem;
  }
}

function escapeText(value?: string | null): string {
  if (!value) {
    return '';
  }
  return value
    .replace(/\r\n/g, ' ')
    .replace(/[\r\n]/g, ' ')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/\|/g, '\\|')
    .trim();
}

function escapeCode(value?: string | null): string {
  if (!value) {
    return '';
  }
  return value
    .replace(/\r\n/g, ' ')
    .replace(/[\r\n]/g, ' ')
    .replace(/`/g, "'")
    .trim();
}

function escapeTableCell(value?: string | null): string {
  return escapeCode(value)
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/\|/g, '\\|');
}

function getSafeHttpUrl(url?: string | null): string | null {
  if (!url) {
    return null;
  }
  try {
    const parsed = new URL(url.trim());
    if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:') {
      return null;
    }
    if (!parsed.hostname) {
      return null;
    }
    return parsed.href.replace(/\(/g, '%28').replace(/\)/g, '%29');
  } catch {
    return null;
  }
}

export function generatePrDescription(
  analysis: Pick<AnalysisResponse, 'projectName' | 'ecosystem' | 'targetRuntime'>,
  selectedPackages: PackageAnalysisResult[],
  options?: { isQuickWins?: boolean },
): GeneratedPrDescription {
  const isQuickWins = Boolean(options?.isQuickWins);
  const count = selectedPackages.length;
  const ecosystemLabel = formatEcosystemLabel(analysis.ecosystem);

  const title = isQuickWins
    ? `chore(deps): apply ${count} security Quick Win ${count === 1 ? 'upgrade' : 'upgrades'}`
    : `chore(deps): upgrade ${count} ${ecosystemLabel} ${count === 1 ? 'package' : 'packages'}`;

  const lines: string[] = [];
  lines.push(`## ${isQuickWins ? 'Security Quick Win Upgrades' : 'Dependency Upgrades'}`);
  lines.push('');
  lines.push(`- **Project:** \`${escapeCode(analysis.projectName)}\``);
  lines.push(`- **Ecosystem:** ${ecosystemLabel}`);
  if (analysis.targetRuntime?.trim()) {
    lines.push(`- **Target Runtime:** \`${escapeCode(analysis.targetRuntime)}\``);
  }
  lines.push('');

  // Summary table
  lines.push('## Summary');
  lines.push('');
  lines.push('| Package | Current | Target | SemVer Jump | Risk Level |');
  lines.push('| :--- | :--- | :--- | :--- | :--- |');
  for (const pkg of selectedPackages) {
    const target = pkg.latestCompatibleVersion ?? pkg.latestVersion;
    lines.push(
      `| \`${escapeTableCell(pkg.name)}\` | \`${escapeTableCell(pkg.currentVersion)}\` | \`${escapeTableCell(target)}\` | ${pkg.semVerJump} | ${pkg.riskLevel} (${pkg.riskScore}) |`,
    );
  }
  lines.push('');

  // Security advisories resolved
  const advisories = selectedPackages.flatMap((pkg) =>
    pkg.securityAdvisories.map((advisory) => ({ pkg, advisory })),
  );
  if (advisories.length > 0) {
    lines.push('## Security Advisories Resolved');
    lines.push('');
    for (const { pkg, advisory } of advisories) {
      const safeRef = getSafeHttpUrl(advisory.referenceUrl);
      const idLabel = safeRef
        ? `[${escapeText(advisory.id)}](${safeRef})`
        : `\`${escapeCode(advisory.id)}\``;
      const fixedText = advisory.fixedInVersion?.trim()
        ? ` (fixed in \`${escapeCode(advisory.fixedInVersion)}\`)`
        : '';
      const kevText = advisory.isKnownExploited === true ? ' **[CISA KEV]**' : '';
      const epssFormatted = formatEpssPercent(advisory.epssScore);
      const epssText = epssFormatted ? ` · EPSS ${epssFormatted}` : '';
      const usageFileCount = new Set(pkg.usageLocations.map((loc) => loc.filePath)).size;
      const usageText =
        usageFileCount > 0
          ? ` · Imported in repo (${usageFileCount} ${usageFileCount === 1 ? 'file' : 'files'})`
          : '';
      lines.push(
        `- **\`${escapeCode(pkg.name)}\`** — **${advisory.severity}** ${idLabel}${kevText}${epssText}${usageText}: ${escapeText(advisory.summary)}${fixedText}`,
      );
    }
    lines.push('');
  }

  // Breaking changes
  const breakingChanges = selectedPackages.flatMap((pkg) =>
    pkg.breakingChanges.map((change) => ({ pkg, change })),
  );
  if (breakingChanges.length > 0) {
    lines.push('## Breaking Changes');
    lines.push('');
    for (const { pkg, change } of breakingChanges) {
      const safeSource = getSafeHttpUrl(change.sourceUrl);
      const titleLabel = safeSource
        ? `[${escapeText(change.title)}](${safeSource})`
        : `**${escapeText(change.title)}**`;
      lines.push(
        `- **\`${escapeCode(pkg.name)}\`** (\`${escapeCode(change.version)}\`) — ${titleLabel}: ${escapeText(change.description)}`,
      );
      if (change.matchedSymbols.length > 0) {
        const symbols = change.matchedSymbols
          .map((symbol) => `\`${escapeCode(symbol)}\``)
          .join(', ');
        lines.push(`  - Matched symbols: ${symbols}`);
      }
    }
    lines.push('');
  }

  // Package health notes
  const healthPackages = selectedPackages.filter(
    (pkg) =>
      pkg.health &&
      (pkg.health.isDeprecated ||
        pkg.health.isArchived === true ||
        pkg.health.isStale),
  );
  if (healthPackages.length > 0) {
    lines.push('## Package Health Notes');
    lines.push('');
    for (const pkg of healthPackages) {
      const health = pkg.health!;
      const flags: string[] = [];
      if (health.isDeprecated) {
        flags.push('Deprecated');
      }
      if (health.isArchived === true) {
        flags.push('Archived on GitHub');
      }
      if (health.isStale) {
        flags.push('Stale');
      }
      let detail = '';
      if (health.isDeprecated) {
        const msg = health.deprecationMessage?.trim()
          ? escapeText(health.deprecationMessage)
          : 'This package has been deprecated.';
        detail = ` — ${msg}`;
        if (health.alternatePackage?.trim()) {
          detail += ` (Suggested replacement: \`${escapeCode(health.alternatePackage)}\`)`;
        }
      }
      lines.push(`- **\`${escapeCode(pkg.name)}\`**: ${flags.join(', ')}${detail}`);
    }
    lines.push('');
  }

  // Verification checklist
  lines.push('## Verification Checklist');
  lines.push('');
  if (analysis.ecosystem === 'npm') {
    lines.push('- [ ] Run `npm install` and verify lockfile updates cleanly');
  } else if (analysis.ecosystem === 'nuget') {
    lines.push('- [ ] Run `dotnet restore` and confirm no target framework conflicts');
  } else if (analysis.ecosystem === 'docker') {
    lines.push('- [ ] Run `docker build` and verify updated base image layers');
  } else {
    lines.push('- [ ] Refresh lockfile / restore dependencies');
  }
  lines.push('- [ ] Run build and automated test suite');
  lines.push('- [ ] Review upstream release notes for any behavioral changes');
  lines.push('- [ ] Smoke-test affected runtime flows before merging');
  lines.push('');
  lines.push('_Generated by DepCheck._');

  return {
    title,
    body: `${lines.join('\n')}\n`,
  };
}
