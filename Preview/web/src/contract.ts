import type {
  CatalogMode, ComponentId, GeneralSettingsPatch, LinkId, ListId, Mode, NetworkSettings, Page, Scenario,
  Snapshot, TelegramSettings, ZapretRelease,
} from './model';

export type ComponentAction = 'install' | 'update' | 'reinstall' | 'rollback' | 'remove' | 'attach' | 'discover';

export type ZapretAction =
  | { action: 'manual'; tag: string; replacementProfile?: string }
  | { action: 'attach'; path?: string }
  | { action: 'discover' }
  | { action: 'remove'; keepUserData?: boolean }
  | { action: 'install' | 'update' | 'reinstall' | 'rollback'; replacementProfile?: string };

export type MaintenanceTool =
  | 'hosts'
  | 'discord'
  | 'ipset'
  | 'restoreIpSet'
  | 'restoreFakes'
  | 'fixTcpTimestamps'
  | 'removeStaleWinDivert'
  | 'removeConflictingServices'
  | 'recoverIpSet';

export interface MissingProfileResponse {
  missingProfile: string;
  missingProfileName: string;
  targetVersion: string;
  availableProfiles: string[];
}

export interface RestartRequiredResponse {
  restartRequired?: boolean;
}

export interface CloudflareTestResponse {
  reportText: string;
  passed: number;
  total: number;
}

export interface LicensesResponse {
  mit: string;
  notices: string;
}

export interface OpenedListDocument {
  supported: boolean;
  tooLarge: boolean;
  unsupportedEncoding?: boolean;
  revision: string;
  byteLength: number;
  encoding: string;
  lineEnding?: string;
  content: string;
  maxBytes?: number;
  message?: string;
}

export interface ListStatusResponse {
  externalChanged: boolean;
  byteLength: number;
  tooLarge?: boolean;
}

export interface SaveListResponse extends RestartRequiredResponse {
  revision?: string;
  byteLength?: number;
  normalizedValue?: string | null;
}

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
  restartZapret: Record<string, never>;
  selectProfile: { id: string };
  setService: { enabled: boolean; profile?: string };
  runProbe: { mode: Mode; ids: string[]; targets: string[]; targetGroup?: string; auto?: boolean };
  cancelProbe: Record<string, never>;
  saveTargetGroups: { groups: { id?: string; name: string; targetsText: string }[] };
  setHidden: { ids: string[]; hidden: boolean };
  runDiagnostics: Record<string, never>;
  component: { id: Exclude<ComponentId, 'zapret'>; action: ComponentAction; path?: string };
  zapretVersion: ZapretAction;
  checkUpdates: { id?: ComponentId; automatic?: boolean };
  setDemoCatalog: { mode: CatalogMode };
  toggleTelegram: { action: 'start' | 'stop' | 'restart' };
  testCloudflare: { domains: string[] };
  saveTelegram: TelegramSettings;
  autoTelegram: TelegramSettings;
  openTelegramLink: Record<string, never>;
  openFolder: { id: ComponentId };
  saveNetwork: NetworkSettings;
  saveGeneral: GeneralSettingsPatch;
  dismissRestart: { target: 'network' | 'telegram' };
  saveList: { id: ListId; value: string; original?: string; revision?: string };
  maintenance: { tool: MaintenanceTool };
}

export type BackendRequest = {
  [Name in keyof Operations]: { operation: Name; payload: Operations[Name] };
}[keyof Operations];

export interface WorkspaceAdapter {
  subscribe: (listener: () => void) => () => void;
  getSnapshot: () => Snapshot;
  dispatch(request: BackendRequest): void;
  invoke?<T = unknown>(request: BackendRequest): Promise<T>;
  loadScenario?(scenario: Scenario): void;
  loadZapretReleases(query: ReleaseQuery, signal: AbortSignal): Promise<ReleasePage>;
  readList?(id: ListId): Promise<string>;
  openList?(id: ListId): Promise<OpenedListDocument>;
  checkListStatus?(id: ListId, revision: string): Promise<ListStatusResponse>;
  openListInNotepad?(id: ListId): Promise<void>;
  writeList?(id: ListId, value: string, original: string, revision?: string): Promise<SaveListResponse | void>;
  readTelegramLog?(): Promise<string>;
  readLicenses?(): Promise<LicensesResponse>;
}

export interface PreviewResume {
  page: Page;
  snapshot: Snapshot;
}

type HostMessage =
  | { type: 'appearance'; theme: 'dark' | 'light' }
  | { type: 'ready' }
  | { type: 'connect' }
  | { type: 'releaseAwaitUser'; request: number }
  | { type: 'releaseResponse'; request: number; mode?: 'hide' | 'exit' | 'shutdown'; allow?: boolean; resume?: PreviewResume; page?: Page }
  | { type: 'openLink'; id: LinkId }
  | { type: 'request'; id: string; request: BackendRequest
      | { operation: 'loadZapretReleases'; payload: ReleaseQuery }
      | { operation: 'readList'; payload: { id: ListId } }
      | { operation: 'openList'; payload: { id: ListId } }
      | { operation: 'readListChunk'; payload: { id: ListId; revision: string; offset: number } }
      | { operation: 'checkListStatus'; payload: { id: ListId; revision: string } }
      | { operation: 'openListInNotepad'; payload: { id: ListId } }
      | { operation: 'beginSaveList'; payload: { id: ListId; revision: string; totalChars: number } }
      | { operation: 'appendSaveListChunk'; payload: { token: string; chunk: string } }
      | { operation: 'commitSaveList'; payload: { token: string } }
      | { operation: 'readTelegramLog'; payload: Record<string, never> }
      | { operation: 'readLicenses'; payload: Record<string, never> } }
  | { type: 'cancelRequest'; id: string };

declare global {
  interface Window {
    chrome?: { webview?: Pick<EventTarget, 'addEventListener' | 'removeEventListener'> & { postMessage: (message: HostMessage) => void } };
    previewResume?: PreviewResume;
  }
}

export function sendToHost(message: HostMessage) {
  window.chrome?.webview?.postMessage(message);
}
