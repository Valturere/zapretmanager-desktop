import { ArrowUpRight, CircleHelp, FileText, Github, Zap } from 'lucide-react';
import { useCallback, useEffect, useRef, useState } from 'react';
import type { LicensesResponse } from '../contract';
import { sendToHost } from '../contract';
import type { GeneralSettings, GeneralSettingsPatch, LinkId, Theme } from '../model';
import { MarkdownView } from '../ui/MarkdownView';
import { Button, Callout, PageHeader, Section, Setting, Switch } from '../ui/primitives';
import { ScrollArea } from '../ui/ScrollArea';
import { Select } from '../ui/Select';
import { useWorkspace } from '../workspace';
import type { Workspace } from '../workspace';

const thirdPartyProjects: { id: LinkId; name: string; role: string }[] = [
  { id: 'flowsealZapret', name: 'Flowseal/zapret-discord-youtube', role: 'Управляемая сборка Zapret' },
  { id: 'flowsealTelegram', name: 'Flowseal/tg-ws-proxy', role: 'Telegram Proxy' },
  { id: 'bolvanZapret', name: 'bol-van/zapret', role: 'Оригинальный проект Zapret' },
  { id: 'bolvanZapret2', name: 'bol-van/zapret2', role: 'Ядро второго поколения' },
  { id: 'windivert', name: 'basil00/WinDivert', role: 'Используемый upstream сетевой драйвер' },
  { id: 'hyperion', name: 'hyperion-cs/dpi-checkers', role: 'Набор целей проверки TCP 16–20' },
];

const previewLicensesFallback: LicensesResponse = {
  mit: [
    'MIT License',
    '',
    'Copyright (c) 2026 Valturere',
    '',
    'Permission is hereby granted, free of charge, to any person obtaining a copy',
    'of this software and associated documentation files (the "Software"), to deal',
    'in the Software without restriction, including without limitation the rights',
    'to use, copy, modify, merge, publish, distribute, sublicense, and/or sell',
    'copies of the Software, and to permit persons to whom the Software is',
    'furnished to do so, subject to the following conditions:',
    '',
    'The above copyright notice and this permission notice shall be included in all',
    'copies or substantial portions of the Software.',
    '',
    'THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR',
    'IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,',
    'FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE',
    'AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER',
    'LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,',
    'OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE',
    'SOFTWARE.',
  ].join('\n'),
  notices: [
    '# Сторонние компоненты и авторские уведомления',
    '',
    '**ZapretManager — независимый проект и не является официальной частью Flowseal или Zapret.**',
    '',
    '## Библиотеки в составе ZapretManager',
    '',
    '- **React и React DOM** — MIT License',
    '- **Lucide React** — ISC / MIT License',
    '- **Microsoft Edge WebView2 SDK** — Microsoft BSD-3-Clause License',
    '- **.NET 10 Runtime** — MIT License',
    '',
    '## Внешние проекты (загружаются отдельно)',
    '',
    '- [Flowseal/zapret-discord-youtube](https://github.com/Flowseal/zapret-discord-youtube) — MIT License',
    '- [Flowseal/tg-ws-proxy](https://github.com/Flowseal/tg-ws-proxy) — MIT License',
    '- [bol-van/zapret](https://github.com/bol-van/zapret) и [bol-van/zapret2](https://github.com/bol-van/zapret2) — MIT License',
    '- [basil00/WinDivert](https://github.com/basil00/WinDivert) — GNU LGPL v3.0 / GPL v2.0',
    '- [hyperion-cs/dpi-checkers](https://github.com/hyperion-cs/dpi-checkers) — Apache License 2.0',
  ].join('\n'),
};

function LicensesDialogBody({ workspace, close }: { workspace: Workspace; close: () => void }) {
  const [tab, setTab] = useState<'mit' | 'notices'>('mit');
  const [data, setData] = useState<LicensesResponse | null>(workspace.preview ? previewLicensesFallback : null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    if (workspace.preview || !workspace.readLicenses) return;
    let active = true;
    void workspace.readLicenses()
      .then(result => { if (active) setData(result); })
      .catch(err => { if (active) setError(err instanceof Error ? err.message : 'Не удалось прочитать встроенные лицензии.'); });
    return () => { active = false; };
  }, [workspace]);

  return <>
    <div className="dialog-content licenses-viewer">
      <div className="actions licenses-tabs" role="tablist" aria-label="Разделы лицензий">
        <Button role="tab" aria-selected={tab === 'mit'} kind={tab === 'mit' ? 'primary' : 'secondary'}
          onClick={() => setTab('mit')}>Лицензия MIT</Button>
        <Button role="tab" aria-selected={tab === 'notices'} kind={tab === 'notices' ? 'primary' : 'secondary'}
          onClick={() => setTab('notices')}>Сторонние компоненты</Button>
      </div>
      {error ? <p className="muted">{error}</p>
        : !data ? <p className="muted">Загрузка встроенных лицензий…</p>
          : <ScrollArea label={tab === 'mit' ? 'Лицензия MIT' : 'Сторонние компоненты'} className="report-scroll licenses-scroll">
            {tab === 'mit' ? <div className="md-doc mit-license-view">
              <div className="mit-header">
                <h3 className="md-h1">ZapretManager</h3>
                <p className="mit-copyright">Copyright (c) 2026 Valturere</p>
                <p className="md-p">
                  Разрешительная лицензия MIT позволяет свободно использовать, копировать, изменять и распространять программу при условии сохранения уведомления об авторских правах и текста лицензии. Программа предоставляется «как есть», без каких-либо гарантий.
                </p>
              </div>
              <pre className="md-code"><code>{data.mit}</code></pre>
            </div> : <MarkdownView content={data.notices} />}
          </ScrollArea>}
    </div>
    <footer className="dialog-actions">
      <Button icon={Github} onClick={() => sendToHost({ type: 'openLink', id: 'project' })}>GitHub</Button>
      <Button kind="primary" onClick={close}>Закрыть</Button>
    </footer>
  </>;
}

export function openLicenses(workspace: Workspace) {
  workspace.dialog({
    title: 'Лицензии и уведомления',
    description: 'Доступно без подключения к интернету (встроено в ZapretManager).',
    wide: true,
    body: close => <LicensesDialogBody workspace={workspace} close={close} />,
  });
}

export function about(workspace: Workspace) {
  const version = workspace.state.components.manager.installed || '2.0';
  workspace.dialog({
    title: 'О ZapretManager',
    description: workspace.preview ? 'ZapretManager 2.0 Preview · интерактивный прототип интерфейса.' : `Версия ${version}`,
    body: close => <>
      <div className="dialog-content about-dialog">
        <div className="about-content">
          <div className="app-brand-icon" aria-hidden><Zap size={21} strokeWidth={2} /></div>
          <div>
            <strong>ZapretManager {version}</strong>
            <p className="muted">React · TypeScript · WebView2 · .NET 10 · MIT License</p>
          </div>
        </div>
        <p className="about-disclaimer">
          ZapretManager — независимый проект и не является официальной частью Flowseal или Zapret.
        </p>
        <section className="about-projects" aria-label="Используемые проекты">
          <h3>Используемые проекты</h3>
          <ul>
            {thirdPartyProjects.map(project => <li key={project.id}>
              <div>
                <strong>{project.name}</strong>
                <span>{project.role}</span>
              </div>
              <Button kind="quiet" icon={ArrowUpRight} aria-label={`Открыть ${project.name}`}
                onClick={() => sendToHost({ type: 'openLink', id: project.id })}>Открыть</Button>
            </li>)}
          </ul>
        </section>
      </div>
      <footer className="dialog-actions">
        <Button icon={Github} onClick={() => sendToHost({ type: 'openLink', id: 'project' })}>GitHub</Button>
        <Button icon={FileText} onClick={() => openLicenses(workspace)}>Лицензии</Button>
        <Button kind="primary" onClick={close}>Закрыть</Button>
      </footer>
    </>,
  });
}

const behavior = [
  { field: 'startup', label: 'Автозапуск с Windows', hint: 'Открывать менеджер в фоне при входе в систему.' },
  { field: 'closeToTray', label: 'Закрытие в трей', hint: 'Сохранять приложение в области уведомлений после закрытия окна.' },
  { field: 'minimizeToTray', label: 'Сворачивание в трей', hint: 'Убирать окно с панели задач при сворачивании.' },
] as const;

export function Settings() {
  const ctx = useWorkspace();
  const { state, dispatch } = ctx;
  const [optimistic, setOptimistic] = useState<GeneralSettingsPatch>({});
  const [saveError, setSaveError] = useState<string | null>(null);
  const [failedPatch, setFailedPatch] = useState<GeneralSettingsPatch | null>(null);
  const queuedPatchRef = useRef<GeneralSettingsPatch>({});
  const inFlightRef = useRef(false);
  const mountedRef = useRef(true);
  const activePromiseRef = useRef<Promise<void>>(Promise.resolve());

  useEffect(() => {
    mountedRef.current = true;
    return () => { mountedRef.current = false; };
  }, []);

  const view: GeneralSettings = { ...state.general, ...optimistic };

  const drainQueue = useCallback(async () => {
    if (inFlightRef.current) return;
    inFlightRef.current = true;
    try {
      while (Object.keys(queuedPatchRef.current).length > 0) {
        const patch = queuedPatchRef.current;
        queuedPatchRef.current = {};
        try {
          if (ctx.preview || !ctx.invoke) {
            dispatch({ operation: 'saveGeneral', payload: patch });
          } else {
            await ctx.invoke({ operation: 'saveGeneral', payload: patch });
          }
          if (mountedRef.current) {
            setSaveError(null);
            setFailedPatch(null);
            setOptimistic(current => {
              const next = { ...current };
              for (const key of Object.keys(patch) as (keyof GeneralSettings)[]) {
                if (next[key] === patch[key]) delete next[key];
              }
              return next;
            });
          }
        } catch (err) {
          const message = err instanceof Error ? err.message : 'Не удалось сохранить настройки.';
          if (mountedRef.current) {
            setSaveError(message);
            setFailedPatch(patch);
            setOptimistic(current => {
              const next = { ...current };
              for (const key of Object.keys(patch) as (keyof GeneralSettings)[]) {
                if (next[key] === patch[key]) delete next[key];
              }
              return next;
            });
          }
        }
      }
    } finally {
      inFlightRef.current = false;
    }
  }, [ctx, dispatch]);

  useEffect(() => {
    ctx.registerDirty(false);
    ctx.registerFlush(async () => { await activePromiseRef.current; });
    return () => { ctx.registerFlush(null); };
  }, [ctx]);

  function updateField<K extends keyof GeneralSettings>(field: K, value: GeneralSettings[K]) {
    setSaveError(null);
    setFailedPatch(null);
    setOptimistic(current => ({ ...current, [field]: value }));
    queuedPatchRef.current = { ...queuedPatchRef.current, [field]: value };
    activePromiseRef.current = drainQueue();
  }

  function retryFailed() {
    if (!failedPatch) return;
    const retryPatch = failedPatch;
    setFailedPatch(null);
    setSaveError(null);
    setOptimistic(current => ({ ...current, ...retryPatch }));
    queuedPatchRef.current = { ...queuedPatchRef.current, ...retryPatch };
    activePromiseRef.current = drainQueue();
  }

  return <div className="page settings-page">
    <PageHeader title="Настройки" description="Оформление, поведение окна и параметры обновлений.">
      <Button icon={CircleHelp} onClick={() => about(ctx)}>О программе</Button>
    </PageHeader>
    {saveError && <Callout tone="error">
      <strong>Не удалось сохранить настройки</strong>
      <p>{saveError}</p>
      {failedPatch && <Button kind="quiet" onClick={retryFailed}>Повторить</Button>}
    </Callout>}
    <Section title="Оформление">
      <Setting label="Тема" hint="Сохраняется и применяется сразу.">
        <Select label="Тема" value={view.theme} options={[
          { value: 'system', label: 'Как в системе' }, { value: 'dark', label: 'Тёмная' }, { value: 'light', label: 'Светлая' },
        ]} onChange={value => updateField('theme', value as Theme)} />
      </Setting>
    </Section>
    <Section title="Запуск и окно" hint={ctx.preview ? 'Демонстрационные настройки Windows и системного трея.' : 'Изменения сохраняются автоматически.'}>
      {behavior.map(({ field, label, hint }) => <Setting key={field} label={label} hint={hint}>
        <Switch label={label} checked={view[field]} onChange={value => updateField(field, value)} />
      </Setting>)}
    </Section>
    <Section title="Обновления">
      <Setting label="Автоматически проверять обновления" hint="Проверяет обновления при первом запуске после включения Windows и по интервалу.">
        <Switch label="Автоматически проверять обновления" checked={view.updates}
          onChange={value => updateField('updates', value)} />
      </Setting>
      <Setting label="Интервал проверки"><Select label="Интервал проверки" value={view.interval} disabled={!view.updates}
        options={[
          ...(ctx.preview ? [{ value: '30m', label: 'Каждые 30 минут' }] : []),
          { value: '1h', label: 'Каждый час' }, { value: '2h', label: 'Каждые 2 часа' },
          { value: '6h', label: 'Каждые 6 часов' }, { value: '12h', label: 'Каждые 12 часов' }, { value: '24h', label: 'Раз в день' },
          ...(ctx.preview ? [{ value: '7d', label: 'Раз в неделю' }] : []),
        ]} onChange={value => updateField('interval', value)} /></Setting>
      <Setting label="Канал обновлений Zapret"><Select label="Канал обновлений Zapret" value={view.channel}
        options={[{ value: 'stable', label: 'Стабильный' }, { value: 'preview', label: 'Предварительный' }]}
        onChange={value => updateField('channel', value as GeneralSettings['channel'])} /></Setting>
    </Section>
    <Section title="Приложение" hint={ctx.preview ? 'ZapretManager 2.0 Preview' : undefined}>
      <Setting label="Исходный код и лицензии"><div className="actions">
        <Button icon={Github} onClick={() => sendToHost({ type: 'openLink', id: 'project' })}>GitHub</Button>
        <Button icon={FileText} onClick={() => openLicenses(ctx)}>Лицензии</Button>
      </div></Setting>
    </Section>
  </div>;
}
