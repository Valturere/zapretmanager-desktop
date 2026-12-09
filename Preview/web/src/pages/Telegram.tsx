import { ArrowDownToLine, BookOpen, Copy, Eye, EyeOff, FileText, FolderOpen, Play, RotateCw, Send, Square, WandSparkles } from 'lucide-react';
import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { useAutosaveCoordinator } from '../autosave';
import { shallowEqualRecord } from '../autosave-core';
import type { CloudflareTestResponse, RestartRequiredResponse } from '../contract';
import { sendToHost } from '../contract';
import { telegramDefaults } from '../demo';
import type { TelegramSettings } from '../model';
import { Button, Callout, IconButton, Input, PageHeader, Section, Setting, Status, Switch } from '../ui/primitives';
import { confirm, copyText, openReport, useWorkspace } from '../workspace';
import { integerError, TextLines } from './form-parts';

function validDcRules(value: string): string | false {
  const parts = value.split(/[,\n\r]+/).map(s => s.trim()).filter(Boolean);
  if (parts.length > 64) return 'Максимум 64 правила DC → IP.';
  for (const rule of parts) {
    const idx = rule.indexOf(':');
    if (idx <= 0) return 'Используйте формат DC:IP (например 2:149.154.167.220).';
    const dc = rule.slice(0, idx);
    const ip = rule.slice(idx + 1);
    if (!/^\d+$/.test(dc) || (!ip.includes('.') && !ip.includes(':'))) {
      return 'Используйте формат DC:IP (например 2:149.154.167.220).';
    }
    try {
      const url = new URL(ip.includes(':') ? `http://[${ip}]/` : `http://${ip}/`);
      if (ip.includes(':') ? !url.hostname.startsWith('[') : url.hostname !== ip) {
        return 'Некорректный IP-адрес в правилах DC → IP.';
      }
    } catch {
      return 'Некорректный IP-адрес в правилах DC → IP.';
    }
  }
  return false;
}

function validDomainLines(value: string): string | false {
  const parts = value.split(/[,\n\r]+/).map(s => s.trim()).filter(Boolean);
  if (parts.length > 64) return 'Максимум 64 домена.';
  for (const domain of parts) {
    if (domain.includes('://') || domain.includes('/') || domain.includes(':') || /\s/.test(domain) ||
        !/^(?=.{1,253}$)(?!-)(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}$/i.test(domain)) {
      return 'Укажите корректные доменные имена без http://, путей и портов.';
    }
  }
  return false;
}

function validateTelegram(draft: TelegramSettings) {
  const portError: string | false = integerError(draft.port, 1, 65535);
  const hostError: string | false = !draft.host.trim() || /[\s/]/.test(draft.host) ? 'Укажите имя хоста или IP-адрес.' : false;
  const secretError: string | false = !/^[a-f\d]{32}$/i.test(draft.secret.trim()) ? 'Введите 32 шестнадцатеричных символа.' : false;
  const dcError: string | false = validDcRules(draft.datacenters);
  const domainsError: string | false = draft.domains.trim() ? validDomainLines(draft.domains) : false;
  const workerError: string | false = draft.worker.trim() ? validDomainLines(draft.worker) : false;
  const bufferError: string | false = integerError(draft.buffer, 1, 65536);
  const poolError: string | false = integerError(draft.pool, 0, 100);
  const logError: string | false = integerError(draft.logSize, 1, 1000);
  const valid = !(portError || hostError || secretError || dcError || domainsError || workerError || bufferError || poolError || logError);
  return { portError, hostError, secretError, dcError, domainsError, workerError, bufferError, poolError, logError, valid };
}

export function Telegram() {
  const ctx = useWorkspace();
  const { state, dispatch } = ctx;
  const [draft, setDraft] = useState<TelegramSettings>(state.telegram);
  const [touched, setTouched] = useState<Record<string, boolean>>({});
  const [showSecret, setShowSecret] = useState(false);
  const [restartNeeded, setRestartNeeded] = useState(false);
  const draftRef = useRef<TelegramSettings>(state.telegram);
  draftRef.current = draft;
  const lastSavedRef = useRef<TelegramSettings>(state.telegram);
  const latestBackendRef = useRef<TelegramSettings>(state.telegram);
  latestBackendRef.current = state.telegram;

  const installed = state.components.telegram.installed;
  const running = state.telegramRunning;
  const operation = !!state.operation;

  useEffect(() => {
    if (!running && restartNeeded) setRestartNeeded(false);
  }, [running, restartNeeded]);

  const persistTelegram = useCallback(async (payload: TelegramSettings) => {
    if (ctx.preview || !ctx.invoke) {
      dispatch({ operation: 'saveTelegram', payload });
      lastSavedRef.current = payload;
      return;
    }
    const response = await ctx.invoke<RestartRequiredResponse | null>({ operation: 'saveTelegram', payload });
    lastSavedRef.current = payload;
    if (response?.restartRequired) {
      setRestartNeeded(true);
    }
  }, [ctx, dispatch]);

  const autosave = useAutosaveCoordinator<TelegramSettings>(persistTelegram, false);

  useEffect(() => {
    if (autosave.shouldAdoptSnapshot(state.telegram, draftRef.current, lastSavedRef.current, shallowEqualRecord)) {
      lastSavedRef.current = state.telegram;
      setDraft(state.telegram);
    }
  }, [state.telegram, autosave]);

  const validation = validateTelegram(draft);
  const hasInvalidDraft = (!!installed || ctx.preview) && !validation.valid &&
    (Object.keys(draft) as (keyof TelegramSettings)[]).some(k => draft[k] !== state.telegram[k]);

  useEffect(() => {
    ctx.registerDirty(hasInvalidDraft);
    return () => ctx.registerDirty(false);
  }, [hasInvalidDraft, ctx]);

  const flushController = useMemo(() => ({
    flush: () => autosave.flush(),
    retry: () => autosave.retryAsync(),
    discard: () => {
      autosave.discard();
      lastSavedRef.current = latestBackendRef.current;
      setDraft(latestBackendRef.current);
      setTouched({});
    },
  }), [autosave]);

  useEffect(() => {
    ctx.registerFlush(flushController);
    return () => ctx.registerFlush(null);
  }, [flushController, ctx]);

  const h2Disabled = !draft.cloudflare || draft.noSecure || (!ctx.preview && draft.forceTestDc);
  const host = ['0.0.0.0', '::', '[::]'].includes(state.telegram.host) ? '127.0.0.1' : state.telegram.host;
  const cleanSecret = state.telegram.secret.trim().toLowerCase();
  const proxyLink = 'tg://proxy?' + new URLSearchParams({
    server: ctx.preview ? 'preview.invalid' : host,
    port: state.telegram.port,
    secret: ctx.preview ? state.telegram.secret : (cleanSecret.startsWith('dd') ? cleanSecret : 'dd' + cleanSecret),
  });

  function commitImmediate(next: TelegramSettings, allowWhenUninstalled = false) {
    setDraft(next);
    if (!ctx.preview && !installed && !allowWhenUninstalled) return;
    if (allowWhenUninstalled || validateTelegram(next).valid) {
      autosave.enqueue(next);
    } else {
      autosave.recordInvalid();
    }
  }

  function updateTextField<K extends keyof TelegramSettings>(key: K, value: TelegramSettings[K]) {
    const next = { ...draft, [key]: value };
    setDraft(next);
    if (!ctx.preview && !installed) return;
    if (validateTelegram(next).valid) {
      autosave.schedule(next, 650);
    } else {
      autosave.recordInvalid();
    }
  }

  function blurTextField(field: string) {
    setTouched(current => ({ ...current, [field]: true }));
    if ((!ctx.preview && !installed) || !validateTelegram(draft).valid) return;
    void autosave.flush();
  }

  function proxyAction(action: 'start' | 'stop' | 'restart') {
    if (action === 'restart' || action === 'stop') setRestartNeeded(false);
    dispatch({ operation: 'toggleTelegram', payload: { action } });
  }

  function generate() {
    const bytes = crypto.getRandomValues(new Uint8Array(16));
    const secret = Array.from(bytes, value => value.toString(16).padStart(2, '0')).join('');
    commitImmediate({ ...draft, secret });
  }

  async function openTelegramLog() {
    if (ctx.preview) {
      openReport(ctx, 'Журнал TG WS Proxy', `TG WS Proxy · демонстрационный журнал\n\n${state.logs.join('\n')}`);
      return;
    }
    try {
      const content = ctx.readTelegramLog ? await ctx.readTelegramLog() : '';
      openReport(ctx, 'Журнал TG WS Proxy', content || 'Журнал TG WS Proxy пуст.');
    } catch (error) {
      ctx.notify(error instanceof Error ? error.message : 'Не удалось открыть журнал TG WS Proxy.', 'error');
    }
  }

  function runAutoSetup() {
    if (ctx.preview) {
      commitImmediate({ ...telegramDefaults });
      return;
    }
    confirm(ctx, 'Выполнить автонастройку TG WS Proxy?',
      'При необходимости будет установлен или обновлён TG WS Proxy, сохранены настройки (существующий корректный Secret сохранится), запущен прокси и открыта ссылка добавления в Telegram.',
      'Выполнить автонастройку', () => dispatch({ operation: 'autoTelegram', payload: draft }));
  }

  async function testCloudflare() {
    const domains = [...draft.domains.split(/[,\n]+/), draft.worker].map(value => value.trim()).filter(Boolean);
    if (ctx.preview || !ctx.invoke) {
      dispatch({ operation: 'testCloudflare', payload: { domains } });
      return;
    }
    try {
      const result = await ctx.invoke<CloudflareTestResponse>({ operation: 'testCloudflare', payload: { domains } });
      if (result?.reportText) openReport(ctx, 'Проверка маршрутов Cloudflare', result.reportText);
    } catch {
      // Notice already emitted by adapter.invoke
    }
  }

  function showConnection() {
    ctx.dialog({
      title: 'Добавление прокси в Telegram',
      description: ctx.preview ? 'Это пример ссылки подключения. Адрес preview.invalid используется только для предпросмотра.' : undefined,
      body: close => <>
        <div className="dialog-content"><code className="wrapping-code">{proxyLink}</code></div>
        <footer className="dialog-actions"><Button onClick={close}>Закрыть</Button>
          {!ctx.preview && <Button icon={Send} onClick={() => { close(); dispatch({ operation: 'openTelegramLink', payload: {} }); }}>Открыть в Telegram</Button>}
          <Button kind="primary" icon={Copy} onClick={() => void copyText(proxyLink, ctx.notify)}>Копировать ссылку</Button></footer>
      </>,
    });
  }

  return <div className="page settings-page">
    <PageHeader title="Telegram" description="Управляйте TG WS Proxy и параметрами подключения Telegram.">
      <Button icon={FileText} disabled={!ctx.preview && !installed} onClick={() => void openTelegramLog()}>Журнал</Button>
    </PageHeader>
    <div className="service-banner">
      <div className="service-icon"><Send size={20} aria-hidden /></div>
      <div className="service-name"><strong>TG WS Proxy</strong><small>{installed ? `Версия ${installed}` : 'Компонент не установлен'}</small></div>
      <Status tone={running ? 'ok' : 'muted'}>{running ? 'Работает' : 'Остановлен'}</Status>
      <div className="actions">
        {!installed ? <Button kind="primary" icon={ArrowDownToLine} onClick={() => ctx.navigate('components')}>Установить</Button>
          : running ? <>
            <Button icon={RotateCw} disabled={operation} onClick={() => proxyAction('restart')}>Перезапустить</Button>
            <Button icon={Square} disabled={operation} onClick={() => proxyAction('stop')}>Остановить</Button>
          </> : <Button icon={Play} kind="primary" disabled={operation} onClick={() => proxyAction('start')}>Запустить</Button>}
      </div>
    </div>
    {(restartNeeded || Boolean(state.telegramRestartRequired)) && running && <Callout tone="warn">
      <strong>Настройки TG WS Proxy сохранены</strong>
      <p>Чтобы изменения вступили в силу, перезапустите работающий прокси.</p>
      <div className="actions" style={{ marginTop: 6 }}>
        <Button kind="primary" icon={RotateCw} disabled={operation} onClick={() => proxyAction('restart')}>Перезапустить прокси</Button>
        <Button kind="quiet" onClick={() => {
          setRestartNeeded(false);
          if (!ctx.preview) dispatch({ operation: 'dismissRestart', payload: { target: 'telegram' } });
        }}>Позже</Button>
      </div>
    </Callout>}
    {autosave.state.error && <Callout tone="error">
      <strong>Не удалось сохранить параметры Telegram</strong>
      <p>{autosave.state.error}</p>
      <div className="actions" style={{ marginTop: 6 }}>
        <Button kind="quiet" onClick={autosave.state.retry}>Повторить</Button>
        <Button kind="quiet" onClick={() => { autosave.discard(); lastSavedRef.current = state.telegram; setDraft(state.telegram); setTouched({}); }}>Вернуть сохранённые</Button>
      </div>
    </Callout>}
    <Section title="Подключение" hint="Изменения сохраняются автоматически после проверки.">
      <Setting label="Быстрая настройка" hint={ctx.preview ? 'Заполняет форму демонстрационными значениями.' : 'Устанавливает при необходимости, сохраняет настройки, запускает прокси и открывает ссылку в Telegram.'}>
        <Button icon={WandSparkles} disabled={operation} onClick={runAutoSetup}>Автонастройка</Button>
      </Setting>
      <div className="field-pair">
        <Setting label="Host"><Input label="Host" value={draft.host}
          error={touched.host ? validation.hostError : false}
          onChange={event => updateTextField('host', event.target.value)}
          onBlur={() => blurTextField('host')} /></Setting>
        <Setting label="Port"><Input label="Port" inputMode="numeric" value={draft.port}
          error={touched.port ? validation.portError : false}
          onChange={event => updateTextField('port', event.target.value)}
          onBlur={() => blurTextField('port')} /></Setting>
      </div>
      <Setting label="Secret" hint={ctx.preview ? 'Ключ из демонстрационного подключения.' : undefined}>
        <div className="actions secret-field">
          <Input label="Secret" type={showSecret ? 'text' : 'password'} value={draft.secret}
            error={touched.secret ? validation.secretError : false}
            autoComplete="off" spellCheck={false}
            onChange={event => updateTextField('secret', event.target.value)}
            onBlur={() => blurTextField('secret')} />
          <IconButton icon={showSecret ? EyeOff : Eye} label={showSecret ? 'Скрыть Secret' : 'Показать Secret'} onClick={() => setShowSecret(!showSecret)} />
          <IconButton icon={Copy} label="Копировать Secret" onClick={() => void copyText(draft.secret, ctx.notify)} />
          <IconButton icon={RotateCw} label="Сгенерировать Secret" onClick={generate} />
        </div>
      </Setting>
      <Setting label="DC → IP" hint={touched.datacenters && validation.dcError ? <span className="field-error">{validation.dcError}</span> : 'По одной паре «номер датацентра:IP» на строку.'}>
        <TextLines label="DC → IP" value={draft.datacenters}
          onChange={value => updateTextField('datacenters', value)}
          onBlur={() => blurTextField('datacenters')} />
      </Setting>
      <Setting label="Автозапуск прокси" hint="Запускать TG WS Proxy вместе с ZapretManager.">
        <Switch label="Автозапуск прокси" checked={draft.autostart} onChange={value => commitImmediate({ ...draft, autostart: value })} />
      </Setting>
      <Setting label="Подключить Telegram" hint={ctx.preview ? 'Демонстрационная ссылка подключения.' : undefined}>
        <div className="actions">
          <IconButton label="Копировать ссылку Telegram" icon={Copy} disabled={!ctx.preview && (!installed || !state.telegram.secret)}
            onClick={() => void copyText(proxyLink, ctx.notify, 'Ссылка скопирована')} />
          <Button icon={Send} disabled={!ctx.preview && (!installed || !state.telegram.secret)} onClick={showConnection}>Добавить в Telegram</Button>
        </div>
      </Setting>
    </Section>
    <Section title="Cloudflare">
      <Setting label="Cloudflare Proxy"><Switch label="Cloudflare Proxy" checked={draft.cloudflare}
        onChange={value => commitImmediate({ ...draft, cloudflare: value })} /></Setting>
      {!ctx.preview && <Setting label="Использовать свои домены">
        <Switch label="Использовать свои домены" checked={!!draft.domainsEnabled} disabled={!draft.cloudflare}
          onChange={value => commitImmediate({ ...draft, domainsEnabled: value })} />
      </Setting>}
      <Setting label="Пользовательские домены" hint={touched.domains && validation.domainsError ? <span className="field-error">{validation.domainsError}</span> : 'По одному домену в строке. Пустое поле использует встроенный список.'}>
        <TextLines label="Пользовательские домены Cloudflare" value={draft.domains} placeholder="proxy.example.test"
          disabled={!draft.cloudflare || (!ctx.preview && !draft.domainsEnabled)}
          onChange={value => updateTextField('domains', value)}
          onBlur={() => blurTextField('domains')} />
      </Setting>
      {!ctx.preview && <Setting label="Использовать Worker">
        <Switch label="Использовать Worker" checked={!!draft.workerEnabled}
          onChange={value => commitImmediate({ ...draft, workerEnabled: value })} />
      </Setting>}
      <Setting label="Cloudflare Worker"><Input label="Cloudflare Worker" placeholder="worker.example.test"
        disabled={ctx.preview ? !draft.cloudflare : !draft.workerEnabled}
        error={touched.worker ? validation.workerError : false}
        value={draft.worker}
        onChange={event => updateTextField('worker', event.target.value)}
        onBlur={() => blurTextField('worker')} /></Setting>
      <Setting label="HTTP/2 для медиа" hint={h2Disabled ? 'Требуются Cloudflare Proxy, TLS и обычные датацентры.' : 'Мультиплексирует запросы к медиа через Cloudflare.'}>
        <Switch label="HTTP/2 для медиа" checked={draft.http2} disabled={h2Disabled}
          onChange={value => commitImmediate({ ...draft, http2: value })} />
      </Setting>
      <Setting label="Отключить TLS (no_secure)" hint="Соединения с Cloudflare Proxy и Worker перейдут на открытый HTTP.">
        <Switch label="Отключить TLS" checked={draft.noSecure} disabled={!draft.cloudflare && !draft.workerEnabled}
          onChange={value => commitImmediate({ ...draft, noSecure: value })} />
      </Setting>
      {draft.noSecure && (draft.cloudflare || draft.workerEnabled) && <Callout>Соединение с Cloudflare не шифруется. HTTP/2 для медиа недоступен.</Callout>}
      <Setting label="Проверка маршрута"><div className="actions">
        <Button icon={BookOpen} onClick={() => sendToHost({ type: 'openLink', id: 'guide' })}>Инструкция</Button>
        <Button disabled={(!draft.cloudflare && !draft.workerEnabled) || operation} onClick={() => void testCloudflare()}>Проверить</Button>
      </div></Setting>
    </Section>
    <Section title="Дополнительные параметры" collapsible>
      <Setting label="Подробное логирование"><Switch label="Подробное логирование" checked={draft.verbose}
        onChange={value => commitImmediate({ ...draft, verbose: value })} /></Setting>
      <Setting label="Размер буфера, КиБ"><Input label="Размер буфера" inputMode="numeric" value={draft.buffer}
        error={touched.buffer ? validation.bufferError : false}
        onChange={event => updateTextField('buffer', event.target.value)}
        onBlur={() => blurTextField('buffer')} /></Setting>
      <Setting label="WebSocket pool" hint="0 отключает прямой маршрут DC → IP."><Input label="WebSocket pool" inputMode="numeric" value={draft.pool}
        error={touched.pool ? validation.poolError : false}
        onChange={event => updateTextField('pool', event.target.value)}
        onBlur={() => blurTextField('pool')} /></Setting>
      <Setting label="Макс. размер лога, МиБ"><Input label="Максимальный размер лога" inputMode="numeric" value={draft.logSize}
        error={touched.logSize ? validation.logError : false}
        onChange={event => updateTextField('logSize', event.target.value)}
        onBlur={() => blurTextField('logSize')} /></Setting>
      <Setting label="Тестовые датацентры (force_test_dc)"><Switch label="Тестовые датацентры"
        checked={draft.forceTestDc} onChange={value => commitImmediate({ ...draft, forceTestDc: value })} /></Setting>
      <Setting label="Автоматически проверять обновления"><Switch label="Проверять обновления TG WS Proxy"
        checked={draft.checkUpdates} onChange={value => commitImmediate({ ...draft, checkUpdates: value }, true)} /></Setting>
      <Setting label="Обслуживание"><div className="actions">
        <Button icon={FolderOpen} disabled={!ctx.preview && !installed} onClick={() => ctx.preview
          ? openReport(ctx, 'Папка TG WS Proxy', state.components.telegram.path)
          : dispatch({ operation: 'openFolder', payload: { id: 'telegram' } })}>Папка</Button>
        <Button onClick={() => ctx.navigate('components')}>Обновления</Button>
      </div></Setting>
    </Section>
  </div>;
}
