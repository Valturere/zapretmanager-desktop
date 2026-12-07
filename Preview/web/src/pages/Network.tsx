import { Pencil, RotateCcw } from 'lucide-react';
import { defaultPorts, listNames, networkDefaults } from '../demo';
import { editList } from '../list-editor';
import type { ListId } from '../model';
import { Button, Input, PageHeader, Section, Setting, Status, Switch } from '../ui/primitives';
import { Select } from '../ui/Select';
import { confirm, useDraft, useWorkspace } from '../workspace';
import { FormActions } from './form-parts';

const dns = [
  { value: 'system', label: 'Как в Windows' }, { value: 'cloudflare', label: 'Cloudflare · 1.1.1.1' },
  { value: 'google', label: 'Google · 8.8.8.8' }, { value: 'quad9', label: 'Quad9 · 9.9.9.9' },
  { value: 'adguard', label: 'AdGuard · 94.140.14.14' }, { value: 'custom', label: 'Пользовательский DNS' },
];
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
  const { draft, dirty, set, setDraft, reset, save } = useDraft(state.network, payload => dispatch({ operation: 'saveNetwork', payload }));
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

  return <div className="page settings-page">
    <PageHeader title="Сеть" description="DNS, фильтрация трафика и списки исключений." />
    <Section title="DNS">
      <Setting label="DNS-профиль"><Select label="DNS-профиль" value={draft.dns} options={dns} onChange={value => set('dns', value)} /></Setting>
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
        options={[{ value: 'loaded', label: 'Использовать список' }, { value: 'all', label: 'Все адреса' }, { value: 'off', label: 'Выключен' }]}
        onChange={value => set('ipset', value)} /></Setting>
      <Setting label="Текущий список" hint={<Status tone={state.lists.ipset.trim() ? 'ok' : 'muted'}>{state.lists.ipset.trim() ? 'Загружен' : 'Пуст'}</Status>}>
        <div className="actions">
          <Button icon={Pencil} onClick={edit('ipset')}>Редактировать</Button>
          <Button icon={RotateCcw} disabled={!!state.operation} onClick={() => dispatch({ operation: 'maintenance', payload: { tool: 'ipset' } })}>Обновить</Button>
        </div>
      </Setting>
      <Setting label="Автообновление IPSet" hint="Проверять список при запуске.">
        <Switch label="Автообновление IPSet" checked={draft.autoIpSet} onChange={value => set('autoIpSet', value)} />
      </Setting>
      <Setting label="Восстановление списка" hint="Заменяет текущий демонстрационный список стандартным.">
        <Button disabled={!!state.operation} onClick={() => confirm(ctx, 'Восстановить стандартный IPSet?',
          'Изменения текущего демонстрационного списка будут заменены.', 'Восстановить',
          () => dispatch({ operation: 'maintenance', payload: { tool: 'restoreIpSet' } }), true)}>Восстановить IPSet</Button>
      </Setting>
    </Section>
    <Section title="Игровой режим" hint="GameFilter применяется к выбранным протоколам и диапазонам портов.">
      <Setting label="Режим GameFilter"><Select label="Режим GameFilter" value={draft.game} options={games} onChange={value => set('game', value)} /></Setting>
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
    </Section>
    <Section title="Активные фейки" hint="Файлы Discord UDP и GameFilter UDP." collapsible>
      <Setting label="Discord UDP" hint={`Сохранён: ${state.network.discordFake}`}>
        <Select label="Файл Discord UDP" value={draft.discordFake} options={fakes('discord')} onChange={value => set('discordFake', value)} />
      </Setting>
      <Setting label="GameFilter UDP" hint={advanced ? `Сохранён: ${state.network.gameFake}` : 'Расширенные параметры недоступны для текущей сборки.'}>
        <Select label="Файл GameFilter UDP" value={draft.gameFake} options={fakes('game')} disabled={!advanced} onChange={value => set('gameFake', value)} />
      </Setting>
      <Setting label="Стандартные файлы"><Button icon={RotateCcw} onClick={() => setDraft(value => ({
        ...value, discordFake: networkDefaults.discordFake, gameFake: networkDefaults.gameFake,
      }))}>Восстановить файлы</Button></Setting>
    </Section>
    <Section title="Списки" hint="Цели проверок, домены и пользовательские исключения." collapsible>
      {(['targets', 'include', 'exclude', 'subnets'] as const).map(id => <Setting key={id} label={listNames[id]}>
        <Button icon={Pencil} aria-label={'Редактировать · ' + listNames[id]} onClick={edit(id)}>Редактировать</Button>
      </Setting>)}
    </Section>
    <FormActions label="Сохранить настройки сети" dirty={dirty} invalid={!!(primaryError || secondaryError || dohError || dohSchemeError || tcpError || udpError)}
      save={save} reset={reset} />
  </div>;
}
