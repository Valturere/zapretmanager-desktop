import { RotateCcw } from 'lucide-react';
import { useLayoutEffect, useState } from 'react';
import { defaultIpSet, defaultTargets, listNames } from './demo';
import type { ListId } from './model';
import { Button } from './ui/primitives';
import { TextLines } from './pages/form-parts';
import type { Workspace } from './workspace';

function ListEditor({ id, initial, close, save, setDismiss }: {
  id: ListId; initial: string; close: () => void; save: (value: string) => void;
  setDismiss: (dismiss: () => boolean) => void;
}) {
  const [value, setValue] = useState(initial);
  const [discard, setDiscard] = useState(false);
  const count = value.split(/\r?\n/).filter(line => line.trim() && !line.trim().startsWith('#')).length;
  const defaults = id === 'targets' ? defaultTargets.join('\n') : id === 'ipset' ? defaultIpSet : undefined;
  useLayoutEffect(() => {
    setDismiss(() => {
      if (value === initial) return true;
      setDiscard(true);
      return false;
    });
  }, [value, initial, setDismiss]);
  return <>
    <div className="editor-body">
      <TextLines className="list-editor-scroll" label={listNames[id]} value={value}
        onChange={next => { setDiscard(false); setValue(next); }} />
      <div className="editor-meta">
        <span>Записей: {count}</span>
        {defaults !== undefined && <Button kind="quiet" icon={RotateCcw} onClick={() => setValue(defaults)}>Стандартный список</Button>}
      </div>
      {discard && <p className="field-error" role="status">Изменения списка будут потеряны.</p>}
    </div>
    <footer className="dialog-actions">
      <Button onClick={() => value === initial ? close() : setDiscard(true)}>Отмена</Button>
      {discard ? <Button kind="danger" onClick={close}>Не сохранять</Button>
        : <Button kind="primary" disabled={value === initial || id === 'targets' && !count}
          onClick={() => { save(value); close(); }}>Сохранить</Button>}
    </footer>
  </>;
}

export function editList(workspace: Workspace, id: ListId) {
  let dismiss = () => true;
  workspace.dialog({
    title: listNames[id], wide: true,
    dismiss: () => dismiss(),
    description: id === 'hosts' ? 'Используется демонстрационная копия файла hosts.'
      : 'Одна запись на строку. Начните строку с # для комментария.',
    body: close => <ListEditor id={id} initial={workspace.state.lists[id]} close={close} setDismiss={next => { dismiss = next; }}
      save={value => workspace.dispatch({ operation: 'saveList', payload: { id, value } })} />,
  });
}
