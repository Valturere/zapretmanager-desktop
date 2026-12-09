import { createRoot } from 'react-dom/client';
import { App } from './App';
import { sendToHost } from './contract';
import type { BackendRequest, LicensesResponse, ReleasePage, ReleaseQuery, RestartRequiredResponse, WorkspaceAdapter } from './contract';
import type { ListId, Page, Snapshot } from './model';
import './styles/theme.css';
import './styles/controls.css';
import './styles/layout.css';
import './styles/pages.css';
import './styles/reports.css';

type Request =
  | BackendRequest
  | { operation: 'loadZapretReleases'; payload: ReleaseQuery }
  | { operation: 'readList'; payload: { id: ListId } }
  | { operation: 'readTelegramLog'; payload: Record<string, never> }
  | { operation: 'readLicenses'; payload: Record<string, never> };
type Result = { type: 'response'; id: string; ok: boolean; data?: unknown; error?: string };
type Message = Result | { type: 'snapshot'; state: Snapshot; page?: Page };

const root = createRoot(document.getElementById('root')!);
const listeners = new Set<() => void>();
const pending = new Map<string, (response: Result) => void>();
let snapshot: Snapshot | undefined;
let sequence = 0;

function request(operation: Request, signal?: AbortSignal): Promise<unknown> {
  signal?.throwIfAborted();
  return new Promise((resolve, reject) => {
    const id = crypto.randomUUID();
    function finish() {
      pending.delete(id);
      signal?.removeEventListener('abort', abort);
    }
    function abort() {
      finish();
      sendToHost({ type: 'cancelRequest', id });
      reject(signal?.reason);
    }
    pending.set(id, response => {
      finish();
      if (response.ok) resolve(response.data);
      else reject(new Error(response.error || 'Операцию не удалось выполнить.'));
    });
    signal?.addEventListener('abort', abort, { once: true });
    sendToHost({ type: 'request', id, request: operation });
  });
}

const adapter: WorkspaceAdapter = {
  getSnapshot: () => snapshot!,
  subscribe: listener => {
    listeners.add(listener);
    return () => { listeners.delete(listener); };
  },
  dispatch: operation => {
    void request(operation).catch(error => {
      if (!snapshot) return;
      snapshot = { ...snapshot, notice: { text: error.message, tone: 'error', serial: ++sequence } };
      listeners.forEach(listener => listener());
    });
  },
  invoke: async <T = unknown>(operation: BackendRequest) => {
    try {
      return await request(operation) as T;
    } catch (error) {
      const message = error instanceof Error ? error.message : 'Операцию не удалось выполнить.';
      if (snapshot) {
        snapshot = { ...snapshot, notice: { text: message, tone: 'error', serial: ++sequence } };
        listeners.forEach(listener => listener());
      }
      throw error;
    }
  },
  loadZapretReleases: async (payload, signal) =>
    await request({ operation: 'loadZapretReleases', payload }, signal) as ReleasePage,
  readList: async id => await request({ operation: 'readList', payload: { id } }) as string,
  writeList: async (id, value, original) =>
    await request({ operation: 'saveList', payload: { id, value, original } }) as RestartRequiredResponse,
  readTelegramLog: async () => await request({ operation: 'readTelegramLog', payload: {} }) as string,
  readLicenses: async () => await request({ operation: 'readLicenses', payload: {} }) as LicensesResponse,
};

window.chrome?.webview?.addEventListener('message', (event: Event) => {
  const message = (event as MessageEvent<Message>).data;
  if (message?.type === 'response') pending.get(message.id)?.(message);
  if (message?.type !== 'snapshot') return;
  const initial = snapshot === undefined;
  snapshot = message.state;
  if (initial) root.render(<App adapter={adapter} initialPage={message.page} />);
  else listeners.forEach(listener => listener());
});
sendToHost({ type: 'connect' });
