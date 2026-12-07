export type Page = 'overview' | 'profiles' | 'telegram' | 'network' | 'components' | 'diagnostics' | 'settings';
export type Theme = 'system' | 'dark' | 'light';
export type Scenario = 'running' | 'first' | 'stopped' | 'service' | 'update' | 'error' | 'busy';
export type Tone = 'ok' | 'muted' | 'warn' | 'error';
export type Mode = 'connectivity' | 'tcp';
export type ResultStatus = 'pending' | 'testing' | 'success' | 'partial' | 'blocked' | 'error' | 'cancelled';
export type ComponentId = 'zapret' | 'telegram' | 'manager';
export type ListId = 'targets' | 'include' | 'exclude' | 'subnets' | 'ipset' | 'hosts';
export type LinkId = ComponentId | 'project' | 'guide' | 'license';

export interface ConfigProfile {
  id: string;
  name: string;
  file: string;
  family: '1' | '2';
}

export interface CheckResult {
  status: ResultStatus;
  checked: number;
  total: number;
  latency: number | null;
  targets: { name: string; verdicts: string[] }[];
  counts?: Record<'OK' | 'Blocked' | 'Fail' | 'Unsupported', number>;
}

export interface ProbeRun {
  mode: Mode;
  ids: string[];
  targets: string[];
  done: number;
  status: 'running' | 'complete' | 'cancelled';
  auto: boolean;
}

export interface DiagnosticCheck {
  name: string;
  tone: Tone;
  detail: string;
  action?: string;
}

export interface InstalledComponent {
  installed: string | null;
  available: string;
  previous: string | null;
  path: string;
}

export interface TelegramSettings {
  host: string;
  port: string;
  secret: string;
  datacenters: string;
  autostart: boolean;
  cloudflare: boolean;
  domains: string;
  worker: string;
  http2: boolean;
  noSecure: boolean;
  verbose: boolean;
  buffer: string;
  pool: string;
  logSize: string;
  forceTestDc: boolean;
  checkUpdates: boolean;
}

export interface NetworkSettings {
  dns: string;
  primary: string;
  secondary: string;
  doh: boolean;
  dohUrl: string;
  ipset: string;
  autoIpSet: boolean;
  game: string;
  tcpPorts: string;
  udpPorts: string;
  youtube: string;
  discordFake: string;
  gameFake: string;
}

export interface GeneralSettings {
  theme: Theme;
  startup: boolean;
  closeToTray: boolean;
  minimizeToTray: boolean;
  updates: boolean;
  interval: string;
  channel: 'stable' | 'preview';
}

export interface Snapshot {
  scenario: Scenario;
  zapret: 'running' | 'service' | 'stopped' | 'error';
  service: boolean;
  telegramRunning: boolean;
  activeProfile: string;
  hidden: string[];
  components: Record<ComponentId, InstalledComponent>;
  telegram: TelegramSettings;
  network: NetworkSettings;
  general: GeneralSettings;
  lists: Record<ListId, string>;
  results: Record<Mode, Record<string, CheckResult>>;
  run: ProbeRun | null;
  diagnostic: { busy: boolean; done: number; checks: DiagnosticCheck[] };
  activity: { text: string; time: string; tone: Tone }[];
  logs: string[];
  operation: string | null;
  notice: { text: string; tone: Tone; serial: number } | null;
}
