import { ArrowDownToLine, ArrowUpRight, Box, FolderOpen, RotateCw, Send, Shield, Zap } from 'lucide-react';
import { useState } from 'react';
import type { ComponentAction } from '../contract';
import { sendToHost } from '../contract';
import { componentNames } from '../demo';
import type { ComponentId } from '../model';
import { Button, Input, PageHeader, Status } from '../ui/primitives';
import { Select } from '../ui/Select';
import { confirm, openReport, useWorkspace } from '../workspace';

const ids = ['zapret', 'telegram', 'manager'] as const;
const icons = { zapret: Shield, telegram: Send, manager: Zap };
const actions: Record<Exclude<ComponentAction, 'attach'>, string> = {
  install: 'Установить', update: 'Обновить', reinstall: 'Переустановить', rollback: 'Откатить', remove: 'Удалить',
};
const subtitles = { zapret: 'Управление сетевыми профилями', telegram: 'Локальный прокси для Telegram', manager: 'Настольное приложение' };

function AttachForm({ current, close, save }: { current: string; close: () => void; save: (value: string) => void }) {
  const [path, setPath] = useState('');
  const valid = /^(?:[a-z]:\\|\\\\)\S/i.test(path.trim());
  return <>
    <div className="dialog-content attach-form">
      <Input label="Путь установки" value={path} placeholder={current}
        onChange={event => setPath(event.target.value)} error={!!path && !valid && 'Укажите полный путь к папке Windows.'} />
      <Button icon={FolderOpen} onClick={() => setPath(current)}>Найти автоматически</Button>
    </div>
    <footer className="dialog-actions"><Button onClick={close}>Отмена</Button>
      <Button kind="primary" disabled={!valid} onClick={() => { save(path.trim()); close(); }}>Подключить</Button></footer>
  </>;
}

export function Components() {
  const ctx = useWorkspace();
  const { state, dispatch } = ctx;
  const actual = state.components.zapret.installed;
  const [generation, setGeneration] = useState(actual?.startsWith('2.') ? '2' : '1');
  const versions = { '1': '1.10.4', '2': '2.0.0' } as const;
  const previewVersion = versions[generation as keyof typeof versions];
  const busy = !!state.operation;

  function perform(id: ComponentId, action: ComponentAction, version?: string) {
    const { installed, previous } = state.components[id];
    if (action === 'attach') {
      ctx.dialog({
        title: `Подключить папку · ${componentNames[id]}`, description: 'Введите демонстрационный путь или подставьте пример найденной папки.',
        body: close => <AttachForm current={state.components[id].path} close={close}
          save={path => dispatch({ operation: 'component', payload: { id, action, path, version } })} />,
      });
      return;
    }
    const title = actions[action] + ' ' + componentNames[id] + '?';
    const crossing = id === 'zapret' && !!installed && !!version && installed[0] !== version[0];
    let description = `${componentNames[id]} ${version ?? state.components[id].available}. Действие выполняется в демонстрации.`;
    if (crossing) description = `Переход с ${installed} на ${version} меняет поколение профилей. Будет создана демонстрационная резервная копия, доступная через «Откатить».`;
    if (action === 'remove') description = 'Компонент будет удалён из демонстрационного состояния. Его можно установить снова.';
    if (action === 'rollback') description = `Будет восстановлена резервная версия ${previous}. Текущая версия останется доступна для обратного отката.`;
    confirm(ctx, crossing ? 'Сменить поколение Zapret?' : title, description, crossing ? 'Сменить поколение' : actions[action], () => {
      dispatch({ operation: 'component', payload: { id, action, version } });
      if (id === 'zapret' && action === 'rollback' && previous) setGeneration(previous.startsWith('2.') ? '2' : '1');
    }, action === 'remove');
  }

  return <div className="page components-page">
    <PageHeader title="Компоненты" description="Версии, установка и обслуживание компонентов ZapretManager.">
      <Button icon={RotateCw} busy={state.operation === 'Проверка обновлений'} disabled={busy}
        onClick={() => dispatch({ operation: 'checkUpdates', payload: {} })}>Проверить обновления</Button>
    </PageHeader>
    <section className="component-list" aria-label="Установленные компоненты">
      {ids.map(id => {
        const info = state.components[id];
        const Icon = icons[id];
        const available = id === 'zapret' ? previewVersion : info.available;
        const action = !info.installed ? 'install' : info.installed !== available ? 'update' : 'reinstall';
        const crossing = id === 'zapret' && !!info.installed && info.installed[0] !== available[0];
        return <article className="component-entry" key={id}>
          <div className="component-heading">
            <div className="service-icon"><Icon size={20} aria-hidden /></div>
            <div className="component-name"><h2>{componentNames[id]}</h2><p>{subtitles[id]}</p></div>
            <Status tone={!info.installed ? 'muted' : action === 'update' ? 'warn' : 'ok'}>
              {!info.installed ? 'Не установлен' : crossing ? 'Другое поколение' : action === 'update' ? 'Есть обновление' : 'Актуален'}
            </Status>
            <div className="actions">
              <Button icon={action === 'reinstall' ? RotateCw : ArrowDownToLine} kind={action === 'reinstall' ? 'secondary' : 'primary'}
                disabled={busy} onClick={() => perform(id, action, available)}>{crossing ? 'Сменить поколение' : actions[action]}</Button>
              <Select label={'Управление · ' + componentNames[id]} value="more" disabled={busy} options={[
                { value: 'more', label: 'Ещё', disabled: true }, { value: 'attach', label: 'Подключить папку' },
                { value: 'autodetect', label: 'Найти автоматически' }, { value: 'folder', label: 'Открыть папку', disabled: !info.installed },
                { value: 'releases', label: 'Релизы на GitHub' }, { value: 'rollback', label: 'Откатить', disabled: !info.previous },
                { value: 'remove', label: 'Удалить', disabled: !info.installed },
              ]} onChange={value => {
                if (value === 'autodetect') {
                  confirm(ctx, 'Найдена демонстрационная папка', info.path, 'Подключить', () =>
                    dispatch({ operation: 'component', payload: { id, action: 'attach', path: info.path, version: info.installed ?? available } }));
                } else if (value === 'folder') openReport(ctx, 'Папка · ' + componentNames[id], info.path);
                else if (value === 'releases') sendToHost({ type: 'openLink', id });
                else perform(id, value as ComponentAction, value === 'attach' ? info.installed ?? available : undefined);
              }} />
            </div>
          </div>
          <dl className="component-facts">
            <div><dt>Установлено</dt><dd className="mono">{info.installed ?? '—'}</dd></div>
            <div><dt>Доступно</dt><dd className="mono">{available}</dd></div>
            <div className="component-path"><dt>Путь установки</dt><dd className="mono" title={info.path}>{info.installed ? info.path : '—'}</dd></div>
          </dl>
          {id === 'zapret' && <div className="component-extra">
            <div><Box size={16} aria-hidden /><span>Поколение Zapret</span></div>
            <Select label="Поколение Zapret" value={generation} options={[
              { value: '1', label: 'Zapret 1.x · winws.exe' }, { value: '2', label: 'Zapret 2.x · winws2.exe / Lua' },
            ]} onChange={setGeneration} />
            <Button icon={ArrowUpRight} kind="quiet" onClick={() => sendToHost({ type: 'openLink', id: 'zapret' })}>Релизы</Button>
          </div>}
        </article>;
      })}
    </section>
  </div>;
}
