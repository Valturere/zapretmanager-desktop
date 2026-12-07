import type {
  ComponentId, GeneralSettings, LinkId, ListId, Mode, NetworkSettings, Page, Scenario, Snapshot, TelegramSettings,
} from './model';

export type ComponentAction = 'install' | 'update' | 'reinstall' | 'rollback' | 'remove' | 'attach';

export interface Operations {
  startZapret: { profile?: string };
  stopZapret: Record<string, never>;
  selectProfile: { id: string };
  setService: { enabled: boolean; profile?: string };
  runProbe: { mode: Mode; ids: string[]; targets: string[]; auto?: boolean };
  cancelProbe: Record<string, never>;
  setHidden: { ids: string[]; hidden: boolean };
  runDiagnostics: Record<string, never>;
  component: { id: ComponentId; action: ComponentAction; path?: string; version?: string };
  checkUpdates: { id?: ComponentId };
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
