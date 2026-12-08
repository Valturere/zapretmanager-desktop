import { ArrowDownToLine, FileText, Play, Plus, Search, ServerCog, Trash2 } from 'lucide-react';
import { useRef, useState } from 'react';
import { targetPresets } from '../demo';
import { editList } from '../list-editor';
import { isPingOnly } from '../demo-probe';
import { activeProbe, recommendedProfile, resultLabels, standardSummary, targetsMatch, tcpSummary } from '../probe';
import type { Mode, TargetGroupOption } from '../model';
import { Button, Callout, Input, PageHeader, Progress, Segmented, Status } from '../ui/primitives';
import { ScrollArea } from '../ui/ScrollArea';
import { Select } from '../ui/Select';
import { confirm, installService, useWorkspace } from '../workspace';
import type { Workspace } from '../workspace';
import { TextLines } from './form-parts';
import { showHidden } from './ProfileDetails';
import { showProbeReport } from './ProbeReport';
import { ProfileTable } from './ProfileTable';
import type { Sort, SortField } from './ProfileTable';

const modes = [{ value: 'connectivity', label: 'Доступность' }, { value: 'tcp', label: 'TCP 16–20' }];
const previewSets = [
  { value: 'all', label: 'Все домены' }, { value: 'youtube', label: 'YouTube' },
  { value: 'discord', label: 'Discord' }, { value: 'cloudflare', label: 'Cloudflare' }, { value: 'custom', label: 'Пользовательские цели' },
];
const nameCollator = new Intl.Collator('en', { numeric: true, ignorePunctuation: true });
const statusCollator = new Intl.Collator('ru');

function TargetGroupsDialog({ initial, close, save }: {
  initial: TargetGroupOption[];
  close: () => void;
  save: (groups: { id?: string; name: string; targetsText: string }[]) => Promise<void>;
}) {
  const [items, setItems] = useState(initial.map(item => ({ id: item.id, name: item.name, targetsText: item.targetsText })));
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState('');

  function add() {
    setItems(current => [...current, { id: '', name: `Группа ${current.length + 1}`, targetsText: 'example.com' }]);
  }

  function update(index: number, patch: Partial<{ name: string; targetsText: string }>) {
    setItems(current => current.map((item, idx) => idx === index ? { ...item, ...patch } : item));
  }

  function remove(index: number) {
    setItems(current => current.filter((_, idx) => idx !== index));
  }

  async function submit() {
    setSaving(true);
    setError('');
    try {
      await save(items);
      close();
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Не удалось сохранить группы целей.');
    } finally {
      setSaving(false);
    }
  }

  return <>
    <ScrollArea label="Пользовательские группы целей" className="report-scroll">
      <div className="dialog-content" style={{ display: 'grid', gap: 12 }}>
        {!items.length && <p className="muted">Пользовательские группы ещё не добавлены. Вы можете создать группу с доменами, URL или PING-целями.</p>}
        {items.map((item, index) => <div key={index} style={{ display: 'grid', gap: 8, padding: 12, border: '1px solid var(--border)', borderRadius: 10 }}>
          <div style={{ display: 'flex', gap: 8, alignItems: 'center' }}>
            <Input label="Название группы" value={item.name} placeholder="Например: Игры или Видео"
              onChange={event => update(index, { name: event.target.value })} />
            <Button icon={Trash2} kind="quiet" onClick={() => remove(index)}>Удалить</Button>
          </div>
          <TextLines label="Цели проверки" value={item.targetsText} placeholder="example.com, https://example.com, PING:1.1.1.1"
            onChange={value => update(index, { targetsText: value })} />
        </div>)}
        <div><Button icon={Plus} onClick={add}>Добавить группу</Button></div>
        {error && <p className="field-error" role="status">{error}</p>}
      </div>
    </ScrollArea>
    <footer className="dialog-actions">
      <Button disabled={saving} onClick={close}>Отмена</Button>
      <Button kind="primary" busy={saving} disabled={saving} onClick={() => void submit()}>Сохранить группы</Button>
    </footer>
  </>;
}

function openTargetGroups(ctx: Workspace) {
  const customGroups = (ctx.state.targetGroups ?? []).filter(group => group.custom);
  ctx.dialog({
    title: 'Пользовательские группы целей',
    description: 'Встроенные группы сохраняются автоматически. Здесь можно добавить, изменить или удалить свои наборы целей.',
    wide: true,
    body: close => <TargetGroupsDialog initial={customGroups} close={close} save={async groups => {
      if (ctx.invoke) await ctx.invoke({ operation: 'saveTargetGroups', payload: { groups } });
      else ctx.dispatch({ operation: 'saveTargetGroups', payload: { groups } });
    }} />,
  });
}

export function Profiles() {
  const ctx = useWorkspace();
  const { state, dispatch } = ctx;
  const installed = state.components.zapret.installation;
  const progress = activeProbe(state);
  const [mode, setMode] = useState<Mode>(progress?.mode ?? 'connectivity');
  const [targetSet, setTargetSet] = useState('all');
  const [query, setQuery] = useState('');
  const [selection, setSelection] = useState(new Set([state.activeProfile]));
  const [sort, setSort] = useState<Sort>({ field: 'name', reverse: false });
  const anchor = useRef(state.activeProfile);
  const run = state.runs[mode];
  const liveGroups = state.targetGroups?.length
    ? state.targetGroups.map(group => ({ value: group.id, label: group.name }))
    : [{ value: 'all', label: 'Все домены' }];
  const groupOptions = ctx.preview ? previewSets : liveGroups;
  const activeTargetSet = groupOptions.some(option => option.value === targetSet) ? targetSet : 'all';
  const visible = installed?.profiles.filter(profile => !state.hidden.includes(profile.id)) ?? [];
  const custom = state.lists.targets.split(/\r?\n/).map(line => line.trim()).filter(line => line && !line.startsWith('#'));
  const rawTargets = activeTargetSet === 'all' ? [...Object.values(targetPresets).flat(), ...custom]
    : activeTargetSet === 'custom' ? custom : (targetPresets[activeTargetSet as keyof typeof targetPresets] ?? []);
  const targets = ctx.preview ? [...new Set(rawTargets)].filter(name => mode !== 'tcp' || !isPingOnly(name)) : [];
  const matchingRun = run && (ctx.preview
    ? targetsMatch(run.targets, targets)
    : mode === 'tcp' || !run.targetGroup || run.targetGroup === activeTargetSet) ? run : undefined;
  const targetsMissing = ctx.preview && !targets.length;
  const results = matchingRun?.results ?? {};
  const rows = visible.filter(profile => profile.name.toLocaleLowerCase().includes(query.trim().toLocaleLowerCase())).sort((a, b) => {
    const { field, reverse } = sort;
    if (field === 'name') return nameCollator.compare(a.name, b.name) * (reverse ? -1 : 1);
    function metric(id: string, key: Exclude<SortField, 'name'>) {
      const result = results[id];
      switch (key) {
        case 'status': return resultLabels[result?.status ?? 'pending'];
        case 'checked': return mode === 'tcp' ? tcpSummary(result)?.OK ?? -1 : standardSummary(result)?.passed ?? -1;
        case 'latency': return standardSummary(result)?.latency ?? Number.MAX_SAFE_INTEGER;
      }
    }
    const first = metric(a.id, field);
    const second = metric(b.id, field);
    return (typeof first === 'number' && typeof second === 'number' ? first - second
      : statusCollator.compare(String(first), String(second))) * (reverse ? -1 : 1);
  });
  const selected = rows.filter(profile => selection.has(profile.id));
  const single = selected.length === 1 ? selected[0] : undefined;
  const recommendation = recommendedProfile(matchingRun, visible, state.hidden);

  function start(all: boolean) {
    const ids = (all ? visible : selected).map(profile => profile.id);
    dispatch({
      operation: 'runProbe',
      payload: { mode, ids, targets, targetGroup: mode === 'connectivity' ? activeTargetSet : undefined },
    });
  }

  function select(id: string, event: { ctrlKey: boolean; metaKey: boolean; shiftKey: boolean }, checkbox = false) {
    const additive = event.ctrlKey || event.metaKey || checkbox;
    if (event.shiftKey) {
      const from = rows.findIndex(profile => profile.id === anchor.current);
      const to = rows.findIndex(profile => profile.id === id);
      if (from >= 0 && to >= 0) {
        const range = rows.slice(Math.min(from, to), Math.max(from, to) + 1).map(profile => profile.id);
        setSelection(additive ? new Set([...selection, ...range]) : new Set(range));
        return;
      }
    }
    anchor.current = id;
    if (!additive) setSelection(new Set([id]));
    else {
      const next = new Set(selection);
      if (next.has(id)) next.delete(id);
      else next.add(id);
      setSelection(next);
    }
  }

  function sortBy(field: SortField) {
    setSort({ field, reverse: field === sort.field && !sort.reverse });
  }

  function profileAction(value: string) {
    if (value === 'hidden') showHidden(ctx);
    if (value === 'edit') editList(ctx, 'targets');
    if (value === 'groups') openTargetGroups(ctx);
    if (value === 'choose' && single) {
      dispatch({ operation: 'selectProfile', payload: { id: single.id } });
      ctx.notify('Профиль выбран');
    }
    if (value === 'hide') confirm(ctx, 'Скрыть выбранные профили?',
      'Их можно в любой момент вернуть через меню «Действия».', 'Скрыть', () => {
        dispatch({ operation: 'setHidden', payload: { ids: selected.map(profile => profile.id), hidden: true } });
        setSelection(new Set());
      });
  }

  return <div className="page profiles-page">
    <PageHeader title="Конфиги" description="Проверяйте профили и выбирайте подходящий для своей сети.">
      <Button icon={FileText} disabled={!run && !(state.probeHistory?.length)} onClick={() => showProbeReport(ctx, mode)}>Отчёт</Button>
    </PageHeader>
    <div className="config-controls">
      <Segmented label="Режим проверки" items={modes} value={mode} onChange={value => setMode(value as Mode)} />
      {(ctx.preview || mode === 'connectivity') && <Select label="Цели проверки" value={activeTargetSet} options={groupOptions} onChange={setTargetSet} />}
      <div className="actions probe-actions">
        <Button aria-label="Проверить выбранные" title="Проверить выбранные" className="probe-selected"
          disabled={!selected.length || !!progress || !!state.operation || targetsMissing} onClick={() => start(false)}>
          Проверить<span aria-hidden>выбранные</span>
        </Button>
        <Button kind="primary" icon={Play} disabled={!installed || !visible.length || !!progress || !!state.operation || targetsMissing}
          onClick={() => start(true)}>Проверить все</Button>
      </div>
    </div>
    {state.network.youtube !== 'off' && (targetSet === 'youtube' || targetSet === 'all') &&
      <Callout>Режим YouTube WS может влиять на достоверность отдельных YouTube-тестов.</Callout>}
    {!installed && <Callout><span>Для проверки профилей нужен Zapret. </span>
      <Button kind="quiet" icon={ArrowDownToLine} onClick={() => ctx.navigate('components')}>Открыть компоненты</Button></Callout>}
    <section className="config-region" aria-label="Конфиги">
      <div className="table-toolbar">
        <div className="search-field"><Search size={15} aria-hidden /><Input label="Найти профиль" type="search" value={query}
          placeholder="Найти профиль" onChange={event => setQuery(event.target.value)} /></div>
        <div className="actions profile-actions">
          <Button icon={Play} disabled={!single || !!progress || !!state.operation}
            onClick={() => dispatch({ operation: 'startZapret', payload: { profile: single!.id } })}>Запустить</Button>
          <Button icon={ServerCog} disabled={!single || !!progress || !!state.operation}
            onClick={() => installService(ctx, single!.id)}>Служба</Button>
          <Select label="Действия с конфигами" value="actions" options={[
            { value: 'actions', label: 'Действия', disabled: true },
            { value: 'choose', label: 'Выбрать профиль', disabled: !single },
            { value: 'hide', label: 'Скрыть выбранные', disabled: !selected.length || !!progress },
            { value: 'hidden', label: `Скрытые профили (${state.hidden.length})` },
            { value: 'edit', label: 'Редактировать цели', disabled: !installed },
            ...(!ctx.preview ? [{ value: 'groups', label: 'Группы целей…' }] : []),
          ]} onChange={profileAction} />
        </div>
      </div>
      <ProfileTable rows={rows} results={results} selection={selection} selected={state.activeProfile}
        running={state.zapret === 'running' || state.zapret === 'service'} mode={mode} sort={sort} onSort={sortBy}
        onSelect={select} onAll={() => setSelection(selected.length === rows.length ? new Set() : new Set(rows.map(profile => profile.id)))}
        onDetails={profile => showProbeReport(ctx, mode, profile, matchingRun)} />
      <div className="table-footer">
        {progress ? <><div className="table-progress"><strong>Проверено {progress.done} из {progress.ids.length}</strong><Progress done={progress.done}
          total={progress.ids.length} label="Проверка конфигов" /></div>
          <Button onClick={() => dispatch({ operation: 'cancelProbe', payload: {} })}>Отменить</Button></>
          : <><span>{rows.length} профилей<span className="selection-count"> · Выбрано: {selected.length}</span></span>
            {recommendation && <button className="recommendation" type="button" onClick={() => showProbeReport(ctx, mode, recommendation, matchingRun)}>
              Рекомендуем: <strong>{recommendation.name}</strong></button>}
            {!recommendation && matchingRun?.status === 'cancelled' &&
              <Status>Отменено · {matchingRun.done} из {matchingRun.ids.length}</Status>}</>}
      </div>
    </section>
  </div>;
}
