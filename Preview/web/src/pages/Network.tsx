import { Pencil, RotateCcw } from 'lucide-react';
import type { MaintenanceTool, RestartRequiredResponse } from '../contract';
import { defaultPorts, listNames, networkDefaults } from '../demo';
import { editList } from '../list-editor';
import type { ListId } from '../model';
import { Button, Input, PageHeader, Section, Setting, Status, Switch } from '../ui/primitives';
import { Select } from '../ui/Select';
import { confirm, promptRestartZapret, useDraft, useWorkspace } from '../workspace';
import { FormActions } from './form-parts';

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
  return value.trim().split(/[,\s]+/).every(part => {
    if (!/^\d{1,5}(?:[-–]\d{1,5})?$/.test(part)) return false;
    const [start, end = start] = part.split(/[-–]/).map(Number);
    return start >= 1 && end <= 65535 && start <= end;
  });
}

function validAddress(value: string) {
  if (!value || /[^\da-f.:]/i.test(value)) return false;
  try {
    const url = new URL(value.includes(':') ? `http://[${value}]/` : `http://${value}/`);
    return value.includes(':') ? url.hostname.startsWith('[') : url.hostname === value;
  } catch { return false; }
}

export function Network() {
  const ctx = useWorkspace();
  const { state, dispatch } = ctx;
  const installed = !!state.components.zapret.installation;
  async function persistNetwork(payload: typeof state.network) {
    if (ctx.preview || !ctx.invoke) {
      dispatch({ operation: 'saveNetwork', payload });
      return;
    }
    try {
      const response = await ctx.invoke<RestartRequiredResponse | null>({ operation: 'saveNetwork', payload });
      if (response?.restartRequired) {
        promptRestartZapret(ctx, 'Сетевые параметры сохранены. Чтобы новые правила начали действовать, перезапустите работающий Zapret.');
      }
    } catch {
      // Notice already emitted by adapter.invoke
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
  const { draft, dirty, set, setDraft, reset, save } = useDraft(state.network, payload => { void persistNetwork(payload); });
  const custom = draft.dns === 'custom';
  const capabilities = state.components.zapret.installation?.engine.capabilities;
  const compatible = !!capabilities?.youtubeWs;
  const advanced = !!capabilities?.advancedGameFilter;
  const tcp = advanced && (draft.game === 'all' || draft.game === 'tcp');
  const udp = advanced && (draft.game === 'all' || draft.game === 'udp');
  const primaryError = custom && !validAddress(draft.primary) && 'Укажите корректный IPv4 или IPv6.';
  const secondaryError = custom && !!draft.secondary && !validAddress(draft.secondary) && 'Укажите корректный IPv4 или IPv6.';
  const dohError = custom && draft.doh && !URL.canParse(draft.dohUrl) && 'Укажите полный HTTPS-адрес.';
  const dohSchemeError = custom && draft.doh && URL.canParse(draft.dohUrl) && new URL(draft.dohUrl).protocol !== 'https:' && 'Для DoH требуется HTTPS.';
  const portMessage = 'Укажите порты 1–65535 или диапазоны, например 27000–27200.';
  const tcpError = tcp && !validPorts(draft.tcpPorts) && portMessage;
  const udpError = udp && !validPorts(draft.udpPorts) && portMessage;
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
    <Section title="DNS">
      <Setting label="DNS-профиль" hint={legacyRemovedDns ? 'Ранее выбранный встроенный профиль XBOX DNS удалён. Настройки DNS Windows не изменялись — выберите актуальный профиль.' : undefined}>
        <Select label="DNS-профиль" value={draft.dns} options={effectiveDnsOptions} onChange={value => set('dns', value)} />
      </Setting>
      {custom && <div className="field-pair">
        <Setting label="Основной DNS"><Input label="Основной DNS" value={draft.primary} error={primaryError}
          placeholder="192.0.2.53" onChange={event => set('primary', event.target.value)} /></Setting>
        <Setting label="Дополнительный DNS"><Input label="Дополнительный DNS" value={draft.secondary} error={secondaryError}
          placeholder="Необязательно" onChange={event => set('secondary', event.target.value)} /></Setting>
      </div>}
      <Setting label="DNS over HTTPS" hint={draft.dns === 'system' ? 'Выберите DNS-профиль, чтобы настроить DoH.' : 'Отправлять DNS-запросы через HTTPS.'}>
        <Switch label="DNS over HTTPS" checked={draft.doh && draft.dns !== 'system'} disabled={draft.dns === 'system'} onChange={value => set('doh', value)} />
      </Setting>
      {custom && draft.doh && <Setting label="DoH URL"><Input label="DoH URL" value={draft.dohUrl} error={dohError || dohSchemeError}
        placeholder="https://dns.example.test/dns-query" onChange={event => set('dohUrl', event.target.value)} /></Setting>}
    </Section>
    <Section title="IPSet" hint="Ограничивает применение фильтра списком IP-адресов.">
      <Setting label="Режим фильтрации"><Select label="Режим фильтрации IPSet" value={draft.ipset}
        disabled={!ctx.preview && !installed}
        options={[{ value: 'loaded', label: 'Использовать список' }, { value: 'all', label: 'Все адреса' }, { value: 'off', label: 'Выключен' }]}
        onChange={value => set('ipset', value)} /></Setting>
      <Setting label="Текущий список" hint={<Status tone={ipsetLoaded ? 'ok' : 'muted'}>{ipsetLoaded ? 'Активен' : 'Не используется'}</Status>}>
        <div className="actions">
          <Button icon={Pencil} disabled={!ctx.preview && !installed} onClick={edit('ipset')}>Редактировать</Button>
          <Button icon={RotateCcw} disabled={!!state.operation || (!ctx.preview && !installed)}
            onClick={() => void runNetworkMaintenance('ipset')}>Обновить</Button>
        </div>
      </Setting>
      <Setting label="Автообновление IPSet" hint="Проверять список при запуске.">
        <Switch label="Автообновление IPSet" checked={draft.autoIpSet} onChange={value => set('autoIpSet', value)} />
      </Setting>
      <Setting label="Восстановление списка" hint={ctx.preview ? 'Заменяет текущий демонстрационный список стандартным.' : undefined}>
        <Button disabled={!!state.operation || (!ctx.preview && !installed)} onClick={() => confirm(ctx, 'Восстановить стандартный IPSet?',
          'Изменения текущего списка будут заменены списком Flowseal.', 'Восстановить',
          () => void runNetworkMaintenance('restoreIpSet'), true)}>Восстановить IPSet</Button>
      </Setting>
    </Section>
    <Section title="Игровой режим" hint="GameFilter применяется к выбранным протоколам и диапазонам портов.">
      <Setting label="Режим GameFilter"><Select label="Режим GameFilter" value={draft.game} options={games}
        disabled={!ctx.preview && !state.components.zapret.installation} onChange={value => set('game', value)} /></Setting>
      {(tcp || udp) && <div className="field-pair">
        {tcp && <Setting label="TCP-порты"><Input label="TCP-порты" value={draft.tcpPorts} error={tcpError} onChange={event => set('tcpPorts', event.target.value)} /></Setting>}
        {udp && <Setting label="UDP-порты"><Input label="UDP-порты" value={draft.udpPorts} error={udpError} onChange={event => set('udpPorts', event.target.value)} /></Setting>}
      </div>}
      {(tcp || udp) && <Setting label="Стандартные диапазоны"><Button icon={RotateCcw}
        onClick={() => setDraft(value => ({ ...value, tcpPorts: defaultPorts, udpPorts: defaultPorts }))}>Восстановить порты</Button></Setting>}
    </Section>
    <Section title="YouTube WS" hint="Может улучшить загрузку видео и снизить скорость соединения.">
      <Setting label="Режим обработки YouTube" hint={compatible ? undefined : 'Текущая сборка не поддерживает YouTube WS.'}>
        <Select label="Режим YouTube WS" value={draft.youtube} options={ws} disabled={!compatible} onChange={value => set('youtube', value)} />
      </Setting>
      {!ctx.preview && compatible && <Setting label="Штатный режим">
        <Button icon={RotateCcw} onClick={() => set('youtube', 'disorder')}>Восстановить режим</Button>
      </Setting>}
    </Section>
    <Section title="Активные фейки" hint="Файлы Discord UDP и GameFilter UDP." collapsible>
      <Setting label="Discord UDP" hint={state.network.discordFake || undefined}>
        <Select label="Файл Discord UDP" value={draft.discordFake} options={fakeOptions('discord')}
          disabled={!ctx.preview && !installed} onChange={value => set('discordFake', value)} />
      </Setting>
      <Setting label="GameFilter UDP" hint={state.network.gameFake || undefined}>
        <Select label="Файл GameFilter UDP" value={draft.gameFake} options={fakeOptions('game')}
          disabled={ctx.preview ? !advanced : !installed} onChange={value => set('gameFake', value)} />
      </Setting>
      <Setting label="Стандартные файлы"><Button icon={RotateCcw} disabled={!ctx.preview && !installed} onClick={() => {
        if (ctx.preview) setDraft(value => ({
          ...value, discordFake: networkDefaults.discordFake, gameFake: networkDefaults.gameFake,
        }));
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
    <FormActions label="Сохранить настройки сети" dirty={dirty}
      invalid={!!(state.operation || primaryError || secondaryError || dohError || dohSchemeError || tcpError || udpError)}
      save={save} reset={reset} />
  </div>;
}
