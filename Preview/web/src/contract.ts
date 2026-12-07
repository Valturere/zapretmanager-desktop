import type {
  CatalogMode, ComponentId, GeneralSettings, LinkId, ListId, Mode, NetworkSettings, Page, Scenario,
  Snapshot, TelegramSettings, ZapretRelease,
} from './model';

export type ComponentAction = 'install' | 'update' | 'reinstall' | 'rollback' | 'remove' | 'attach';

export type ZapretAction =
  | { action: 'manual'; tag: string }
  | { action: 'attach'; path: string }
  | { action: Exclude<ComponentAction, 'attach'> };

export interface ReleaseQuery {
  includePrerelease: boolean;
  query: string;
  cursor?: string;
}

export interface ReleasePage {
  releases: ZapretRelease[];
  latestStableTag: string | null;
  nextCursor?: string;
}

export interface Operations {
  startZapret: { profile?: string };
  stopZapret: Record<string, never>;
  selectProfile: { id: string };
  setService: { enabled: boolean; profile?: string };
  runProbe: { mode: Mode; ids: string[]; targets: string[]; auto?: boolean };
  cancelProbe: Record<string, never>;
  setHidden: { ids: string[]; hidden: boolean };
  runDiagnostics: Record<string, never>;
  component: { id: Exclude<ComponentId, 'zapret'>; action: ComponentAction; path?: string };
  zapretVersion: ZapretAction;
  checkUpdates: { id?: ComponentId; automatic?: boolean };
  setDemoCatalog: { mode: CatalogMode };
  toggleTelegram: { action: 'start' | 'stop' | 'restart' };
  testCloudflare: { domains: string[] };
  saveTelegram: TelegramSettings;
  saveNetwork: NetworkSettings;
  saveGeneral: GeneralSettings;
  saveList: { id: ListId; value: string };
  maintenance: { tool: 'hosts' | 'discord' | 'ipset' | 'restoreIpSet' };
}

export type BackendRequest = {
  [Name in keyof Operations]: { operation: Name; payload: Operations[Name] };
}[keyof Operations];

export interface PreviewAdapter {
  subscribe: (listener: () => void) => () => void;
  getSnapshot: () => Snapshot;
  dispatch(request: BackendRequest): void;
  loadScenario(scenario: Scenario): void;
  loadZapretReleases(query: ReleaseQuery, signal: AbortSignal): Promise<ReleasePage>;
}

export interface PreviewResume {
  page: Page;
  snapshot: Snapshot;
}

type HostMessage =
  | { type: 'appearance'; theme: 'dark' | 'light' }
  | { type: 'ready' }
  | { type: 'releaseResponse'; request: number; resume?: PreviewResume }
  | { type: 'openLink'; id: LinkId };

declare global {
  interface Window {
    chrome?: { webview?: Pick<EventTarget, 'addEventListener' | 'removeEventListener'> & { postMessage: (message: HostMessage) => void } };
    previewResume?: PreviewResume;
  }
}

export function sendToHost(message: HostMessage) {
  window.chrome?.webview?.postMessage(message);
}
