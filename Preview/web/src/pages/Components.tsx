import { ArrowDownToLine, FlaskConical, FolderOpen, RotateCw, Send, Shield, Zap } from 'lucide-react';
import { useState } from 'react';
import type { ReactNode } from 'react';
import type { ComponentAction, MissingProfileResponse, ZapretAction } from '../contract';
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

function ReplacementProfileDialog({ info, close, confirmChoice }: {
  info: MissingProfileResponse;
  close: () => void;
  confirmChoice: (profile: string) => void;
}) {
  const [chosen, setChosen] = useState(info.availableProfiles[0] ?? '');
  return <>
    <div className="dialog-content" style={{ display: 'grid', gap: 12 }}>
      <p>Активный профиль <strong>{info.missingProfileName}</strong> отсутствует в версии <code>{info.targetVersion}</code>. Выберите профиль замены, на который нужно переключиться, или отмените операцию без изменений.</p>
      <Select label="Профиль замены" value={chosen}
        options={info.availableProfiles.map(file => ({ value: file, label: file.replace(/\.bat$/i, '') }))}
        onChange={setChosen} />
    </div>
    <footer className="dialog-actions">
      <Button onClick={close}>Отмена</Button>
      <Button kind="primary" disabled={!chosen} onClick={() => { close(); confirmChoice(chosen); }}>Продолжить с выбранным профилем</Button>
    </footer>
  </>;
}

export async function runZapretVersion(ctx: Workspace, request: ZapretAction) {
  if (ctx.preview || !ctx.invoke) {
    ctx.dispatch({ operation: 'zapretVersion', payload: request });
    return;
  }
  try {
    const response = await ctx.invoke<MissingProfileResponse | null>({ operation: 'zapretVersion', payload: request });
    if (response && response.missingProfile && Array.isArray(response.availableProfiles) && response.availableProfiles.length > 0) {
      ctx.dialog({
        title: `Профиль отсутствует в Zapret ${response.targetVersion}`,
        body: close => <ReplacementProfileDialog info={response} close={close} confirmChoice={replacementProfile => {
          if (request.action === 'manual') {
            void runZapretVersion(ctx, { ...request, replacementProfile });
          } else if (request.action === 'install' || request.action === 'update' || request.action === 'reinstall' || request.action === 'rollback') {
            void runZapretVersion(ctx, { ...request, replacementProfile });
          }
        }} />,
      });
    }
  } catch {
    // Notice already emitted by adapter.invoke
  }
}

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

function ComponentEntry({ id, installed, available, path, status, tone, engine, staleNote, children }: {
  id: ComponentId; installed?: string | null; available?: string | null; path?: string; status: string;
  tone: Tone; engine?: string; staleNote?: string | null; children: ReactNode;
}) {
  const Icon = icons[id];
  return <article className="component-entry" aria-labelledby={'component-' + id}>
    <div className="component-heading">
      <div className="service-icon"><Icon size={20} aria-hidden /></div>
      <div className="component-name"><h2 id={'component-' + id}>{componentNames[id]}</h2><p>{staleNote || subtitles[id]}</p></div>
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
  const { installation, available, backup, updateAvailable, comparisonStatus, checkError, isStale } = state.components.zapret;
  const busy = !!state.operation;
  const order = installation && available ? releaseOrder(available, installation.version) : null;
  const hasUpdate = updateAvailable !== undefined
    ? updateAvailable
    : !!(available?.compatibility.supported && (order ?? 0) > 0);
  const action = !installation ? 'install' : hasUpdate ? 'update' : 'reinstall';
  const statusLabel = !installation ? 'Не установлен'
    : comparisonStatus === 'incompatible' ? 'Нет сборки Windows'
      : comparisonStatus === 'error' ? 'Ошибка проверки'
        : comparisonStatus === 'unknown' ? 'Версия не определена'
          : hasUpdate ? 'Есть обновление'
            : comparisonStatus === 'unchecked' || (comparisonStatus === undefined && order == null) ? 'Обновления не проверены'
              : 'Актуален';
  const statusTone: Tone = !installation ? 'muted'
    : hasUpdate || comparisonStatus === 'incompatible' || comparisonStatus === 'error' || comparisonStatus === 'unknown' || comparisonStatus === 'unchecked' || (comparisonStatus === undefined && order == null) ? 'warn'
      : 'ok';
  const staleNote = checkError && hasUpdate
    ? `Показаны ранее сохранённые данные (ошибка обновления: ${checkError})`
    : checkError && comparisonStatus === 'error'
      ? `Не удалось проверить обновления: ${checkError}`
      : comparisonStatus === 'incompatible' && checkError
        ? checkError
        : isStale && available
          ? 'Данные о релизе могут быть устаревшими — проверьте обновления'
          : null;
  const run = (request: ZapretAction) => { void runZapretVersion(ctx, request); };
  function removeZapret() {
    if (ctx.preview) {
      confirm(ctx, 'Удалить Zapret?', 'Демонстрационная установка и её резервная копия будут удалены.', 'Удалить', () => run({ action: 'remove' }), true);
      return;
    }
    ctx.dialog({
      title: 'Удалить Zapret?',
      description: 'Служба Windows (если установлена) и запущенные процессы Zapret будут остановлены. Выберите, нужно ли сохранить пользовательские списки.',
      body: close => <footer className="dialog-actions">
        <Button onClick={close}>Отмена</Button>
        <Button onClick={() => { close(); run({ action: 'remove', keepUserData: true }); }}>Сохранить мои списки</Button>
        <Button kind="danger" onClick={() => { close(); run({ action: 'remove', keepUserData: false }); }}>Удалить полностью</Button>
      </footer>,
    });
  }
  function manage(value: string) {
    if (value === 'attach') {
      if (ctx.preview) attach(ctx, 'zapret', connectedBuilds.map(build => build.path), path => run({ action: 'attach', path }));
      else run({ action: 'attach' });
    }
    else if (value === 'discover') run({ action: 'discover' });
    else if (value === 'folder' && installation) {
      if (ctx.preview) openReport(ctx, 'Папка · Zapret', installation.path);
      else dispatch({ operation: 'openFolder', payload: { id: 'zapret' } });
    }
    else if (value === 'releases') sendToHost({ type: 'openLink', id: 'zapret' });
    else if (value === 'rollback' && backup) confirm(ctx, 'Восстановить резервную копию?',
      `Локальная копия Zapret ${backup.version} · ${backup.engine.executable}. Рабочее состояние и пользовательские списки будут сохранены.`,
      'Откатить', () => run({ action: 'rollback' }));
    else if (value === 'remove') removeZapret();
  }
  function primary() {
    const version = action === 'reinstall' ? installation?.version : available?.version;
    const details = action !== 'reinstall' && available ? releaseNotes(available, installation).join(' ') : '';
    confirm(ctx, `${actions[action]} Zapret ${version ?? ''}?`,
      details || (ctx.preview ? 'Операция применяется к демонстрационной сборке.' : 'Будет загружен официальный ZIP Flowseal. Текущие настройки и списки будут сохранены.'),
      actions[action], () => run({ action }));
  }
  return <ComponentEntry id="zapret" installed={installation?.version} available={available?.version}
    path={installation?.path} engine={installation?.engine.executable}
    status={statusLabel}
    tone={statusTone}
    staleNote={staleNote}>
    <Button icon={action === 'reinstall' ? RotateCw : ArrowDownToLine} kind={action === 'reinstall' ? 'secondary' : 'primary'}
      disabled={busy || (!available?.compatibility.supported && action !== 'reinstall')} onClick={primary}>{actions[action]}</Button>
    <Button disabled={busy} onClick={() => openReleasePicker(ctx)}>Выбрать версию</Button>
    <Select label="Управление · Zapret" value="more" disabled={busy} options={[
      { value: 'more', label: 'Ещё', disabled: true },
      { value: 'attach', label: 'Подключить папку' },
      ...(!ctx.preview ? [{ value: 'discover', label: 'Найти автоматически' }] : []),
      { value: 'folder', label: 'Открыть папку', disabled: !installation },
      { value: 'releases', label: 'Релизы на GitHub' },
      { value: 'rollback', label: 'Откатить', disabled: !backup },
      { value: 'remove', label: 'Удалить', disabled: !installation },
    ]} onChange={manage} />
  </ComponentEntry>;
}

function OtherEntry({ ctx, id }: { ctx: Workspace; id: Exclude<ComponentId, 'zapret'> }) {
  const { state, dispatch, preview } = ctx;
  const info = state.components[id];
  const hasUpdate = info.updateAvailable !== undefined
    ? info.updateAvailable
    : !!(info.installed && info.available && isNewer(info.available, info.installed));
  const action = !info.installed ? 'install' : hasUpdate ? 'update' : 'reinstall';
  const liveTelegram = !preview && id === 'telegram';
  const liveManager = !preview && id === 'manager';
  const run = (operation: ComponentAction, path?: string) => dispatch({ operation: 'component', payload: { id, action: operation, path } });
  function manage(value: string) {
    if (value === 'attach') {
      if (liveTelegram) run('attach');
      else attach(ctx, id, [info.path], path => run('attach', path));
    }
    else if (value === 'autodetect') {
      if (preview) confirm(ctx, 'Найдена демонстрационная папка', info.path, 'Подключить', () => run('attach', info.path));
      else run('discover');
    }
    else if (value === 'folder') {
      if (preview) openReport(ctx, 'Папка · ' + componentNames[id], info.path);
      else dispatch({ operation: 'openFolder', payload: { id } });
    }
    else if (value === 'releases') sendToHost({ type: 'openLink', id });
    else if (value === 'rollback') confirm(ctx, `${actions.rollback} ${componentNames[id]}?`,
      preview ? `Будет восстановлена версия ${info.previous}.` : 'Будет восстановлен EXE из резервной копии. Если прокси работает, он перезапустится автоматически.',
      actions.rollback, () => run('rollback'));
    else if (value === 'remove') confirm(ctx,
      liveManager ? 'Удалить программу ZapretManager?' : `Удалить ${componentNames[id]}?`,
      liveManager
        ? 'Будут удалены настройки менеджера, автозапуск, временные файлы и сам исполняемый файл ZapretManager.exe. Установленный Zapret и ваши списки останутся на диске, если вы не удаляли их отдельно.'
        : (preview ? 'Компонент будет удалён из демонстрационного состояния.' : 'Процесс TG WS Proxy будет остановлен, а исполняемый файл и автозапуск удалены.'),
      liveManager ? 'Удалить программу' : 'Удалить', () => run('remove'), true);
  }
  const statusText = !info.installed ? 'Не установлен'
    : info.comparisonStatus === 'incompatible' ? 'Нет сборки Windows'
      : info.comparisonStatus === 'error' ? 'Ошибка проверки'
        : info.comparisonStatus === 'unknown' ? 'Версия не определена'
          : hasUpdate ? 'Есть обновление'
            : info.comparisonStatus === 'unchecked' ? 'Обновления не проверены'
              : info.available ? 'Актуален' : 'Обновления не проверены';
  const statusTone: Tone = !info.installed ? 'muted'
    : hasUpdate || info.comparisonStatus === 'incompatible' || info.comparisonStatus === 'error' || info.comparisonStatus === 'unknown' ? 'warn'
      : info.comparisonStatus === 'unchecked' ? 'muted'
        : info.available ? 'ok' : 'muted';
  const staleNote = info.checkError && hasUpdate
    ? `Показаны ранее сохранённые данные (ошибка обновления: ${info.checkError})`
    : info.checkError && (info.comparisonStatus === 'error' || info.comparisonStatus === 'incompatible')
      ? info.checkError
      : info.isStale && info.available
        ? 'Данные о релизе могут быть устаревшими — проверьте обновления'
        : null;
  return <ComponentEntry id={id} installed={info.installed} available={info.available || null} path={info.path}
    status={statusText} tone={statusTone} staleNote={staleNote}>
    {preview || liveTelegram ? <><Button icon={action === 'reinstall' ? RotateCw : ArrowDownToLine} kind={action === 'reinstall' ? 'secondary' : 'primary'}
      disabled={!!state.operation || (liveTelegram && action === 'reinstall' && !info.available)}
      onClick={() => confirm(ctx, `${actions[action]} ${componentNames[id]}?`,
        preview ? `Версия ${action === 'reinstall' ? info.installed : info.available} в демонстрационной установке.`
          : 'Будет загружен официальный EXE Flowseal. Конфигурация, Secret и рабочее состояние прокси будут сохранены.',
        actions[action], () => run(action))}>{actions[action]}</Button>
    <Select label={'Управление · ' + componentNames[id]} value="more" disabled={!!state.operation} options={[
      { value: 'more', label: 'Ещё', disabled: true }, { value: 'attach', label: 'Подключить папку' },
      { value: 'autodetect', label: 'Найти автоматически' },
      { value: 'folder', label: 'Открыть папку', disabled: !info.installed },
      { value: 'releases', label: 'Релизы на GitHub' }, { value: 'rollback', label: 'Откатить', disabled: !info.previous },
      { value: 'remove', label: 'Удалить', disabled: !info.installed },
    ]} onChange={manage} />
      {liveTelegram && <Button disabled={!!state.operation} onClick={() => dispatch({ operation: 'checkUpdates', payload: { id } })}>Проверить</Button>}
    </> : <>
      {hasUpdate && <Button icon={ArrowDownToLine} kind="primary" disabled={!!state.operation}
        onClick={() => confirm(ctx, `Обновить ZapretManager до ${info.available}?`,
          'Новая версия будет проверена по SHA-256 и запущена с проверкой готовности. При сбое выполнится автоматический откат. Работающий Zapret и TG WS Proxy не будут остановлены.',
          'Обновить', () => run('update'))}>Обновить</Button>}
      <Button disabled={!!state.operation} onClick={() => dispatch({ operation: 'checkUpdates', payload: { id } })}>Проверить</Button>
      <Select label="Управление · ZapretManager" value="more" disabled={!!state.operation} options={[
        { value: 'more', label: 'Ещё', disabled: true },
        { value: 'folder', label: 'Открыть папку' },
        { value: 'releases', label: 'Релизы на GitHub' },
        { value: 'remove', label: 'Удалить программу' },
      ]} onChange={manage} />
    </>}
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
