import { ExternalLink, Maximize2, Minimize2, RefreshCw, RotateCcw } from 'lucide-react';
import { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react';
import type { OpenedListDocument, SaveListResponse } from './contract';
import { defaultIpSet, defaultTargets, listNames } from './demo';
import type { ListId } from './model';
import { Button, Callout, IconButton } from './ui/primitives';
import { VirtualListEditor } from './ui/VirtualListEditor';
import type { VirtualListEditorHandle } from './ui/VirtualListEditor';
import { promptRestartZapret } from './workspace';
import type { Workspace } from './workspace';

interface ListMetrics {
  entries: number;
  lines: number;
  bytes: number;
}

function measureTextMetrics(text: string): ListMetrics {
  let lines = text.length === 0 ? 0 : 1;
  let entries = 0;
  let lineStart = 0;
  for (let i = 0; i <= text.length; i++) {
    if (i === text.length || text.charCodeAt(i) === 10) {
      let s = lineStart;
      let e = i;
      if (e > s && text.charCodeAt(e - 1) === 13) e--;
      while (s < e && (text.charCodeAt(s) === 32 || text.charCodeAt(s) === 9)) s++;
      if (s < e && text.charCodeAt(s) !== 35) entries++;
      if (i < text.length) lines++;
      lineStart = i + 1;
    }
  }
  const bytes = new TextEncoder().encode(text).length;
  return { entries, lines, bytes };
}

function formatBytes(bytes: number): string {
  if (bytes >= 1024 * 1024) return `${(bytes / (1024 * 1024)).toFixed(1).replace('.', ',')} МиБ`;
  if (bytes >= 1024) return `${(bytes / 1024).toFixed(1).replace('.', ',')} КиБ`;
  return `${bytes} Б`;
}

function ListEditor({
  id,
  initialDoc,
  workspace,
  close,
  save,
  setDismiss,
}: {
  id: ListId;
  initialDoc: OpenedListDocument;
  workspace: Workspace;
  close: () => void;
  save: (value: string, baseline: string, revision: string) => Promise<SaveListResponse | void>;
  setDismiss: (dismiss: () => boolean) => void;
}) {
  const editorRef = useRef<VirtualListEditorHandle>(null);
  const [baseline, setBaseline] = useState(initialDoc.content);
  const [revision, setRevision] = useState(initialDoc.revision);
  const [encoding, setEncoding] = useState(initialDoc.encoding || 'UTF-8');
  const [value, setValue] = useState(initialDoc.content);
  const [metrics, setMetrics] = useState<ListMetrics>(() => measureTextMetrics(initialDoc.content));
  const [expanded, setExpanded] = useState(false);
  const [discard, setDiscard] = useState(false);
  const [notepadConfirm, setNotepadConfirm] = useState(false);
  const [externalChanged, setExternalChanged] = useState(false);
  const [reloading, setReloading] = useState(false);
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState('');

  const dirty = value !== baseline;
  const defaults = !workspace.preview ? undefined
    : id === 'targets' ? defaultTargets.join('\n')
      : id === 'ipset' ? defaultIpSet : undefined;

  // Efficiently recompute line/entry/byte metrics (debounced for very large files so typing never lags).
  useEffect(() => {
    if (value.length < 50_000) {
      setMetrics(measureTextMetrics(value));
      return;
    }
    const timer = window.setTimeout(() => setMetrics(measureTextMetrics(value)), 180);
    return () => window.clearTimeout(timer);
  }, [value]);

  const checkExternalChanges = useCallback(async () => {
    if (workspace.preview || !workspace.checkListStatus || !revision) return;
    try {
      const status = await workspace.checkListStatus(id, revision);
      if (status.externalChanged) {
        setExternalChanged(true);
      }
    } catch {
      // Ignore transient focus check errors
    }
  }, [id, revision, workspace]);

  useEffect(() => {
    const onFocus = () => { void checkExternalChanges(); };
    window.addEventListener('focus', onFocus);
    return () => window.removeEventListener('focus', onFocus);
  }, [checkExternalChanges]);

  const submit = useCallback(async () => {
    if (saving || !dirty || (id === 'targets' && metrics.entries === 0)) return;
    setSaving(true);
    setError('');
    setDiscard(false);
    try {
      const result = await save(value, baseline, revision);
      const nextText = result?.normalizedValue ?? value;
      setBaseline(nextText);
      setValue(nextText);
      if (result?.revision) setRevision(result.revision);
      setExternalChanged(false);
      close();
    } catch (err) {
      const message = err instanceof Error ? err.message : 'Не удалось сохранить список.';
      setError(message);
      if (message.includes('изменён вне редактора') || message.includes('изменился после открытия')) {
        setExternalChanged(true);
      }
    } finally {
      setSaving(false);
    }
  }, [saving, dirty, id, metrics.entries, save, value, baseline, revision, close]);

  async function reloadFromDisk() {
    if (!workspace.openList) return;
    setReloading(true);
    setError('');
    try {
      const doc = await workspace.openList(id);
      if (!doc.supported) {
        setError(doc.message || 'Файл стал слишком большим для встроенного редактора. Откройте его в Блокноте.');
        return;
      }
      setBaseline(doc.content);
      setValue(doc.content);
      setRevision(doc.revision);
      setEncoding(doc.encoding || 'UTF-8');
      setExternalChanged(false);
      setDiscard(false);
      workspace.notify('Содержимое файла перечитано с диска.', 'ok');
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Не удалось перечитать файл.');
    } finally {
      setReloading(false);
    }
  }

  async function launchNotepad(force = false) {
    if (!force && dirty) {
      setNotepadConfirm(true);
      return;
    }
    setNotepadConfirm(false);
    if (workspace.preview || !workspace.openListInNotepad) {
      workspace.notify('Открытие в Блокноте доступно в настольной версии ZapretManager.', 'muted');
      return;
    }
    try {
      await workspace.openListInNotepad(id);
      workspace.notify('Файл открыт в Блокноте. После сохранения вернитесь сюда для проверки изменений.', 'ok');
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Не удалось открыть файл в Блокноте.');
    }
  }

  useLayoutEffect(() => {
    setDismiss(() => {
      if (editorRef.current?.isFindOpen()) {
        editorRef.current.closeFind();
        return false;
      }
      if (saving) return false;
      if (!dirty) return true;
      setDiscard(true);
      return false;
    });
  }, [dirty, saving, setDismiss]);

  const submitRef = useRef(submit);
  submitRef.current = submit;

  useEffect(() => {
    function onWindowKeyDown(event: globalThis.KeyboardEvent) {
      const mod = (event.ctrlKey || event.metaKey) && !event.altKey;
      if (mod && (event.key === 'f' || event.key === 'F' || event.code === 'KeyF')) {
        event.preventDefault();
        event.stopPropagation();
        editorRef.current?.openOrToggleFind();
        return;
      }
      if (mod && (event.key === 's' || event.key === 'S' || event.code === 'KeyS')) {
        event.preventDefault();
        event.stopPropagation();
        void submitRef.current();
        return;
      }
      if (event.key === 'Escape' && editorRef.current?.isFindOpen()) {
        event.preventDefault();
        event.stopPropagation();
        editorRef.current.closeFind();
      }
    }
    function onHostShortcut(event: Event) {
      const action = (event as CustomEvent<string>).detail;
      if (action === 'find') {
        editorRef.current?.openOrToggleFind();
      } else if (action === 'save') {
        void submitRef.current();
      }
    }
    window.addEventListener('keydown', onWindowKeyDown, { capture: true });
    window.addEventListener('zm:shortcut', onHostShortcut);
    return () => {
      window.removeEventListener('keydown', onWindowKeyDown, { capture: true });
      window.removeEventListener('zm:shortcut', onHostShortcut);
    };
  }, []);

  return <div className="list-editor-root" data-unsaved={dirty ? 'true' : undefined}>
    <div className="editor-body" data-expanded={expanded || undefined}>
      {externalChanged && <Callout tone="warn">
        <strong>Файл был изменён вне редактора</strong>
        <p>Чтобы не перезаписать правки из Блокнота, перечитайте актуальную версию с диска.</p>
        <div className="actions" style={{ marginTop: 6 }}>
          <Button kind="primary" icon={RefreshCw} busy={reloading} onClick={() => void reloadFromDisk()}>Перечитать с диска</Button>
          <Button kind="quiet" onClick={() => setExternalChanged(false)}>Скрыть</Button>
        </div>
      </Callout>}
      {notepadConfirm && <Callout tone="warn">
        <strong>Есть несохранённые изменения</strong>
        <p>Блокнот откроет сохранённую на диске версию файла, без текущих правок в этом окне.</p>
        <div className="actions" style={{ marginTop: 6 }}>
          <Button kind="primary" onClick={() => void launchNotepad(true)}>Открыть в Блокноте</Button>
          <Button kind="quiet" onClick={() => setNotepadConfirm(false)}>Отмена</Button>
        </div>
      </Callout>}
      <div className="list-editor-viewport">
        <VirtualListEditor
          editorRef={editorRef}
          label={listNames[id]}
          value={value}
          disabled={saving || reloading}
          onChange={next => { setDiscard(false); setNotepadConfirm(false); setValue(next); }}
        />
      </div>
      <div className="editor-meta">
        <span className="editor-meta-stats">
          Записей: {metrics.entries.toLocaleString('ru-RU')} · Строк: {metrics.lines.toLocaleString('ru-RU')} · {formatBytes(metrics.bytes)} · {encoding}
        </span>
        <div className="actions">
          {defaults !== undefined && <Button kind="quiet" icon={RotateCcw} onClick={() => setValue(defaults)}>Стандартный список</Button>}
          <IconButton
            kind="quiet"
            icon={expanded ? Minimize2 : Maximize2}
            label={expanded ? 'Обычный размер редактора' : 'Развернуть редактор'}
            onClick={() => setExpanded(v => !v)}
          />
        </div>
      </div>
      {discard && <p className="field-error" role="status">Изменения списка будут потеряны.</p>}
      {error && <p className="field-error" role="status">{error}</p>}
    </div>
    <footer className="dialog-actions dialog-actions-split">
      <div className="actions">
        <Button kind="secondary" icon={ExternalLink} disabled={saving} onClick={() => void launchNotepad(false)}>
          Открыть в Блокноте
        </Button>
      </div>
      <div className="actions">
        <Button disabled={saving} onClick={() => !dirty ? close() : setDiscard(true)}>Отмена</Button>
        {discard ? <Button kind="danger" onClick={close}>Не сохранять</Button>
          : <Button kind="primary" busy={saving} disabled={saving || !dirty || (id === 'targets' && metrics.entries === 0)}
            onClick={() => void submit()}>Сохранить</Button>}
      </div>
    </footer>
  </div>;
}

export async function editList(workspace: Workspace, id: ListId) {
  let dismiss = () => true;
  let opened: OpenedListDocument;

  try {
    if (workspace.openList) {
      opened = await workspace.openList(id);
    } else {
      const content = workspace.readList ? await workspace.readList(id) : workspace.state.lists[id];
      opened = {
        supported: true,
        tooLarge: false,
        revision: '',
        byteLength: new TextEncoder().encode(content).length,
        encoding: 'UTF-8',
        content,
      };
    }
  } catch (error) {
    workspace.notify(error instanceof Error ? error.message : 'Не удалось открыть список.', 'error');
    return;
  }

  if (!opened.supported || opened.tooLarge) {
    workspace.dialog({
      title: listNames[id],
      description: opened.message || (opened.unsupportedEncoding
        ? 'Кодировка файла не поддерживается встроенным редактором.'
        : 'Файл превышает безопасный размер для встроенного редактора.'),
      body: close => <>
        <div className="dialog-content">
          <p>
            Размер файла: <strong>{formatBytes(opened.byteLength)}</strong> ({opened.encoding}).
            {opened.unsupportedEncoding
              ? ' Чтобы избежать повреждения символов, отредактируйте файл в системном Блокноте.'
              : ' Вы можете отредактировать его в системном Блокноте.'}
          </p>
        </div>
        <footer className="dialog-actions">
          <Button onClick={close}>Закрыть</Button>
          {workspace.openListInNotepad && <Button kind="primary" icon={ExternalLink} onClick={() => {
            close();
            void workspace.openListInNotepad!(id).catch(err => {
              workspace.notify(err instanceof Error ? err.message : 'Не удалось открыть файл в Блокноте.', 'error');
            });
          }}>Открыть в Блокноте</Button>}
        </footer>
      </>,
    });
    return;
  }

  workspace.dialog({
    title: listNames[id],
    wide: true,
    dismiss: () => dismiss(),
    description: id === 'hosts' && workspace.preview ? 'Используется демонстрационная копия файла hosts.'
      : 'Одна запись на строку. # — комментарий · Ctrl+F — поиск · Ctrl+S — сохранить.',
    body: close => <ListEditor
      id={id}
      initialDoc={opened}
      workspace={workspace}
      close={close}
      setDismiss={next => { dismiss = next; }}
      save={async (value, baseline, revision) => {
        if (workspace.writeList) {
          const result = await workspace.writeList(id, value, baseline, revision);
          if (result?.restartRequired) {
            window.setTimeout(() => promptRestartZapret(workspace, 'Список сохранён. Чтобы изменения применились к текущему соединению, перезапустите Zapret.'), 0);
          }
          return result;
        }
        workspace.dispatch({ operation: 'saveList', payload: { id, value } });
      }}
    />,
  });
}
