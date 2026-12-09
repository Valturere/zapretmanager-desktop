import { Copy } from 'lucide-react';
import { createContext, useContext, useLayoutEffect, useState } from 'react';
import type { FlushController } from './autosave-core';
import type { BackendRequest, WorkspaceAdapter } from './contract';
import type { Page, Snapshot, Tone } from './model';
import type { DialogSpec } from './ui/Dialog';
import { Button } from './ui/primitives';
import { ScrollArea } from './ui/ScrollArea';

export interface Workspace {
  state: Snapshot;
  preview: boolean;
  navigate: (page: Page) => void;
  dispatch: (request: BackendRequest) => void;
  invoke?: WorkspaceAdapter['invoke'];
  loadZapretReleases: WorkspaceAdapter['loadZapretReleases'];
  readList?: WorkspaceAdapter['readList'];
  openList?: WorkspaceAdapter['openList'];
  checkListStatus?: WorkspaceAdapter['checkListStatus'];
  openListInNotepad?: WorkspaceAdapter['openListInNotepad'];
  writeList?: WorkspaceAdapter['writeList'];
  readTelegramLog?: WorkspaceAdapter['readTelegramLog'];
  readLicenses?: WorkspaceAdapter['readLicenses'];
  dialog: (spec: DialogSpec) => void;
  notify: (text: string, tone?: Tone) => void;
  registerDirty: (dirty: boolean) => void;
  registerFlush: (controller: FlushController | null) => void;
}

export const WorkspaceContext = createContext<Workspace | null>(null);

export function useWorkspace() {
  return useContext(WorkspaceContext)!;
}

export function useDraft<T extends object>(saved: T, persist: (draft: T) => void) {
  const { registerDirty } = useWorkspace();
  const [draft, setDraft] = useState(saved);
  const dirty = Object.keys(saved).some(key => draft[key as keyof T] !== saved[key as keyof T]);
  useLayoutEffect(() => {
    registerDirty(dirty);
    return () => registerDirty(false);
  }, [dirty, registerDirty]);

  function set<K extends keyof T>(key: K, value: T[K]) {
    setDraft(current => ({ ...current, [key]: value }));
  }

  return { draft, dirty, set, setDraft, reset: () => setDraft(saved), save: () => persist(draft) };
}

export async function copyText(text: string, notify: Workspace['notify'], label = 'Скопировано') {
  try {
    await navigator.clipboard.writeText(text);
    notify(label);
  } catch {
    notify('Не удалось скопировать. Выделите текст вручную.', 'error');
  }
}

export function confirm(workspace: Workspace, title: string, description: string, action: string,
  run: () => void, danger = false) {
  workspace.dialog({
    title, description,
    body: close => <footer className="dialog-actions">
      <Button onClick={close}>Отмена</Button>
      <Button kind={danger ? 'danger' : 'primary'} onClick={() => { close(); run(); }}>{action}</Button>
    </footer>,
  });
}

export function openReport(workspace: Workspace, title: string, text: string) {
  workspace.dialog({
    title, wide: true,
    body: close => <>
      <ScrollArea label={title} className="report-scroll"><pre>{text}</pre></ScrollArea>
      <footer className="dialog-actions">
        <Button onClick={close}>Закрыть</Button>
        <Button kind="primary" icon={Copy} onClick={() => void copyText(text, workspace.notify, 'Отчёт скопирован')}>Скопировать</Button>
      </footer>
    </>,
  });
}

export function installService(workspace: Workspace, profile: string) {
  confirm(workspace, 'Установить службу Windows?',
    'Выбранный профиль запустится в режиме службы и будет готов к автозапуску.',
    'Установить службу', () => workspace.dispatch({ operation: 'setService', payload: { enabled: true, profile } }));
}

export function promptRestartZapret(workspace: Workspace, reason: string) {
  confirm(workspace, 'Перезапустить Zapret сейчас?',
    reason,
    'Перезапустить', () => workspace.dispatch({ operation: 'restartZapret', payload: {} }));
}
