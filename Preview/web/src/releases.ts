import type { Snapshot, UpdateChannel, ZapretRelease } from './model';

function parseVersion(version: string) {
  const parts = /^v?(\d+)\.(\d+)\.(\d+)(?:-([\w.-]+))?(?:\+[\w.-]+)?$/i.exec(version);
  if (!parts) return null;
  return {
    core: parts.slice(1, 4).map(Number),
    pre: parts[4]?.replace(/^(alpha|beta|rc)(\d+)(?=\.|$)/i, '$1.$2').split('.') ?? [],
  };
}

export function compareVersions(first: string, second: string): number | undefined {
  const a = parseVersion(first);
  const b = parseVersion(second);
  if (!a || !b) return undefined;
  for (let i = 0; i < a.core.length; i++) {
    if (a.core[i] !== b.core[i]) return a.core[i] - b.core[i];
  }
  if (!a.pre.length || !b.pre.length) return Number(!a.pre.length) - Number(!b.pre.length);
  for (let i = 0; i < Math.min(a.pre.length, b.pre.length); i++) {
    const [left, right] = [a.pre[i], b.pre[i]];
    if (left === right) continue;
    const numericLeft = /^\d+$/.test(left);
    const numericRight = /^\d+$/.test(right);
    if (numericLeft && numericRight) {
      if (Number(left) !== Number(right)) return Number(left) - Number(right);
    } else if (numericLeft !== numericRight) return numericLeft ? -1 : 1;
    else return left < right ? -1 : 1;
  }
  return a.pre.length - b.pre.length;
}

export function isNewer(candidate: string, installed: string) {
  return (compareVersions(candidate, installed) ?? 0) > 0;
}

export function releaseOrder(release: ZapretRelease, installed: string) {
  return release.installedOrder === undefined ? compareVersions(release.version, installed) : release.installedOrder;
}

export function latestCompatible(releases: ZapretRelease[], channel: UpdateChannel) {
  return releases.filter(release => release.archive && release.compatibility.supported &&
    (channel === 'preview' || !release.prerelease))
    .sort((a, b) => compareVersions(b.version, a.version) ?? 0)[0] ?? null;
}

export function availableUpdates({ components }: Snapshot) {
  const { zapret } = components;
  const result = [];
  const zapretHasUpdate = zapret.updateAvailable !== undefined
    ? zapret.updateAvailable
    : !!(zapret.installation && zapret.available?.compatibility.supported &&
        (releaseOrder(zapret.available, zapret.installation.version) ?? 0) > 0);
  if (zapretHasUpdate && zapret.available) {
    result.push({ id: 'zapret' as const, version: zapret.available.version });
  }
  for (const id of ['telegram', 'manager'] as const) {
    const component = components[id];
    const hasUpdate = component.updateAvailable !== undefined
      ? component.updateAvailable
      : !!(component.installed && isNewer(component.available, component.installed));
    if (hasUpdate && component.available) {
      result.push({ id, version: component.available });
    }
  }
  return result;
}
