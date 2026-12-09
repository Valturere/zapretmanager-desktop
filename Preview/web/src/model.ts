export type Page = 'overview' | 'profiles' | 'telegram' | 'network' | 'components' | 'diagnostics' | 'settings';
export type Theme = 'system' | 'dark' | 'light';
export type Scenario = 'running' | 'first' | 'stopped' | 'service' | 'update' | 'error' | 'busy';
export type Tone = 'ok' | 'muted' | 'warn' | 'error';
export type Mode = 'connectivity' | 'tcp';
export type ResultStatus = 'pending' | 'testing' | 'success' | 'partial' | 'blocked' | 'unsupported' | 'error' | 'cancelled';
export type ComponentId = 'zapret' | 'telegram' | 'manager';
export type UpdateChannel = 'stable' | 'preview';
export type CatalogMode = 'default' | 'new-release' | 'load-error' | 'empty' | 'install-error';
export type ListId = 'targets' | 'include' | 'exclude' | 'subnets' | 'ipset' | 'hosts';
export type LinkId =
  | ComponentId
  | 'project'
  | 'guide'
  | 'license'
  | 'flowsealZapret'
  | 'flowsealTelegram'
  | 'bolvanZapret'
  | 'bolvanZapret2'
  | 'windivert'
  | 'hyperion'
  | 'dotnetNotices';
export type ComponentComparisonStatus =
  | 'not-installed'
  | 'unchecked'
  | 'up-to-date'
  | 'update-available'
  | 'ahead'
  | 'incompatible'
  | 'unknown'
  | 'error';

export interface ConfigProfile {
  id: string;
  name: string;
  file: string;
  format: 'BAT' | 'Lua';
}

export type StandardCheck = 'http' | 'tls12' | 'tls13' | 'ping' | 'discordWs' | 'dnsFallback';
export type StandardStatus = 'OK' | 'PARTIAL' | 'TIMEOUT' | 'ERROR' | 'UNSUPPORTED' | 'DNS_FALLBACK' | 'SKIPPED';
export type TcpStatus = 'OK' | 'LIKELY_BLOCKED' | 'FAIL' | 'UNSUPPORTED';
export type TcpProtocol = 'http' | 'tls12' | 'tls13';
export type LaunchFailure = 'not-started' | 'exited' | 'timeout';

export interface StandardTargetResult {
  target: string;
  checks: Partial<Record<StandardCheck, { status: StandardStatus; timeMs?: number | null }>>;
}

export interface TcpProtocolResult {
  target: string;
  protocol: TcpProtocol;
  status: TcpStatus;
  httpCode: number | null;
  sentBytes: number | null;
  receivedBytes: number | null;
  timeMs: number | null;
}

export interface CheckResult {
  status: ResultStatus;
  launchFailure?: LaunchFailure;
  errorMessage?: string | null;
  metrics?: { passed: number; total: number; latency: number | null } | null;
  standard?: StandardTargetResult[];
  tcp?: TcpProtocolResult[];
}

export interface TargetGroupOption {
  id: string;
  name: string;
  targetsText: string;
  custom: boolean;
}

export interface ProbeRun {
  runId?: string;
  installationPath?: string;
  targetGroup?: string | null;
  mode: Mode;
  ids: string[];
  targets: string[];
  version: string;
  startedAt: string;
  endedAt?: string;
  results: Record<string, CheckResult>;
  done: number;
  status: 'running' | 'complete' | 'cancelled' | 'failed';
  recommendedId?: string | null;
  auto: boolean;
}

export interface DiagnosticCheck {
  name: string;
  tone: Tone;
  detail: string;
  action?: string;
  repair?: 'fixTcpTimestamps' | 'removeStaleWinDivert' | 'removeConflictingServices' | 'recoverIpSet';
  repairLabel?: string;
}

export interface InstalledComponent {
  installed: string | null;
  available: string;
  previous: string | null;
  path: string;
  updateAvailable?: boolean;
  comparisonStatus?: ComponentComparisonStatus;
  checkError?: string | null;
  isStale?: boolean;
  lastCheckedAt?: string | null;
  lastAttemptAt?: string | null;
}

export interface ZapretEngine {
  generation: 1 | 2;
  executable: 'winws.exe' | 'winws2.exe';
  lua: boolean;
  capabilities: { youtubeWs: boolean; advancedGameFilter: boolean };
}

export interface ZapretRelease {
  tag: string;
  version: string;
  publishedAt: string;
  prerelease: boolean;
  archive: { name: string } | null;
  compatibility: { supported: true } | { supported: false; reason: string };
  engine: ZapretEngine | null;
  installedOrder?: number | null;
}

export interface ZapretInstallation {
  identity: string;
  version: string;
  path: string;
  engine: ZapretEngine;
  profiles: ConfigProfile[];
}

export interface ZapretComponent {
  installation: ZapretInstallation | null;
  backup: ZapretInstallation | null;
  available: ZapretRelease | null;
  path: string;
  updateAvailable?: boolean;
  comparisonStatus?: ComponentComparisonStatus;
  checkError?: string | null;
  isStale?: boolean;
  lastCheckedAt?: string | null;
  lastAttemptAt?: string | null;
}

export interface TelegramSettings {
  host: string;
  port: string;
  secret: string;
  datacenters: string;
  autostart: boolean;
  cloudflare: boolean;
  domains: string;
  domainsEnabled?: boolean;
  worker: string;
  workerEnabled?: boolean;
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
  channel: UpdateChannel;
}

export type GeneralSettingsPatch = Partial<GeneralSettings>;

export interface Snapshot {
  scenario: Scenario;
  zapret: 'running' | 'service' | 'stopped' | 'error';
  service: boolean;
  telegramRunning: boolean;
  activeProfile: string;
  runningProfile?: string;
  hidden: string[];
  components: { zapret: ZapretComponent } & Record<Exclude<ComponentId, 'zapret'>, InstalledComponent>;
  catalogMode: CatalogMode;
  suppressedZapretReleases: Partial<Record<UpdateChannel, { tag: string; version: string }>>;
  targetGroups?: TargetGroupOption[];
  telegram: TelegramSettings;
  network: NetworkSettings;
  networkRestartRequired?: boolean;
  telegramRestartRequired?: boolean;
  general: GeneralSettings;
  lists: Record<ListId, string>;
  fakeCandidates?: string[];
  runs: Partial<Record<Mode, ProbeRun>>;
  probeHistory?: ProbeRun[];
  diagnostic: {
    busy: boolean;
    done: number;
    total?: number;
    currentCheck?: string | null;
    status?: 'idle' | 'running' | 'complete' | 'cancelled' | 'error';
    checks: DiagnosticCheck[];
  };
  activity: { text: string; time: string; tone: Tone }[];
  logs: string[];
  operation: string | null;
  notice: { text: string; tone: Tone; serial: number } | null;
}
