import { createRoot } from 'react-dom/client';
import { App } from './App';
import { sendToHost } from './contract';
import type {
  BackendRequest, LicensesResponse, ListStatusResponse, OpenedListDocument, ReleasePage, ReleaseQuery,
  SaveListResponse, WorkspaceAdapter,
} from './contract';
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
  | { operation: 'openList'; payload: { id: ListId } }
  | { operation: 'readListChunk'; payload: { id: ListId; revision: string; offset: number } }
  | { operation: 'checkListStatus'; payload: { id: ListId; revision: string } }
  | { operation: 'openListInNotepad'; payload: { id: ListId } }
  | { operation: 'beginSaveList'; payload: { id: ListId; revision: string; totalChars: number } }
  | { operation: 'appendSaveListChunk'; payload: { token: string; chunk: string } }
  | { operation: 'commitSaveList'; payload: { token: string } }
  | { operation: 'readTelegramLog'; payload: Record<string, never> }
  | { operation: 'readLicenses'; payload: Record<string, never> };

const SAVE_CHUNK_CHARS = 128 * 1024;
type Result = { type: 'response'; id: string; ok: boolean; data?: unknown; error?: string };
type Message =
  | Result
  | { type: 'snapshot'; state: Snapshot; page?: Page }
  | { type: 'shortcut'; action: 'find' | 'save' };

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
  openList: async id => {
    const first = await request({ operation: 'openList', payload: { id } }) as {
      supported: boolean;
      tooLarge: boolean;
      revision: string;
      byteLength: number;
      encoding: string;
      lineEnding?: string;
      totalChars: number;
      chunk: string;
      nextOffset: number | null;
      maxBytes?: number;
      message?: string;
    };
    if (!first.supported) {
      return {
        supported: false,
        tooLarge: first.tooLarge,
        revision: first.revision,
        byteLength: first.byteLength,
        encoding: first.encoding,
        lineEnding: first.lineEnding,
        content: '',
        maxBytes: first.maxBytes,
        message: first.message,
      } satisfies OpenedListDocument;
    }
    const parts: string[] = [first.chunk];
    let offset = first.nextOffset;
    while (offset !== null && offset !== undefined) {
      const next = await request({ operation: 'readListChunk', payload: { id, revision: first.revision, offset } }) as {
        chunk: string;
        nextOffset: number | null;
      };
      parts.push(next.chunk);
      offset = next.nextOffset;
    }
    return {
      supported: true,
      tooLarge: false,
      revision: first.revision,
      byteLength: first.byteLength,
      encoding: first.encoding,
      lineEnding: first.lineEnding,
      content: parts.join(''),
      maxBytes: first.maxBytes,
    } satisfies OpenedListDocument;
  },
  checkListStatus: async (id, revision) =>
    await request({ operation: 'checkListStatus', payload: { id, revision } }) as ListStatusResponse,
  openListInNotepad: async id => {
    await request({ operation: 'openListInNotepad', payload: { id } });
  },
  writeList: async (id, value, original, revision) => {
    if (value.length <= SAVE_CHUNK_CHARS) {
      return await request({
        operation: 'saveList',
        payload: revision ? { id, value, revision } : { id, value, original },
      }) as SaveListResponse;
    }
    const started = await request({
      operation: 'beginSaveList',
      payload: { id, revision: revision ?? '', totalChars: value.length },
    }) as { token: string };
    for (let pos = 0; pos < value.length; pos += SAVE_CHUNK_CHARS) {
      await request({
        operation: 'appendSaveListChunk',
        payload: { token: started.token, chunk: value.slice(pos, pos + SAVE_CHUNK_CHARS) },
      });
    }
    return await request({
      operation: 'commitSaveList',
      payload: { token: started.token },
    }) as SaveListResponse;
  },
  readTelegramLog: async () => await request({ operation: 'readTelegramLog', payload: {} }) as string,
  readLicenses: async () => await request({ operation: 'readLicenses', payload: {} }) as LicensesResponse,
};

window.chrome?.webview?.addEventListener('message', (event: Event) => {
  const message = (event as MessageEvent<Message>).data;
  if (message?.type === 'shortcut') {
    window.dispatchEvent(new CustomEvent('zm:shortcut', { detail: message.action }));
    return;
  }
  if (message?.type === 'response') pending.get(message.id)?.(message);
  if (message?.type !== 'snapshot') return;
  const initial = snapshot === undefined;
  snapshot = message.state;
  if (initial) root.render(<App adapter={adapter} initialPage={message.page} />);
  else listeners.forEach(listener => listener());
});
sendToHost({ type: 'connect' });
