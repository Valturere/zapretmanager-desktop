import { Pencil, RotateCcw, RotateCw } from 'lucide-react';
import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { useAutosaveCoordinator } from '../autosave';
import { shallowEqualRecord } from '../autosave-core';
import type { MaintenanceTool, RestartRequiredResponse } from '../contract';
import { defaultPorts, listNames, networkDefaults } from '../demo';
import { editList } from '../list-editor';
import type { ListId, NetworkSettings } from '../model';
import { Button, Callout, Input, PageHeader, Section, Setting, Status, Switch } from '../ui/primitives';
import { Select } from '../ui/Select';
import { confirm, promptRestartZapret, useWorkspace } from '../workspace';

const dns = [
  { value: 'system', label: 'Как в Windows' }, { value: 'cloudflare', label: 'Cloudflare · 1.1.1.1' },
  { value: 'google', label: 'Google · 8.8.8.8' }, { value: 'quad9', label: 'Quad9 · 9.9.9.9' },
  { value: 'adguard', label: 'AdGuard · 94.140.14.14' }, { value: 'custom', label: 'Пользовательский DNS' },
];
const liveDns = dns.filter(option => option.value !== 'adguard');
const games = ['Выключен', 'TCP + UDP', 'Только TCP', 'Только UDP'].map((label, index) =>
  ({ label, value: ['off', 'all', 'tcp', 'udp'][index] }));
const ws = ['Выключен', 'WS Fake', 'WS Disorder', 'WS Disorder 2'].map((label, index) =>
  ({ label, value: ['off', 'fake', 'disorder', 'disorder2'][index] }));
const fakes = (type: 'discord' | 'game') => ['default', 'balanced', 'compatibility', 'legacy', 'experimental', 'extended',
  'fallback', 'standard', 'compact', 'baseline', 'archive', 'sample'].map((variant, index) =>
  ({ value: `${type}-${variant}.bin`, label: `${type}-${variant}.bin`, disabled: index === 4,
    reason: index === 4 ? 'Требуется совместимая версия Zapret' : undefined }));

function validPorts(value: string) {
  if (!value.trim()) return false;
  return value.trim().split(/[,\s]+/).every(part => {
    if (!/^\d{1,5}(?:[-–]\d{1,5})?$/.test(part)) return false;
    const [start, end = start] = part.split(/[-–]/).map(Number);
    return start >= 1 && end <= 65535 && start <= end;
  });
}

function validAddress(value: string) {
  if (!value || /[^\da-f.:]/i.test(value)) return false;
  if (!value.includes('.') && !value.includes(':')) return false;
  if (value.includes('.')) {
    const parts = value.split('.');
    if (parts.length !== 4 || parts.some(p => !/^\d{1,3}$/.test(p) || Number(p) > 255)) return false;
  }
  try {
    const url = new URL(value.includes(':') ? `http://[${value}]/` : `http://${value}/`);
    return value.includes(':') ? url.hostname.startsWith('[') : url.hostname === value;
  } catch { return false; }
}

function validateNetwork(draft: NetworkSettings, advanced: boolean) {
  const custom = draft.dns === 'custom';
  const tcp = advanced && (draft.game === 'all' || draft.game === 'tcp');
  const udp = advanced && (draft.game === 'all' || draft.game === 'udp');
  const primaryError: string | false = custom && !validAddress(draft.primary) ? 'Укажите корректный IPv4 или IPv6.' : false;
  const secondaryError: string | false = custom && !!draft.secondary && !validAddress(draft.secondary) ? 'Укажите корректный IPv4 или IPv6.' : false;
  const dohError: string | false = custom && draft.doh && !URL.canParse(draft.dohUrl) ? 'Укажите полный HTTPS-адрес.' : false;
  const dohSchemeError: string | false = custom && draft.doh && URL.canParse(draft.dohUrl) && new URL(draft.dohUrl).protocol !== 'https:' ? 'Для DoH требуется HTTPS.' : false;
  const portMessage = 'Укажите порты 1–65535 или диапазоны, например 27000–27200.';
  const tcpError: string | false = tcp && !validPorts(draft.tcpPorts) ? portMessage : false;
  const udpError: string | false = udp && !validPorts(draft.udpPorts) ? portMessage : false;
  const valid = !(primaryError || secondaryError || dohError || dohSchemeError || tcpError || udpError);
  return { custom, tcp, udp, primaryError, secondaryError, dohError, dohSchemeError, tcpError, udpError, valid };
}

export function Network() {
  const ctx = useWorkspace();
  const { state, dispatch } = ctx;
  const installed = !!state.components.zapret.installation;
  const zapretRunning = state.zapret === 'running' || state.zapret === 'service';
  const capabilities = state.components.zapret.installation?.engine.capabilities;
  const compatible = !!capabilities?.youtubeWs;
  const advanced = !!capabilities?.advancedGameFilter;

  const [draft, setDraft] = useState<NetworkSettings>(state.network);
  const [touched, setTouched] = useState<Record<string, boolean>>({});
  const [restartNeeded, setRestartNeeded] = useState(false);
  const draftRef = useRef<NetworkSettings>(state.network);
  draftRef.current = draft;
  const lastSavedRef = useRef<NetworkSettings>(state.network);
  const latestBackendRef = useRef<NetworkSettings>(state.network);
  latestBackendRef.current = state.network;

  useEffect(() => {
    if (!zapretRunning && restartNeeded) setRestartNeeded(false);
  }, [zapretRunning, restartNeeded]);

  const persistNetwork = useCallback(async (payload: NetworkSettings) => {
    if (ctx.preview || !ctx.invoke) {
      dispatch({ operation: 'saveNetwork', payload });
      lastSavedRef.current = payload;
      return;
    }
    const response = await ctx.invoke<RestartRequiredResponse | null>({ operation: 'saveNetwork', payload });
    lastSavedRef.current = payload;
    if (response?.restartRequired) {
      setRestartNeeded(true);
    }
  }, [ctx, dispatch]);

  // Do not treat saveNetwork's own transient operation label as a foreign busy lock between Response and finally SendSnapshot().
  const foreignBusy = Boolean(state.operation && state.operation !== 'Сохранение сетевых параметров');
  const autosave = useAutosaveCoordinator<NetworkSettings>(persistNetwork, foreignBusy);

  // Sync external updates (e.g. tray DNS toggle or recovery) ONLY when no newer local edits are pending/debounced/in-flight/failed/invalid.
  useEffect(() => {
    if (autosave.shouldAdoptSnapshot(state.network, draftRef.current, lastSavedRef.current, shallowEqualRecord)) {
      lastSavedRef.current = state.network;
      setDraft(state.network);
    }
  }, [state.network, autosave]);

  const validation = validateNetwork(draft, advanced);
  const hasUncommittedInvalid = !validation.valid &&
    (Object.keys(draft) as (keyof NetworkSettings)[]).some(k => draft[k] !== state.network[k]);

  useEffect(() => {
    ctx.registerDirty(hasUncommittedInvalid);
    return () => ctx.registerDirty(false);
  }, [hasUncommittedInvalid, ctx]);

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

  function commitImmediate(next: NetworkSettings) {
    setDraft(next);
    const check = validateNetwork(next, advanced);
    if (check.valid) {
      autosave.enqueue(next);
    } else {
      autosave.recordInvalid();
    }
  }

  function updateTextField<K extends keyof NetworkSettings>(key: K, value: NetworkSettings[K]) {
    const next = { ...draft, [key]: value };
    setDraft(next);
    const check = validateNetwork(next, advanced);
    if (check.valid) {
      autosave.schedule(next, 650);
    } else {
      autosave.recordInvalid();
    }
  }

  function blurTextField(field: string) {
    setTouched(current => ({ ...current, [field]: true }));
    const check = validateNetwork(draft, advanced);
    if (check.valid) {
      void autosave.flush();
    }
  }

  function revertLastValid() {
    autosave.discard();
    lastSavedRef.current = state.network;
    setDraft(state.network);
    setTouched({});
  }

  const showRestartBanner = (restartNeeded || Boolean(state.networkRestartRequired)) && zapretRunning;
  function dismissRestartBanner() {
    setRestartNeeded(false);
    if (!ctx.preview) {
      dispatch({ operation: 'dismissRestart', payload: { target: 'network' } });
    }
  }

  async function runNetworkMaintenance(tool: MaintenanceTool) {
    if (ctx.preview || !ctx.invoke) {
      dispatch({ operation: 'maintenance', payload: { tool } });
      return;
    }
    try {
      const response = await ctx.invoke<RestartRequiredResponse | null>({ operation: 'maintenance', payload: { tool } });
      if (response?.restartRequired) {
        promptRestartZapret(ctx, 'Файлы обновлены. Чтобы изменения применились, перезапустите работающий Zapret.');
      }
    } catch {
      // Notice already emitted by adapter.invoke
    }
  }

  const edit = (id: ListId) => () => editList(ctx, id);
  const fakeOptions = (type: 'discord' | 'game') => ctx.preview ? fakes(type)
    : (state.fakeCandidates ?? []).map(name => ({ value: name, label: name }));
  const ipsetLoaded = ctx.preview ? !!state.lists.ipset.trim() : state.network.ipset === 'loaded';

  const dnsOptions = ctx.preview ? dns : liveDns;
  const legacyRemovedDns = !ctx.preview && !!draft.dns && !dnsOptions.some(option => option.value === draft.dns);
  const effectiveDnsOptions = legacyRemovedDns
    ? [{ value: draft.dns, label: 'Профиль удалён — выберите DNS', disabled: true }, ...dnsOptions]
    : dnsOptions;

  return <div className="page settings-page">
    <PageHeader title="Сеть" description="DNS, фильтрация трафика и списки исключений." />
    {showRestartBanner && <Callout tone="warn">
      <strong>Настройки сети сохранены</strong>
      <p>Чтобы новые параметры фильтрации начали действовать, перезапустите активный профиль Zapret.</p>
      <div className="actions" style={{ marginTop: 6 }}>
        <Button kind="primary" icon={RotateCw} disabled={!!state.operation} onClick={() => {
          setRestartNeeded(false);
          dispatch({ operation: 'restartZapret', payload: {} });
        }}>Применить и перезапустить</Button>
        <Button kind="quiet" onClick={dismissRestartBanner}>Позже</Button>
      </div>
    </Callout>}
    {autosave.state.error && <Callout tone="error">
      <strong>Не удалось сохранить настройки сети</strong>
      <p>{autosave.state.error}</p>
      <div className="actions" style={{ marginTop: 6 }}>
        <Button kind="quiet" onClick={autosave.state.retry}>Повторить</Button>
        <Button kind="quiet" onClick={revertLastValid}>Вернуть сохранённые</Button>
      </div>
    </Callout>}
    <Section title="DNS" hint="Изменения сохраняются автоматически после проверки адреса.">
      <Setting label="DNS-профиль" hint={legacyRemovedDns ? 'Ранее выбранный встроенный профиль XBOX DNS удалён. Настройки DNS Windows не изменялись — выберите актуальный профиль.' : undefined}>
        <Select label="DNS-профиль" value={draft.dns} options={effectiveDnsOptions} onChange={value => {
          const next: NetworkSettings = { ...draft, dns: value, doh: value === 'system' ? false : draft.doh };
          if (value === 'custom') setTouched(t => ({ ...t, primary: true }));
          commitImmediate(next);
        }} />
      </Setting>
      {validation.custom && <div className="field-pair">
        <Setting label="Основной DNS"><Input label="Основной DNS" value={draft.primary}
          error={touched.primary ? validation.primaryError : false}
          placeholder="192.0.2.53"
          onChange={event => updateTextField('primary', event.target.value)}
          onBlur={() => blurTextField('primary')} /></Setting>
        <Setting label="Дополнительный DNS"><Input label="Дополнительный DNS" value={draft.secondary}
          error={touched.secondary ? validation.secondaryError : false}
          placeholder="Необязательно"
          onChange={event => updateTextField('secondary', event.target.value)}
          onBlur={() => blurTextField('secondary')} /></Setting>
      </div>}
      <Setting label="DNS over HTTPS" hint={draft.dns === 'system' ? 'Выберите DNS-профиль, чтобы настроить DoH.' : 'Отправлять DNS-запросы через HTTPS.'}>
        <Switch label="DNS over HTTPS" checked={draft.doh && draft.dns !== 'system'} disabled={draft.dns === 'system'}
          onChange={value => {
            if (draft.dns === 'custom' && value) setTouched(t => ({ ...t, dohUrl: true }));
            commitImmediate({ ...draft, doh: value });
          }} />
      </Setting>
      {validation.custom && draft.doh && <Setting label="DoH URL"><Input label="DoH URL" value={draft.dohUrl}
        error={touched.dohUrl ? (validation.dohError || validation.dohSchemeError) : false}
        placeholder="https://dns.example.test/dns-query"
        onChange={event => updateTextField('dohUrl', event.target.value)}
        onBlur={() => blurTextField('dohUrl')} /></Setting>}
    </Section>
    <Section title="IPSet" hint="Ограничивает применение фильтра списком IP-адресов.">
      <Setting label="Режим фильтрации"><Select label="Режим фильтрации IPSet" value={draft.ipset}
        disabled={!ctx.preview && !installed}
        options={[{ value: 'loaded', label: 'Использовать список' }, { value: 'all', label: 'Все адреса' }, { value: 'off', label: 'Выключен' }]}
        onChange={value => commitImmediate({ ...draft, ipset: value })} /></Setting>
      <Setting label="Текущий список" hint={<Status tone={ipsetLoaded ? 'ok' : 'muted'}>{ipsetLoaded ? 'Активен' : 'Не используется'}</Status>}>
        <div className="actions">
          <Button icon={Pencil} disabled={!ctx.preview && !installed} onClick={edit('ipset')}>Редактировать</Button>
          <Button icon={RotateCcw} disabled={!!state.operation || (!ctx.preview && !installed)}
            onClick={() => void runNetworkMaintenance('ipset')}>Обновить</Button>
        </div>
      </Setting>
      <Setting label="Автообновление IPSet" hint="Проверять список при запуске.">
        <Switch label="Автообновление IPSet" checked={draft.autoIpSet} onChange={value => commitImmediate({ ...draft, autoIpSet: value })} />
      </Setting>
      <Setting label="Восстановление списка" hint={ctx.preview ? 'Заменяет текущий демонстрационный список стандартным.' : undefined}>
        <Button disabled={!!state.operation || (!ctx.preview && !installed)} onClick={() => confirm(ctx, 'Восстановить стандартный IPSet?',
          'Изменения текущего списка будут заменены списком Flowseal.', 'Восстановить',
          () => void runNetworkMaintenance('restoreIpSet'), true)}>Восстановить IPSet</Button>
      </Setting>
    </Section>
    <Section title="Игровой режим" hint="GameFilter применяется к выбранным протоколам и диапазонам портов.">
      <Setting label="Режим GameFilter"><Select label="Режим GameFilter" value={draft.game} options={games}
        disabled={!ctx.preview && !state.components.zapret.installation}
        onChange={value => commitImmediate({ ...draft, game: value })} /></Setting>
      {(validation.tcp || validation.udp) && <div className="field-pair">
        {validation.tcp && <Setting label="TCP-порты"><Input label="TCP-порты" value={draft.tcpPorts}
          error={touched.tcpPorts ? validation.tcpError : false}
          onChange={event => updateTextField('tcpPorts', event.target.value)}
          onBlur={() => blurTextField('tcpPorts')} /></Setting>}
        {validation.udp && <Setting label="UDP-порты"><Input label="UDP-порты" value={draft.udpPorts}
          error={touched.udpPorts ? validation.udpError : false}
          onChange={event => updateTextField('udpPorts', event.target.value)}
          onBlur={() => blurTextField('udpPorts')} /></Setting>}
      </div>}
      {(validation.tcp || validation.udp) && <Setting label="Стандартные диапазоны"><Button icon={RotateCcw}
        onClick={() => commitImmediate({ ...draft, tcpPorts: defaultPorts, udpPorts: defaultPorts })}>Восстановить порты</Button></Setting>}
    </Section>
    <Section title="YouTube WS" hint="Может улучшить загрузку видео и снизить скорость соединения.">
      <Setting label="Режим обработки YouTube" hint={compatible ? undefined : 'Текущая сборка не поддерживает YouTube WS.'}>
        <Select label="Режим YouTube WS" value={draft.youtube} options={ws} disabled={!compatible}
          onChange={value => commitImmediate({ ...draft, youtube: value })} />
      </Setting>
      {!ctx.preview && compatible && <Setting label="Штатный режим">
        <Button icon={RotateCcw} onClick={() => commitImmediate({ ...draft, youtube: 'disorder' })}>Восстановить режим</Button>
      </Setting>}
    </Section>
    <Section title="Активные фейки" hint="Файлы Discord UDP и GameFilter UDP." collapsible>
      <Setting label="Discord UDP" hint={state.network.discordFake || undefined}>
        <Select label="Файл Discord UDP" value={draft.discordFake} options={fakeOptions('discord')}
          disabled={!ctx.preview && !installed} onChange={value => commitImmediate({ ...draft, discordFake: value })} />
      </Setting>
      <Setting label="GameFilter UDP" hint={state.network.gameFake || undefined}>
        <Select label="Файл GameFilter UDP" value={draft.gameFake} options={fakeOptions('game')}
          disabled={ctx.preview ? !advanced : !installed} onChange={value => commitImmediate({ ...draft, gameFake: value })} />
      </Setting>
      <Setting label="Стандартные файлы"><Button icon={RotateCcw} disabled={!ctx.preview && !installed} onClick={() => {
        if (ctx.preview) commitImmediate({
          ...draft, discordFake: networkDefaults.discordFake, gameFake: networkDefaults.gameFake,
        });
        else confirm(ctx, 'Восстановить файлы Flowseal?', 'Текущие файлы Active Fakes будут заменены исходными.', 'Восстановить',
          () => void runNetworkMaintenance('restoreFakes'), true);
      }}>Восстановить файлы</Button></Setting>
    </Section>
    <Section title="Списки" hint="Цели проверок, домены и пользовательские исключения." collapsible>
      {(['targets', 'include', 'exclude', 'subnets'] as const).map(id => <Setting key={id} label={listNames[id]}>
        <Button icon={Pencil} disabled={!ctx.preview && !installed} aria-label={'Редактировать · ' + listNames[id]}
          onClick={edit(id)}>Редактировать</Button>
      </Setting>)}
    </Section>
  </div>;
}
