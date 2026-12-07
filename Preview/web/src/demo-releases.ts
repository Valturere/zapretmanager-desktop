import type { CatalogMode, ConfigProfile, ZapretEngine, ZapretInstallation, ZapretRelease } from './model';
import { compareVersions } from './releases';

const originalNames = [
  'general', 'general (ALT)', 'general (ALT 2)', 'general (ALT 3)', 'general (ALT 4)', 'general (ALT 5)',
  'general (ALT 6)', 'general (ALT 7)', 'general (ALT 8)', 'general (ALT 9)',
  'general (FAKE TLS AUTO)', 'general (FAKE TLS AUTO ALT 2)', 'general (SIMPLE FAKE)',
  'general (SIMPLE FAKE ALT 2)', 'general (Расширенный профиль для нестабильных соединений и мобильных провайдеров)',
];
const luaNames = [
  'general', 'winws2 · Базовый', 'winws2 · YouTube WS', 'winws2 · GameFilter', 'winws2 · Совместимость с Lua',
  'winws2 · Расширенный', 'winws2 · Discord UDP', 'winws2 · Альтернативный',
];
const classic: ZapretEngine = { generation: 1, executable: 'winws.exe', lua: false,
  capabilities: { youtubeWs: false, advancedGameFilter: false } };
const modern: ZapretEngine = { generation: 2, executable: 'winws2.exe', lua: true,
  capabilities: { youtubeWs: true, advancedGameFilter: true } };

function release(version: string, publishedAt: string, engine: ZapretEngine, {
  prerelease = false, missingZip = false, unsupported,
}: { prerelease?: boolean; missingZip?: boolean; unsupported?: string } = {}): ZapretRelease {
  return {
    tag: version, version, publishedAt, engine, prerelease,
    archive: missingZip ? null : { name: `zapret-discord-youtube-${version}.zip` },
    compatibility: unsupported ? { supported: false, reason: unsupported } : { supported: true },
  };
}

export const initialRelease = release('1.10.4', '2026-11-19', classic);
const releases = [
  release('2.1.0-beta.1', '2026-12-06', modern, { prerelease: true }),
  release('2.0.0', '2026-12-01', modern),
  release('2.0.0-rc3', '2026-11-29', modern, { prerelease: true }),
  release('2.0.0-rc2', '2026-11-26', modern, { prerelease: true }),
  release('2.0.0-rc', '2026-11-23', modern, { prerelease: true }),
  initialRelease,
  release('1.10.3', '2026-11-13', classic),
  release('1.10.2', '2026-11-02', classic),
  release('1.10.1', '2026-10-19', classic, { missingZip: true }),
  release('1.10.0', '2026-10-08', classic, { unsupported: 'Структура этого архива не поддерживается.' }),
  release('1.9.9', '2026-09-24', classic),
  release('1.9.8', '2026-09-12', classic),
  release('1.9.7', '2026-08-29', classic),
  release('1.9.6', '2026-08-19', classic, { missingZip: true }),
];
const nextRelease = release('2.0.1', '2026-12-07', modern);
export const defaultZapretPath = 'C:\\Demo\\Zapret\\Flowseal';
export const connectedBuilds = [
  { path: defaultZapretPath, release: initialRelease },
  { path: 'C:\\Demo\\Zapret\\Flowseal-Lua', release: releases[1] },
];

export function demoCatalog(mode: CatalogMode) {
  if (mode === 'empty') return [];
  const entries = mode === 'new-release' ? [...releases, nextRelease] : releases;
  return [...entries].sort((a, b) => compareVersions(b.version, a.version) ?? 0);
}

export function demoInstallation(releaseInfo: ZapretRelease, path: string, identity: string): ZapretInstallation {
  const engine = releaseInfo.engine;
  if (!engine) throw new Error('В демо-релизе отсутствует ядро.');
  const names = engine.lua ? luaNames : originalNames;
  const profiles: ConfigProfile[] = names.map((name, index) => ({
    id: String(index + 1), name, format: engine.lua ? 'Lua' : 'BAT',
    file: engine.lua ? `profile-${index + 1}.lua` : name + '.bat',
  }));
  return { identity, version: releaseInfo.version, path, engine, profiles };
}
