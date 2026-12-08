import { RotateCcw } from 'lucide-react';
import { useLayoutEffect, useState } from 'react';
import type { RestartRequiredResponse } from './contract';
import { defaultIpSet, defaultTargets, listNames } from './demo';
import type { ListId } from './model';
import { Button } from './ui/primitives';
import { TextLines } from './pages/form-parts';
import { promptRestartZapret } from './workspace';
import type { Workspace } from './workspace';

function ListEditor({ id, initial, preview, close, save, setDismiss }: {
  id: ListId; initial: string; preview: boolean; close: () => void; save: (value: string) => void | Promise<RestartRequiredResponse | void>;
  setDismiss: (dismiss: () => boolean) => void;
}) {
  const [value, setValue] = useState(initial);
  const [discard, setDiscard] = useState(false);
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState('');
  const count = value.split(/\r?\n/).filter(line => line.trim() && !line.trim().startsWith('#')).length;
  const defaults = !preview ? undefined : id === 'targets' ? defaultTargets.join('\n') : id === 'ipset' ? defaultIpSet : undefined;
  async function submit() {
    setSaving(true);
    setError('');
    try { await save(value); close(); }
    catch (error) { setError(error instanceof Error ? error.message : 'Не удалось сохранить список.'); }
    finally { setSaving(false); }
  }
  useLayoutEffect(() => {
    setDismiss(() => {
      if (saving) return false;
      if (value === initial) return true;
      setDiscard(true);
      return false;
    });
  }, [value, initial, saving, setDismiss]);
  return <>
    <div className="editor-body">
      <TextLines className="list-editor-scroll" label={listNames[id]} value={value}
        onChange={next => { setDiscard(false); setValue(next); }} />
      <div className="editor-meta">
        <span>Записей: {count}</span>
        {defaults !== undefined && <Button kind="quiet" icon={RotateCcw} onClick={() => setValue(defaults)}>Стандартный список</Button>}
      </div>
      {discard && <p className="field-error" role="status">Изменения списка будут потеряны.</p>}
      {error && <p className="field-error" role="status">{error}</p>}
    </div>
    <footer className="dialog-actions">
      <Button disabled={saving} onClick={() => value === initial ? close() : setDiscard(true)}>Отмена</Button>
      {discard ? <Button kind="danger" onClick={close}>Не сохранять</Button>
        : <Button kind="primary" busy={saving} disabled={saving || value === initial || id === 'targets' && !count}
          onClick={() => void submit()}>Сохранить</Button>}
    </footer>
  </>;
}

export async function editList(workspace: Workspace, id: ListId) {
  let dismiss = () => true;
  let initial: string;
  try { initial = workspace.readList ? await workspace.readList(id) : workspace.state.lists[id]; }
  catch (error) {
    workspace.notify(error instanceof Error ? error.message : 'Не удалось открыть список.', 'error');
    return;
  }
  workspace.dialog({
    title: listNames[id], wide: true,
    dismiss: () => dismiss(),
    description: id === 'hosts' && workspace.preview ? 'Используется демонстрационная копия файла hosts.'
      : 'Одна запись на строку. Начните строку с # для комментария.',
    body: close => <ListEditor id={id} initial={initial} preview={workspace.preview} close={close} setDismiss={next => { dismiss = next; }}
      save={async value => {
        if (workspace.writeList) {
          const result = await workspace.writeList(id, value, initial);
          if (result?.restartRequired) {
            window.setTimeout(() => promptRestartZapret(workspace, 'Список сохранён. Чтобы изменения применились к текущему соединению, перезапустите Zapret.'), 0);
          }
          return result;
        }
        workspace.dispatch({ operation: 'saveList', payload: { id, value } });
      }} />,
  });
}
