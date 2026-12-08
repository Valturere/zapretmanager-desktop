import { ArrowUpRight, CircleHelp, Github, Zap } from 'lucide-react';
import { sendToHost } from '../contract';
import type { GeneralSettings, Theme } from '../model';
import { Button, PageHeader, Section, Setting, Switch } from '../ui/primitives';
import { Select } from '../ui/Select';
import { useDraft, useWorkspace } from '../workspace';
import type { Workspace } from '../workspace';
import { FormActions } from './form-parts';

export function about(workspace: Workspace) {
  const version = workspace.state.components.manager.installed || '2.0';
  workspace.dialog({
    title: 'О ZapretManager',
    description: workspace.preview ? 'ZapretManager 2.0 Preview · интерактивный прототип интерфейса.' : `Версия ${version}`,
    body: close => <>
      <div className="dialog-content about-content"><div className="service-icon"><Zap size={22} aria-hidden /></div>
        <div><strong>ZapretManager {version}</strong><p className="muted">React · TypeScript · WebView2 · .NET 10</p></div></div>
      <footer className="dialog-actions">
        <Button icon={Github} onClick={() => sendToHost({ type: 'openLink', id: 'project' })}>GitHub</Button>
        <Button icon={ArrowUpRight} onClick={() => sendToHost({ type: 'openLink', id: 'license' })}>Лицензия</Button>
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
      <Setting label="Исходный код и лицензия"><div className="actions">
        <Button icon={Github} onClick={() => sendToHost({ type: 'openLink', id: 'project' })}>GitHub</Button>
        <Button icon={ArrowUpRight} onClick={() => sendToHost({ type: 'openLink', id: 'license' })}>Лицензия</Button>
      </div></Setting>
    </Section>
    <FormActions label="Сохранить настройки приложения" dirty={dirty} save={save} reset={reset} />
  </div>;
}
