import {
  Activity, Box, CircleHelp, FlaskConical, Gauge, Globe2, ListFilter, Send, Settings2,
} from 'lucide-react';
import { useCallback, useEffect, useLayoutEffect, useRef, useState, useSyncExternalStore } from 'react';
import type { FlushController } from './autosave-core';
import { sendToHost } from './contract';
import type { WorkspaceAdapter } from './contract';
import { activeProbe } from './probe';
import type { Page, Scenario, Tone } from './model';
import { availableUpdates } from './releases';
import { Components } from './pages/Components';
import { Diagnostics } from './pages/Diagnostics';
import { Network } from './pages/Network';
import { Overview } from './pages/Overview';
import { Profiles } from './pages/Profiles';
import { about, Settings } from './pages/Settings';
import { Telegram } from './pages/Telegram';
import { Dialog } from './ui/Dialog';
import type { DialogSpec } from './ui/Dialog';
import { Button, IconButton, Status } from './ui/primitives';
import { ScrollArea } from './ui/ScrollArea';
import { Select } from './ui/Select';
import { confirm, WorkspaceContext } from './workspace';

const navigation = [
  { id: 'overview', label: 'Обзор', icon: Gauge, screen: Overview },
  { id: 'profiles', label: 'Конфиги', icon: ListFilter, screen: Profiles },
  { id: 'telegram', label: 'Telegram', icon: Send, screen: Telegram },
  { id: 'network', label: 'Сеть', icon: Globe2, screen: Network },
  { id: 'components', label: 'Компоненты', icon: Box, screen: Components },
  { id: 'diagnostics', label: 'Диагностика', icon: Activity, screen: Diagnostics },
  { id: 'settings', label: 'Настройки', icon: Settings2, screen: Settings },
] as const;

const scenarios: { value: Scenario; label: string }[] = [
  { value: 'running', label: 'Работает вручную' }, { value: 'first', label: 'Первый запуск' },
  { value: 'stopped', label: 'Остановлен' }, { value: 'service', label: 'Работает как служба' },
  { value: 'update', label: 'Доступно обновление' }, { value: 'error', label: 'Ошибка запуска' },
  { value: 'busy', label: 'Выполняется проверка' },
];

export function App({ adapter, initialPage = 'overview' }: { adapter: WorkspaceAdapter; initialPage?: Page }) {
  const state = useSyncExternalStore(adapter.subscribe, adapter.getSnapshot);
  const preview = Boolean(adapter.loadScenario);
  const [page, setPage] = useState<Page>(initialPage);
  const [sheet, setSheet] = useState<DialogSpec | null>(null);
  const [reset, setReset] = useState(0);
  const [notice, setNotice] = useState<{ text: string; tone: Tone } | null>(null);
  const [systemLight, setSystemLight] = useState(() => matchMedia('(prefers-color-scheme: light)').matches);
  const dirty = useRef(false);
  const flushRef = useRef<FlushController | null>(null);
  const currentPage = useRef(page);
  const registerDirty = useCallback((value: boolean) => { dirty.current = value; }, []);
  const registerFlush = useCallback((controller: FlushController | null) => { flushRef.current = controller; }, []);
  const firstRender = useRef(true);
  const active = navigation.find(item => item.id === page)!;
  const Screen = active.screen;
  const theme = state.general.theme === 'system' ? systemLight ? 'light' : 'dark' : state.general.theme;
  const activeIssue = state.zapret === 'error';
  const hasUpdates = availableUpdates(state).length > 0;
  const run = activeProbe(state);
  const buildKey = page === 'profiles' ? state.components.zapret.installation?.identity : '';

  useLayoutEffect(() => { currentPage.current = page; }, [page]);

  useEffect(() => {
    const blockedCtrlCodes = new Set(['KeyF', 'KeyS', 'KeyP', 'KeyR', 'KeyG', 'KeyU', 'KeyH', 'KeyJ', 'KeyD', 'KeyO']);
    const blockedFnKeys = new Set(['F3', 'F5', 'F7', 'F12']);
    function guardBrowserShortcuts(event: KeyboardEvent) {
      if (blockedFnKeys.has(event.key) || ((event.ctrlKey || event.metaKey) && !event.altKey && blockedCtrlCodes.has(event.code))) {
        event.preventDefault();
      }
    }
    window.addEventListener('keydown', guardBrowserShortcuts, { capture: true });
    return () => window.removeEventListener('keydown', guardBrowserShortcuts, { capture: true });
  }, []);

  useEffect(() => {
    const query = matchMedia('(prefers-color-scheme: light)');
    const onChange = (event: MediaQueryListEvent) => setSystemLight(event.matches);
    query.addEventListener('change', onChange);
    return () => query.removeEventListener('change', onChange);
  }, []);

  useEffect(() => {
    document.documentElement.dataset.theme = theme;
    sendToHost({ type: 'appearance', theme });
  }, [theme]);

  useEffect(() => {
    let paint = requestAnimationFrame(() => {
      paint = requestAnimationFrame(() => sendToHost({ type: 'ready' }));
    });
    const host = window.chrome?.webview;
    function receive(event: Event) {
      const message = (event as MessageEvent).data;
      if (message?.type === 'linkError') notify('Не удалось открыть ссылку в браузере', 'error');
      if (message?.type !== 'prepareRelease' || !Number.isInteger(message.request)) return;
      const mode: 'hide' | 'exit' | 'shutdown' = message.mode === 'exit' || message.mode === 'shutdown' ? message.mode : 'hide';
      const requestId = message.request as number;
      void (async () => {
        const res = flushRef.current
          ? await flushRef.current.flush()
          : { ok: true as const };
        const snapshot = adapter.getSnapshot();
        const busy = preview && (snapshot.operation || activeProbe(snapshot) || snapshot.diagnostic.busy);

        if (mode === 'hide') {
          const hasOpenDialog = Boolean(document.querySelector('dialog[open]'));
          if (!res.ok || dirty.current || busy || hasOpenDialog) {
            notify(
              !res.ok ? res.error
                : dirty.current ? 'Проверьте несохранённые или некорректные поля.'
                  : busy ? 'Дождитесь завершения операции или отмените её.'
                    : 'Сначала закройте открытое окно редактора или диалог.',
              !res.ok && res.reason === 'error' ? 'error' : 'warn',
            );
            sendToHost({ type: 'releaseResponse', request: requestId, mode, allow: false });
            return;
          }
          sendToHost(preview
            ? { type: 'releaseResponse', request: requestId, mode, allow: true, resume: { page: currentPage.current, snapshot } }
            : { type: 'releaseResponse', request: requestId, mode, allow: true, page: currentPage.current });
          return;
        }

        const hasUnsavedDialog = Boolean(document.querySelector('[data-unsaved="true"]'));
        if (res.ok && !dirty.current && !hasUnsavedDialog && !busy) {
          sendToHost(preview
            ? { type: 'releaseResponse', request: requestId, mode, allow: true, resume: { page: currentPage.current, snapshot } }
            : { type: 'releaseResponse', request: requestId, mode, allow: true, page: currentPage.current });
          return;
        }

        if (!res.ok && res.reason === 'busy') {
          notify(res.error, 'warn');
          sendToHost({ type: 'releaseResponse', request: requestId, mode, allow: false });
          return;
        }

        sendToHost({ type: 'releaseAwaitUser', request: requestId });
        let settled = false;
        const finishExit = (allow: boolean) => {
          if (settled) return;
          settled = true;
          sendToHost(allow
            ? (preview
              ? { type: 'releaseResponse', request: requestId, mode, allow: true, resume: { page: currentPage.current, snapshot: adapter.getSnapshot() } }
              : { type: 'releaseResponse', request: requestId, mode, allow: true, page: currentPage.current })
            : { type: 'releaseResponse', request: requestId, mode, allow: false });
        };

        if (!res.ok && res.reason === 'error') {
          setSheet({
            title: 'Не удалось сохранить изменения перед выходом',
            description: `${res.error} Повторить попытку сохранения или выйти без сохранения?`,
            dismiss: () => { finishExit(false); return true; },
            body: close => <footer className="dialog-actions">
              <Button onClick={() => { close(); finishExit(false); }}>Остаться</Button>
              <Button kind="primary" onClick={() => {
                void (async () => {
                  const retried = flushRef.current ? await flushRef.current.retry() : { ok: true as const };
                  if (retried.ok && !dirty.current && !document.querySelector('[data-unsaved="true"]')) {
                    close();
                    finishExit(true);
                  } else if (!retried.ok) {
                    notify(retried.error, 'error');
                  }
                })();
              }}>Повторить</Button>
              <Button kind="danger" onClick={() => {
                flushRef.current?.discard();
                close();
                finishExit(true);
              }}>Выйти без сохранения</Button>
            </footer>,
          });
          return;
        }

        setSheet({
          title: 'Выйти без сохранения?',
          description: hasUnsavedDialog
            ? 'В открытом редакторе списка есть несохранённые изменения. При выходе они будут потеряны.'
            : 'На странице есть некорректные несохранённые значения. При выходе они будут потеряны.',
          dismiss: () => { finishExit(false); return true; },
          body: close => <footer className="dialog-actions">
            <Button onClick={() => { close(); finishExit(false); }}>Остаться</Button>
            <Button kind="danger" onClick={() => {
              flushRef.current?.discard();
              close();
              finishExit(true);
            }}>Выйти без сохранения</Button>
          </footer>,
        });
      })();
    }
    host?.addEventListener('message', receive);
    return () => {
      cancelAnimationFrame(paint);
      host?.removeEventListener('message', receive);
    };
  }, [adapter, preview]);

  useEffect(() => {
    if (!firstRender.current) document.querySelector<HTMLElement>('main h1')?.focus({ preventScroll: true });
    firstRender.current = false;
  }, [page]);

  useEffect(() => {
    if (state.notice) notify(state.notice.text, state.notice.tone);
  }, [state.notice]);

  useEffect(() => {
    if (!notice) return;
    const timer = window.setTimeout(() => setNotice(null), 4200);
    return () => window.clearTimeout(timer);
  }, [notice]);

  function notify(text: string, tone: Tone = 'ok') { setNotice({ text, tone }); }

  function switchPage(next: Page) {
    if (next === page) return;
    void (async () => {
      const res = flushRef.current ? await flushRef.current.flush() : { ok: true as const };
      if (!res.ok) {
        if (res.reason === 'busy') {
          notify(res.error, 'warn');
          return;
        }
        if (res.reason === 'error') {
          workspace.dialog({
            title: 'Не удалось сохранить изменения',
            description: `${res.error} Повторить сохранение или перейти без сохранения?`,
            body: close => <footer className="dialog-actions">
              <Button onClick={close}>Остаться</Button>
              <Button kind="primary" onClick={() => {
                void (async () => {
                  const retried = flushRef.current ? await flushRef.current.retry() : { ok: true as const };
                  if (retried.ok && !dirty.current) {
                    close();
                    setPage(next);
                  } else if (!retried.ok) {
                    notify(retried.error, 'error');
                  }
                })();
              }}>Повторить</Button>
              <Button kind="danger" onClick={() => {
                flushRef.current?.discard();
                close();
                setPage(next);
              }}>Перейти без сохранения</Button>
            </footer>,
          });
          return;
        }
      }
      if (!dirty.current) setPage(next);
      else confirm(workspace, 'Оставить некорректные изменения?',
        'На странице есть несохранённые значения с ошибками проверки. При переходе они будут сброшены.',
        'Перейти без сохранения', () => {
          flushRef.current?.discard();
          setPage(next);
        }, true);
    })();
  }

  function switchScenario(next: Scenario) {
    const load = () => {
      adapter.loadScenario?.(next);
      setReset(value => value + 1);
      setNotice(null);
    };
    if (dirty.current) confirm(workspace, 'Сменить сценарий?',
      'Новый сценарий сбросит несохранённые изменения на этой странице.', 'Сменить сценарий', load, true);
    else load();
  }

  const workspace = {
    state, preview, navigate: switchPage, dispatch: adapter.dispatch, invoke: adapter.invoke,
    loadZapretReleases: adapter.loadZapretReleases,
    readList: adapter.readList, openList: adapter.openList, checkListStatus: adapter.checkListStatus,
    openListInNotepad: adapter.openListInNotepad, writeList: adapter.writeList,
    readTelegramLog: adapter.readTelegramLog, readLicenses: adapter.readLicenses,
    dialog: setSheet, notify, registerDirty, registerFlush,
  };

  function nav(items: typeof navigation[number][]) {
    return items.map(({ id, label, icon: Icon }) => {
      const showUpdateDot = id === 'components' && hasUpdates;
      const ariaLabel = showUpdateDot ? `${label} — доступны обновления` : label;
      return <button key={id} type="button" className="nav-item"
        aria-current={page === id ? 'page' : undefined} aria-label={ariaLabel}
        title={showUpdateDot ? 'Доступны обновления компонентов' : undefined}
        onClick={() => switchPage(id)}>
        <Icon size={16} aria-hidden /><span className="nav-name" aria-hidden>{label}</span>
        {id === 'diagnostics' && activeIssue && <i className="nav-alert" aria-hidden />}
        {showUpdateDot && <i className="nav-alert nav-update-dot" aria-hidden />}
      </button>;
    });
  }

  return <WorkspaceContext.Provider value={workspace}>
    <div className="app-shell">
      <aside className="sidebar">
        <nav aria-label="Основная навигация">
          <div className="nav-group"><div className="nav-label">Управление</div>{nav(navigation.slice(0, 4))}</div>
          <div className="nav-group"><div className="nav-label">Система</div>{nav(navigation.slice(4))}</div>
        </nav>
        <div className="sidebar-footer">
          {preview && <><div className="preview-label"><FlaskConical size={14} aria-hidden /><span>Демо-сценарий</span></div>
          <Select label="Демо-сценарий" className="scenario-select" value={state.scenario} options={scenarios}
            onChange={value => switchScenario(value as Scenario)} /></>}
          <div className="sidebar-meta"><span>Версия {state.components.manager.installed || '2.0'}</span><IconButton label="О приложении" icon={CircleHelp} kind="quiet" onClick={() => about(workspace)} /></div>
        </div>
      </aside>
      <div className="workspace">
        <main key={`${page}/${reset}/${buildKey ?? ''}`} className={page === 'profiles' ? 'main table-main' : 'main scroll-main'}>
          {page === 'profiles' ? <Screen /> : <ScrollArea label={active.label} className="page-scroll"><Screen /></ScrollArea>}
        </main>
        <footer className="status-bar">
          <Status tone={activeIssue ? 'error' : state.zapret === 'stopped' ? 'muted' : 'ok'}>
            {activeIssue ? 'Ошибка запуска' : state.zapret === 'stopped' ? 'Zapret остановлен' : 'Zapret работает'}
          </Status>
          <span className="status-message" role="status" data-tone={notice?.tone}>
            {notice?.text ?? (run ? `Проверка · ${run.done} из ${run.ids.length}`
              : state.operation ?? (preview ? 'Демонстрационные данные' : ''))}
          </span>
        </footer>
      </div>
    </div>
    {sheet && <Dialog spec={sheet} onClose={() => setSheet(null)} />}
  </WorkspaceContext.Provider>;
}
