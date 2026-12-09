import { ArrowUpRight, CircleHelp, FileText, Github, Zap } from 'lucide-react';
import { useEffect, useState } from 'react';
import type { LicensesResponse } from '../contract';
import { sendToHost } from '../contract';
import type { GeneralSettings, LinkId, Theme } from '../model';
import { Button, PageHeader, Section, Setting, Switch } from '../ui/primitives';
import { ScrollArea } from '../ui/ScrollArea';
import { Select } from '../ui/Select';
import { useDraft, useWorkspace } from '../workspace';
import type { Workspace } from '../workspace';
import { FormActions } from './form-parts';

const thirdPartyProjects: { id: LinkId; name: string; role: string }[] = [
  { id: 'flowsealZapret', name: 'Flowseal/zapret-discord-youtube', role: 'Управляемая сборка Zapret' },
  { id: 'flowsealTelegram', name: 'Flowseal/tg-ws-proxy', role: 'Telegram Proxy' },
  { id: 'bolvanZapret', name: 'bol-van/zapret', role: 'Оригинальный проект Zapret' },
  { id: 'bolvanZapret2', name: 'bol-van/zapret2', role: 'Ядро второго поколения' },
  { id: 'windivert', name: 'basil00/WinDivert', role: 'Используемый upstream сетевой драйвер' },
  { id: 'hyperion', name: 'hyperion-cs/dpi-checkers', role: 'Набор целей проверки TCP 16–20' },
];

const previewLicensesFallback: LicensesResponse = {
  notices: [
    'ZapretManager — независимый проект и не является официальной частью Flowseal или Zapret.',
    '',
    'Включённые компоненты:',
    '- FrameFlow UI Controls (Select, ScrollArea) — GNU GPL v3.0',
    '- React / React DOM — MIT License',
    '- Lucide React — ISC / MIT License',
    '- Microsoft Edge WebView2 SDK — Microsoft BSD-3-Clause License',
    '- .NET 10 Runtime — MIT License',
    '',
    'Внешние проекты (скачиваются отдельно из официальных репозиториев):',
    '- Flowseal/zapret-discord-youtube — MIT License',
    '- Flowseal/tg-ws-proxy — MIT License',
    '- bol-van/zapret и bol-van/zapret2 — MIT License',
    '- basil00/WinDivert — GNU LGPL v3.0 / GPL v2.0',
    '- hyperion-cs/dpi-checkers — Apache License 2.0',
  ].join('\n'),
  gpl3: 'GNU General Public License v3.0 — полный текст встроен в production-сборку ZapretManager.exe.',
};

function LicensesDialogBody({ workspace, close }: { workspace: Workspace; close: () => void }) {
  const [tab, setTab] = useState<'notices' | 'gpl3'>('notices');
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

  const text = tab === 'notices' ? data?.notices : data?.gpl3;

  return <>
    <div className="dialog-content licenses-viewer">
      <div className="actions licenses-tabs">
        <Button kind={tab === 'notices' ? 'primary' : 'secondary'} onClick={() => setTab('notices')}>Уведомления и лицензии</Button>
        <Button kind={tab === 'gpl3' ? 'primary' : 'secondary'} onClick={() => setTab('gpl3')}>GNU GPL v3.0 (FrameFlow UI)</Button>
      </div>
      {error ? <p className="muted">{error}</p>
        : !data ? <p className="muted">Загрузка встроенных уведомлений…</p>
          : <ScrollArea label="Текст лицензий" className="report-scroll"><pre className="report-text">{text}</pre></ScrollArea>}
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
          <div className="service-icon"><Zap size={22} aria-hidden /></div>
          <div>
            <strong>ZapretManager {version}</strong>
            <p className="muted">React · TypeScript · WebView2 · .NET 10</p>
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
  const { draft, dirty, set, reset, save } = useDraft(state.general, payload => dispatch({ operation: 'saveGeneral', payload }));
  function changeTheme(value: string) {
    const theme = value as Theme;
    set('theme', theme);
    dispatch({ operation: 'saveGeneral', payload: { ...state.general, theme } });
  }
  return <div className="page settings-page">
    <PageHeader title="Настройки" description="Оформление, поведение окна и параметры обновлений.">
      <Button icon={CircleHelp} onClick={() => about(ctx)}>О программе</Button>
    </PageHeader>
    <Section title="Оформление">
      <Setting label="Тема" hint="Применяется сразу.">
        <Select label="Тема" value={draft.theme} options={[
          { value: 'system', label: 'Как в системе' }, { value: 'dark', label: 'Тёмная' }, { value: 'light', label: 'Светлая' },
        ]} onChange={changeTheme} />
      </Setting>
    </Section>
    <Section title="Запуск и окно" hint={ctx.preview ? 'Демонстрационные настройки Windows и системного трея.' : undefined}>
      {behavior.map(({ field, label, hint }) => <Setting key={field} label={label} hint={hint}>
        <Switch label={label} checked={draft[field]} onChange={value => set(field, value)} />
      </Setting>)}
    </Section>
    <Section title="Обновления">
      <Setting label="Автоматически проверять обновления"><Switch label="Автоматически проверять обновления" checked={draft.updates}
        onChange={value => set('updates', value)} /></Setting>
      <Setting label="Интервал проверки"><Select label="Интервал проверки" value={draft.interval} disabled={!draft.updates}
        options={[
          ...(ctx.preview ? [{ value: '30m', label: 'Каждые 30 минут' }] : []),
          { value: '1h', label: 'Каждый час' }, { value: '2h', label: 'Каждые 2 часа' },
          { value: '6h', label: 'Каждые 6 часов' }, { value: '12h', label: 'Каждые 12 часов' }, { value: '24h', label: 'Раз в день' },
          ...(ctx.preview ? [{ value: '7d', label: 'Раз в неделю' }] : []),
        ]} onChange={value => set('interval', value)} /></Setting>
      <Setting label="Канал обновлений Zapret"><Select label="Канал обновлений Zapret" value={draft.channel}
        options={[{ value: 'stable', label: 'Стабильный' }, { value: 'preview', label: 'Предварительный' }]}
        onChange={value => set('channel', value as GeneralSettings['channel'])} /></Setting>
    </Section>
    <Section title="Приложение" hint={ctx.preview ? 'ZapretManager 2.0 Preview' : undefined}>
      <Setting label="Исходный код и лицензии"><div className="actions">
        <Button icon={Github} onClick={() => sendToHost({ type: 'openLink', id: 'project' })}>GitHub</Button>
        <Button icon={FileText} onClick={() => openLicenses(ctx)}>Лицензии и уведомления</Button>
      </div></Setting>
    </Section>
    <FormActions label="Сохранить настройки приложения" dirty={dirty} save={save} reset={reset} />
  </div>;
}
