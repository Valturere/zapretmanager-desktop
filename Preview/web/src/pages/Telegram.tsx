import { ArrowDownToLine, BookOpen, Copy, Eye, EyeOff, FileText, FolderOpen, Play, RotateCw, Send, Square, WandSparkles } from 'lucide-react';
import { useState } from 'react';
import type { CloudflareTestResponse } from '../contract';
import { sendToHost } from '../contract';
import { telegramDefaults } from '../demo';
import { Button, Callout, IconButton, Input, PageHeader, Section, Setting, Status, Switch } from '../ui/primitives';
import { confirm, copyText, openReport, useDraft, useWorkspace } from '../workspace';
import { FormActions, integerError, TextLines } from './form-parts';

export function Telegram() {
  const ctx = useWorkspace();
  const { state, dispatch } = ctx;
  const { draft, dirty, set, setDraft, reset, save } = useDraft(state.telegram, payload => dispatch({ operation: 'saveTelegram', payload }));
  const [showSecret, setShowSecret] = useState(false);
  const installed = state.components.telegram.installed;
  const running = state.telegramRunning;
  const operation = !!state.operation;
  const portError = integerError(draft.port, 1, 65535);
  const hostError = !draft.host.trim() || /[\s/]/.test(draft.host) ? 'Укажите имя хоста или IP-адрес.' : false;
  const secretError = !/^[a-f\d]{32}$/i.test(draft.secret) ? 'Введите 32 шестнадцатеричных символа.' : false;
  const bufferError = integerError(draft.buffer, 1, 65536);
  const poolError = integerError(draft.pool, 0, 100);
  const logError = integerError(draft.logSize, 1, 1000);
  const h2Disabled = !draft.cloudflare || draft.noSecure || (!ctx.preview && draft.forceTestDc);
  const host = ['0.0.0.0', '::', '[::]'].includes(state.telegram.host) ? '127.0.0.1' : state.telegram.host;
  const cleanSecret = state.telegram.secret.trim().toLowerCase();
  const proxyLink = 'tg://proxy?' + new URLSearchParams({
    server: ctx.preview ? 'preview.invalid' : host,
    port: state.telegram.port,
    secret: ctx.preview ? state.telegram.secret : (cleanSecret.startsWith('dd') ? cleanSecret : 'dd' + cleanSecret),
  });

  function proxyAction(action: 'start' | 'stop' | 'restart') {
    dispatch({ operation: 'toggleTelegram', payload: { action } });
  }

  function generate() {
    const bytes = crypto.getRandomValues(new Uint8Array(16));
    set('secret', Array.from(bytes, value => value.toString(16).padStart(2, '0')).join(''));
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
      setDraft({ ...telegramDefaults });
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
    <Section title="Подключение">
      <Setting label="Быстрая настройка" hint={ctx.preview ? 'Заполняет форму демонстрационными значениями.' : 'Устанавливает при необходимости, сохраняет настройки, запускает прокси и открывает ссылку в Telegram.'}>
        <Button icon={WandSparkles} disabled={operation} onClick={runAutoSetup}>Автонастройка</Button>
      </Setting>
      <div className="field-pair">
        <Setting label="Host"><Input label="Host" value={draft.host} error={hostError} onChange={event => set('host', event.target.value)} /></Setting>
        <Setting label="Port"><Input label="Port" inputMode="numeric" value={draft.port} error={portError} onChange={event => set('port', event.target.value)} /></Setting>
      </div>
      <Setting label="Secret" hint={ctx.preview ? 'Ключ из демонстрационного подключения.' : undefined}>
        <div className="actions secret-field">
          <Input label="Secret" type={showSecret ? 'text' : 'password'} value={draft.secret} error={secretError}
            autoComplete="off" spellCheck={false} onChange={event => set('secret', event.target.value)} />
          <IconButton icon={showSecret ? EyeOff : Eye} label={showSecret ? 'Скрыть Secret' : 'Показать Secret'} onClick={() => setShowSecret(!showSecret)} />
          <IconButton icon={Copy} label="Копировать Secret" onClick={() => void copyText(draft.secret, ctx.notify)} />
          <IconButton icon={RotateCw} label="Сгенерировать Secret" onClick={generate} />
        </div>
      </Setting>
      <Setting label="DC → IP" hint="По одной паре «номер датацентра → IP» на строку.">
        <TextLines label="DC → IP" value={draft.datacenters} onChange={value => set('datacenters', value)} />
      </Setting>
      <Setting label="Автозапуск прокси" hint="Запускать TG WS Proxy вместе с ZapretManager.">
        <Switch label="Автозапуск прокси" checked={draft.autostart} onChange={value => set('autostart', value)} />
      </Setting>
      <Setting label="Подключить Telegram" hint={dirty ? 'Ссылка использует сохранённый порт и Secret.'
        : ctx.preview ? 'Демонстрационная ссылка подключения.' : undefined}>
        <div className="actions">
          <IconButton label="Копировать ссылку Telegram" icon={Copy} disabled={!ctx.preview && (!installed || !state.telegram.secret)}
            onClick={() => void copyText(proxyLink, ctx.notify, 'Ссылка скопирована')} />
          <Button icon={Send} disabled={!ctx.preview && (!installed || !state.telegram.secret)} onClick={showConnection}>Добавить в Telegram</Button>
        </div>
      </Setting>
    </Section>
    <Section title="Cloudflare">
      <Setting label="Cloudflare Proxy"><Switch label="Cloudflare Proxy" checked={draft.cloudflare} onChange={value => set('cloudflare', value)} /></Setting>
      {!ctx.preview && <Setting label="Использовать свои домены">
        <Switch label="Использовать свои домены" checked={!!draft.domainsEnabled} disabled={!draft.cloudflare}
          onChange={value => set('domainsEnabled', value)} />
      </Setting>}
      <Setting label="Пользовательские домены" hint="По одному домену в строке. Пустое поле использует встроенный список.">
        <TextLines label="Пользовательские домены Cloudflare" value={draft.domains} placeholder="proxy.example.test"
          disabled={!draft.cloudflare || (!ctx.preview && !draft.domainsEnabled)}
          onChange={value => set('domains', value)} />
      </Setting>
      {!ctx.preview && <Setting label="Использовать Worker">
        <Switch label="Использовать Worker" checked={!!draft.workerEnabled} onChange={value => set('workerEnabled', value)} />
      </Setting>}
      <Setting label="Cloudflare Worker"><Input label="Cloudflare Worker" placeholder="worker.example.test"
        disabled={ctx.preview ? !draft.cloudflare : !draft.workerEnabled}
        value={draft.worker} onChange={event => set('worker', event.target.value)} /></Setting>
      <Setting label="HTTP/2 для медиа" hint={h2Disabled ? 'Требуются Cloudflare Proxy, TLS и обычные датацентры.' : 'Мультиплексирует запросы к медиа через Cloudflare.'}>
        <Switch label="HTTP/2 для медиа" checked={draft.http2} disabled={h2Disabled} onChange={value => set('http2', value)} />
      </Setting>
      <Setting label="Отключить TLS (no_secure)" hint="Соединения с Cloudflare Proxy и Worker перейдут на открытый HTTP.">
        <Switch label="Отключить TLS" checked={draft.noSecure} disabled={!draft.cloudflare && !draft.workerEnabled} onChange={value => set('noSecure', value)} />
      </Setting>
      {draft.noSecure && (draft.cloudflare || draft.workerEnabled) && <Callout>Соединение с Cloudflare не шифруется. HTTP/2 для медиа недоступен.</Callout>}
      <Setting label="Проверка маршрута"><div className="actions">
        <Button icon={BookOpen} onClick={() => sendToHost({ type: 'openLink', id: 'guide' })}>Инструкция</Button>
        <Button disabled={(!draft.cloudflare && !draft.workerEnabled) || operation} onClick={() => void testCloudflare()}>Проверить</Button>
      </div></Setting>
    </Section>
    <Section title="Дополнительные параметры" collapsible>
      <Setting label="Подробное логирование"><Switch label="Подробное логирование" checked={draft.verbose} onChange={value => set('verbose', value)} /></Setting>
      <Setting label="Размер буфера, КиБ"><Input label="Размер буфера" inputMode="numeric" value={draft.buffer} error={bufferError}
        onChange={event => set('buffer', event.target.value)} /></Setting>
      <Setting label="WebSocket pool" hint="0 отключает прямой маршрут DC → IP."><Input label="WebSocket pool" inputMode="numeric" value={draft.pool}
        error={poolError} onChange={event => set('pool', event.target.value)} /></Setting>
      <Setting label="Макс. размер лога, МиБ"><Input label="Максимальный размер лога" inputMode="numeric" value={draft.logSize}
        error={logError} onChange={event => set('logSize', event.target.value)} /></Setting>
      <Setting label="Тестовые датацентры (force_test_dc)"><Switch label="Тестовые датацентры"
        checked={draft.forceTestDc} onChange={value => set('forceTestDc', value)} /></Setting>
      <Setting label="Автоматически проверять обновления"><Switch label="Проверять обновления TG WS Proxy"
        checked={draft.checkUpdates} onChange={value => set('checkUpdates', value)} /></Setting>
      <Setting label="Обслуживание"><div className="actions">
        <Button icon={FolderOpen} disabled={!ctx.preview && !installed} onClick={() => ctx.preview
          ? openReport(ctx, 'Папка TG WS Proxy', state.components.telegram.path)
          : dispatch({ operation: 'openFolder', payload: { id: 'telegram' } })}>Папка</Button>
        <Button onClick={() => ctx.navigate('components')}>Обновления</Button>
      </div></Setting>
    </Section>
    <FormActions label="Сохранить настройки Telegram" dirty={dirty}
      invalid={(!ctx.preview && (!installed || operation)) || !!(portError || hostError || secretError || bufferError || poolError || logError)}
      reset={reset} save={save} />
  </div>;
}
