import { demoCatalog } from './demo-releases';
import type { Snapshot, UpdateChannel, ZapretComponent } from './model';
import { latestCompatible } from './releases';

const key = 'zapret-preview.release-preferences.v1';
type Preferences = {
  suppressed: Snapshot['suppressedZapretReleases'];
  channel: UpdateChannel;
  build?: Pick<ZapretComponent, 'installation' | 'backup' | 'path'>;
};

function read(): Partial<Preferences> {
  try { return JSON.parse(localStorage.getItem(key) ?? '{}') ?? {}; }
  catch { return {}; }
}

export function restoreReleasePreferences(state: Snapshot): Snapshot {
  const { build, channel, suppressed } = read();
  const selectedChannel = channel === 'preview' ? channel : 'stable';
  return {
    ...state,
    general: { ...state.general, channel: selectedChannel },
    suppressedZapretReleases: suppressed ?? {},
    components: { ...state.components, zapret: {
      ...state.components.zapret, ...build, available: latestCompatible(demoCatalog('default'), selectedChannel),
    } },
    ...(build ? { activeProfile: build.installation?.profiles[0]?.id ?? '', zapret: 'stopped' as const, runs: {}, activity: [], logs: [] } : {}),
  };
}

export function persistReleasePreferences(state: Snapshot, saveBuild = false) {
  const { installation, backup, path } = state.components.zapret;
  const preferences: Preferences = {
    build: saveBuild ? { installation, backup, path } : read().build,
    channel: state.general.channel, suppressed: state.suppressedZapretReleases,
  };
  try { localStorage.setItem(key, JSON.stringify(preferences)); }
  catch { /* The in-memory preview still works when storage is unavailable. */ }
}
