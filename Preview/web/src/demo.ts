import type { ComponentId, DiagnosticCheck, ListId, NetworkSettings, Scenario, Snapshot, TelegramSettings } from './model';
import { launchFailure, seededRun } from './demo-probe';
import { defaultZapretPath, demoCatalog, demoInstallation, initialRelease } from './demo-releases';
import { latestCompatible } from './releases';
import { launchMessages } from './probe';

export const componentNames: Record<ComponentId, string> = {
  zapret: 'Zapret', telegram: 'TG WS Proxy', manager: 'ZapretManager',
};

export const listNames: Record<ListId, string> = {
  targets: 'Домены для проверки', include: 'Включённые домены', exclude: 'Исключённые домены',
  subnets: 'Пользовательские IP-исключения', ipset: 'Список IPSet', hosts: 'Файл hosts',
};

export const targetPresets = {
  youtube: ['www.youtube.com', 'i.ytimg.com', 'www.youtube-nocookie.com'],
  discord: ['discord.com', 'cdn.discordapp.com', 'gateway.discord.gg'],
  cloudflare: ['www.cloudflare.com', '1.1.1.1'],
};

export const defaultTargets = Object.values(targetPresets).flat();
export const defaultPorts = '27000–27200, 3074';
export const defaultIpSet = '# Демонстрационный IPSet\n192.0.2.0/24\n198.51.100.0/24';

export const telegramDefaults: TelegramSettings = {
  host: '127.0.0.1', port: '1080', secret: '00112233445566778899aabbccddeeff',
  datacenters: '1 → 192.0.2.10\n2 → 198.51.100.20\n4 → 203.0.113.40',
  autostart: false, cloudflare: true, domains: '', worker: '', http2: true, noSecure: false,
  verbose: false, buffer: '256', pool: '4', logSize: '10', forceTestDc: false, checkUpdates: true,
};

export const networkDefaults: NetworkSettings = {
  dns: 'system', primary: '', secondary: '', doh: false, dohUrl: '',
  ipset: 'loaded', autoIpSet: true, game: 'off', tcpPorts: defaultPorts, udpPorts: defaultPorts,
  youtube: 'off', discordFake: 'discord-default.bin', gameFake: 'game-default.bin',
};

export const checks: DiagnosticCheck[] = [
  { name: 'Secure DNS в браузере', tone: 'warn', detail: 'Браузер может использовать собственный DNS-профиль.', action: 'Сверьте DNS браузера с настройками Windows.' },
  { name: 'Сторонние VPN и прокси', tone: 'warn', detail: 'Обнаружен неактивный виртуальный адаптер.', action: 'Сравните результаты с выключенным VPN.' },
  { name: 'Служба BFE', tone: 'ok', detail: 'Base Filtering Engine запущена.' },
  { name: 'Драйвер WinDivert', tone: 'ok', detail: 'Демонстрационная проверка завершилась успешно.' },
  { name: 'Конфликтующие службы', tone: 'ok', detail: 'Конфликты не обнаружены.' },
  { name: 'Антивирусные конфликты', tone: 'ok', detail: 'В демонстрационном журнале событий нет блокировок.' },
  { name: 'DNS Windows', tone: 'ok', detail: 'Системный профиль отвечает.' },
  { name: 'Кириллица в пути', tone: 'ok', detail: 'Путь установки содержит только латиницу.' },
  { name: 'OneDrive', tone: 'ok', detail: 'Папка компонентов вне синхронизируемого каталога.' },
  { name: 'TCP timestamps', tone: 'ok', detail: 'Используется значение по умолчанию.' },
  { name: 'Доступ к папке компонентов', tone: 'ok', detail: 'Демонстрационная папка доступна.' },
];

export function launchProblem(state: Snapshot): DiagnosticCheck {
  const executable = state.components.zapret.installation?.engine.executable ?? 'Zapret';
  return {
    name: `Запуск ${executable}`, tone: 'error', detail: launchMessages[launchFailure(state.activeProfile) ?? 'exited'],
    action: 'Возможен конфликт служб или блокировка антивирусом. Проверьте журнал защиты, карантин и целостность файлов.',
  };
}

export function makeScenario(scenario: Scenario): Snapshot {
  const first = scenario === 'first';
  const issue = scenario === 'error';
  const running = scenario === 'running' || scenario === 'service' || scenario === 'update';
  const update = scenario === 'update';
  const installation = first ? null : demoInstallation(initialRelease, defaultZapretPath, 'demo-initial');
  const snapshot: Snapshot = {
    scenario, zapret: issue ? 'error' : scenario === 'service' ? 'service' : running ? 'running' : 'stopped',
    service: scenario === 'service', telegramRunning: running, activeProfile: first ? '' : '3', hidden: [],
    catalogMode: 'default', suppressedZapretReleases: {},
    components: {
      zapret: { installation, backup: null, available: latestCompatible(demoCatalog('default'), 'stable'), path: defaultZapretPath },
      telegram: { installed: first ? null : update ? '1.11.1' : '1.12.0', available: '1.12.0', previous: null, path: 'C:\\Demo\\Zapret\\TgWsProxy_data' },
      manager: { installed: update ? '1.1.0' : '2.0.0', available: '2.0.0', previous: null, path: 'C:\\Demo\\Tools\\ZapretManager\\Portable\\Versions\\Current\\ZapretManager' },
    },
    telegram: { ...telegramDefaults },
    network: { ...networkDefaults, ...(issue ? { game: 'all', tcpPorts: '70000' } : {}) },
    general: { theme: 'dark', startup: false, closeToTray: true, minimizeToTray: false, updates: true, interval: '2h', channel: 'stable' },
    lists: {
      targets: defaultTargets.join('\n'), include: 'media.example.test\nchat.example.test',
      exclude: 'local.example.test', subnets: '203.0.113.16/28', ipset: defaultIpSet,
      hosts: '# Демонстрационный файл hosts\n127.0.0.1 localhost\n::1 localhost',
    },
    runs: installation ? { connectivity: seededRun(installation, defaultTargets) } : {},
    diagnostic: { busy: false, done: first ? 0 : checks.length + Number(issue), checks: first ? [] : checks },
    activity: first ? [] : [
      { text: issue ? 'Не удалось запустить winws' : running ? 'Запущен профиль general (ALT 2)' : 'Zapret остановлен', time: '10:42', tone: issue ? 'error' : running ? 'ok' : 'muted' },
      { text: 'Проверены обновления компонентов', time: '10:38', tone: 'muted' },
      { text: 'Завершена проверка профилей', time: '10:24', tone: 'muted' },
    ],
    logs: first ? [] : [
      '10:24:11  INFO   UI Preview · демонстрационный журнал',
      '10:24:12  INFO   Загружены профили демонстрационной сборки',
      '10:24:52  INFO   Проверка профилей завершена',
      issue ? '10:42:00  ERROR  winws завершился до инициализации' : '10:42:00  INFO   Состояние компонентов обновлено',
    ],
    operation: null, notice: null,
  };
  if (issue) snapshot.diagnostic.checks = [launchProblem(snapshot), ...checks];
  return snapshot;
}
