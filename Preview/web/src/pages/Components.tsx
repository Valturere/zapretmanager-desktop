import { ArrowDownToLine, FlaskConical, FolderOpen, RotateCw, Send, Shield, Zap } from 'lucide-react';
import { useState } from 'react';
import type { ReactNode } from 'react';
import type { ComponentAction, ZapretAction } from '../contract';
import { sendToHost } from '../contract';
import { componentNames } from '../demo';
import { connectedBuilds } from '../demo-releases';
import type { CatalogMode, ComponentId, Tone } from '../model';
import { isNewer, releaseOrder } from '../releases';
import { Button, Input, PageHeader, Setting, Status } from '../ui/primitives';
import { Select } from '../ui/Select';
import { confirm, openReport, useWorkspace } from '../workspace';
import type { Workspace } from '../workspace';
import { openReleasePicker, releaseNotes } from './ReleasePicker';

const icons = { zapret: Shield, telegram: Send, manager: Zap };
const actions = { install: 'Установить', update: 'Обновить', reinstall: 'Переустановить', rollback: 'Откатить', remove: 'Удалить' };
const subtitles = { zapret: 'Управление сетевыми профилями', telegram: 'Локальный прокси для Telegram', manager: 'Настольное приложение' };
const catalogs: { value: CatalogMode; label: string }[] = [
  { value: 'default', label: 'Обычный каталог' },
  { value: 'new-release', label: 'Появился новый релиз' },
  { value: 'load-error', label: 'Ошибка получения каталога' },
  { value: 'empty', label: 'Пустой каталог' },
  { value: 'install-error', label: 'Сбой установки' },
];

function AttachForm({ examples, close, save }: { examples: string[]; close: () => void; save: (value: string) => void }) {
  const [path, setPath] = useState('');
  const valid = /^(?:[a-z]:\\|\\\\)\S/i.test(path.trim());
  return <>
    <div className="dialog-content attach-form attach-grid">
      <Input label="Путь установки" value={path} placeholder={examples[0]}
        onChange={event => setPath(event.target.value)} error={!!path && !valid && 'Укажите полный путь к папке Windows.'} />
      {examples.length === 1 ? <Button icon={FolderOpen} onClick={() => setPath(examples[0])}>Найти автоматически</Button>
        : <Select label="Демонстрационная папка" value={examples.includes(path) ? path : 'example'}
          options={[{ value: 'example', label: 'Выбрать пример папки', disabled: true }, ...examples.map(value => ({ value, label: value }))]}
          onChange={setPath} />}
    </div>
    <footer className="dialog-actions"><Button onClick={close}>Отмена</Button>
      <Button kind="primary" disabled={!valid} onClick={() => { save(path.trim()); close(); }}>Подключить</Button></footer>
  </>;
}

function attach(ctx: Workspace, id: ComponentId, examples: string[], save: (path: string) => void) {
  ctx.dialog({
    title: `Подключить папку · ${componentNames[id]}`, description: 'Введите демонстрационный путь или выберите существующий пример.',
    body: close => <AttachForm examples={examples} close={close} save={save} />,
  });
}

function ComponentEntry({ id, installed, available, path, status, tone, engine, children }: {
  id: ComponentId; installed?: string | null; available?: string | null; path?: string; status: string;
  tone: Tone; engine?: string; children: ReactNode;
}) {
  const Icon = icons[id];
  return <article className="component-entry" aria-labelledby={'component-' + id}>
    <div className="component-heading">
      <div className="service-icon"><Icon size={20} aria-hidden /></div>
      <div className="component-name"><h2 id={'component-' + id}>{componentNames[id]}</h2><p>{subtitles[id]}</p></div>
      <Status tone={tone}>{status}</Status>
      <div className="actions">{children}</div>
    </div>
    <dl className="component-facts">
      <div><dt>Установлено</dt><dd className="mono">{installed ?? '—'}</dd></div>
      <div><dt>Доступно</dt><dd className="mono">{available ?? '—'}</dd></div>
      {engine && <div><dt>Ядро</dt><dd className="mono">{engine}</dd></div>}
      <div className="component-path"><dt>Путь установки</dt><dd className="mono" title={path}>{installed ? path : '—'}</dd></div>
    </dl>
  </article>;
}

function ZapretEntry({ ctx }: { ctx: Workspace }) {
  const { dispatch, state } = ctx;
  const { installation, available, backup } = state.components.zapret;
  const busy = !!state.operation;
  const order = installation && available ? releaseOrder(available, installation.version) : null;
  const hasUpdate = !!(available?.compatibility.supported && (order ?? 0) > 0);
  const action = !installation ? 'install' : hasUpdate ? 'update' : 'reinstall';
  const run = (request: ZapretAction) => dispatch({ operation: 'zapretVersion', payload: request });
  function manage(value: string) {
    if (value === 'attach') {
      if (ctx.preview) attach(ctx, 'zapret', connectedBuilds.map(build => build.path), path => run({ action: 'attach', path }));
      else run({ action: 'attach' });
    }
    else if (value === 'folder' && installation) openReport(ctx, 'Папка · Zapret', installation.path);
    else if (value === 'releases') sendToHost({ type: 'openLink', id: 'zapret' });
    else if (value === 'rollback' && backup) confirm(ctx, 'Восстановить резервную копию?',
      `Локальная копия Zapret ${backup.version} · ${backup.engine.executable}. Профили будут восстановлены вместе с копией.`,
      'Откатить', () => run({ action: 'rollback' }));
    else if (value === 'remove') confirm(ctx, 'Удалить Zapret?',
      'Демонстрационная установка и её резервная копия будут удалены.', 'Удалить', () => run({ action: 'remove' }), true);
  }
  function primary() {
    const version = action === 'reinstall' ? installation?.version : available?.version;
    const details = action !== 'reinstall' && available ? releaseNotes(available, installation).join(' ') : '';
    confirm(ctx, `${actions[action]} Zapret ${version ?? ''}?`,
      details || (ctx.preview ? 'Операция применяется к демонстрационной сборке.' : 'Будет загружен официальный ZIP Flowseal.'),
      actions[action], () => run({ action }));
  }
  return <ComponentEntry id="zapret" installed={installation?.version} available={available?.version}
    path={installation?.path} engine={installation?.engine.executable}
    status={!installation ? 'Не установлен' : hasUpdate ? 'Есть обновление' : order == null ? 'Обновления не проверены' : 'Актуален'}
    tone={!installation ? 'muted' : hasUpdate || order == null ? 'warn' : 'ok'}>
    <Button icon={action === 'reinstall' ? RotateCw : ArrowDownToLine} kind={action === 'reinstall' ? 'secondary' : 'primary'}
      disabled={busy || (!available?.compatibility.supported && action !== 'reinstall')} onClick={primary}>{actions[action]}</Button>
    <Button disabled={busy} onClick={() => openReleasePicker(ctx)}>Выбрать версию</Button>
    <Select label="Управление · Zapret" value="more" disabled={busy} options={[
      { value: 'more', label: 'Ещё', disabled: true }, { value: 'attach', label: 'Подключить папку' },
      { value: 'folder', label: 'Открыть папку', disabled: !installation }, { value: 'releases', label: 'Релизы на GitHub' },
      { value: 'rollback', label: 'Откатить', disabled: !backup }, ...(ctx.preview ? [{ value: 'remove', label: 'Удалить', disabled: !installation }] : []),
    ]} onChange={manage} />
  </ComponentEntry>;
}

function OtherEntry({ ctx, id }: { ctx: Workspace; id: Exclude<ComponentId, 'zapret'> }) {
  const { state, dispatch, preview } = ctx;
  const info = state.components[id];
  const action = !info.installed ? 'install' : isNewer(info.available, info.installed) ? 'update' : 'reinstall';
  const liveTelegram = !preview && id === 'telegram';
  const run = (operation: ComponentAction, path?: string) => dispatch({ operation: 'component', payload: { id, action: operation, path } });
  function manage(value: string) {
    if (value === 'attach') {
      if (liveTelegram) run('attach');
      else attach(ctx, id, [info.path], path => run('attach', path));
    }
    else if (value === 'autodetect') confirm(ctx, 'Найдена демонстрационная папка', info.path, 'Подключить', () => run('attach', info.path));
    else if (value === 'folder') openReport(ctx, 'Папка · ' + componentNames[id], info.path);
    else if (value === 'releases') sendToHost({ type: 'openLink', id });
    else if (value === 'rollback' || value === 'remove') confirm(ctx, `${actions[value]} ${componentNames[id]}?`,
      value === 'rollback' ? (preview ? `Будет восстановлена версия ${info.previous}.` : 'Будет восстановлен EXE из резервной копии.')
        : 'Компонент будет удалён из демонстрационного состояния.',
      actions[value], () => run(value), value === 'remove');
  }
  return <ComponentEntry id={id} installed={info.installed} available={info.available || null} path={info.path}
    status={!info.installed ? 'Не установлен' : action === 'update' ? 'Есть обновление' : info.available ? 'Актуален' : 'Обновления не проверены'}
    tone={!info.installed ? 'muted' : action === 'update' ? 'warn' : 'ok'}>
    {preview || liveTelegram ? <><Button icon={action === 'reinstall' ? RotateCw : ArrowDownToLine} kind={action === 'reinstall' ? 'secondary' : 'primary'}
      disabled={!!state.operation || (liveTelegram && action === 'reinstall' && !info.available)}
      onClick={() => confirm(ctx, `${actions[action]} ${componentNames[id]}?`,
        preview ? `Версия ${action === 'reinstall' ? info.installed : info.available} в демонстрационной установке.`
          : 'Будет загружен официальный EXE Flowseal.',
        actions[action], () => run(action))}>{actions[action]}</Button>
    <Select label={'Управление · ' + componentNames[id]} value="more" disabled={!!state.operation} options={[
      { value: 'more', label: 'Ещё', disabled: true }, { value: 'attach', label: 'Подключить папку' },
      ...(preview ? [{ value: 'autodetect', label: 'Найти автоматически' }] : []),
      { value: 'folder', label: 'Открыть папку', disabled: !info.installed },
      { value: 'releases', label: 'Релизы на GitHub' }, { value: 'rollback', label: 'Откатить', disabled: !info.previous },
      ...(preview ? [{ value: 'remove', label: 'Удалить', disabled: !info.installed }] : []),
    ]} onChange={manage} />
      {liveTelegram && <Button disabled={!!state.operation} onClick={() => dispatch({ operation: 'checkUpdates', payload: { id } })}>Проверить</Button>}
    </> : <Button onClick={() => sendToHost({ type: 'openLink', id })}>Релизы на GitHub</Button>}
  </ComponentEntry>;
}

export function Components() {
  const ctx = useWorkspace();
  const { state, dispatch } = ctx;
  return <div className="page components-page">
    <PageHeader title="Компоненты" description="Версии, установка и обслуживание компонентов ZapretManager.">
      <Button icon={RotateCw} busy={state.operation === 'Проверка обновлений'} disabled={!!state.operation}
        onClick={() => dispatch({ operation: 'checkUpdates', payload: {} })}>Проверить обновления</Button>
    </PageHeader>
    <section className="component-list" aria-label="Компоненты">
      <ZapretEntry ctx={ctx} /><OtherEntry ctx={ctx} id="telegram" /><OtherEntry ctx={ctx} id="manager" />
    </section>
    {ctx.preview && <details className="catalog-demo">
      <summary><FlaskConical size={14} aria-hidden />Сценарии релизов Preview</summary>
      <Setting label="Демонстрационный каталог">
        <Select label="Демонстрационный каталог" value={state.catalogMode} options={catalogs} disabled={!!state.operation}
          onChange={value => dispatch({ operation: 'setDemoCatalog', payload: { mode: value as CatalogMode } })} />
      </Setting>
      <Setting label="Проверка уведомлений" hint="Автопроверка следует глобальным настройкам обновления.">
        <Button disabled={!!state.operation || !state.general.updates}
          onClick={() => dispatch({ operation: 'checkUpdates', payload: { automatic: true } })}>Имитировать автопроверку</Button>
      </Setting>
    </details>}
  </div>;
}
