import { ArrowDownToLine, FileText, Play, Search, ServerCog } from 'lucide-react';
import { useRef, useState } from 'react';
import { profiles, targetPresets } from '../demo';
import { editList } from '../list-editor';
import { probeReport, resultLabels } from '../mock';
import type { Mode } from '../model';
import { Button, Callout, Input, PageHeader, Progress, Segmented, Status } from '../ui/primitives';
import { Select } from '../ui/Select';
import { confirm, installService, openReport, useWorkspace } from '../workspace';
import { showDetails, showHidden } from './ProfileDetails';
import { ProfileTable } from './ProfileTable';
import type { Sort, SortField } from './ProfileTable';

const modes = [{ value: 'connectivity', label: 'Доступность' }, { value: 'tcp', label: 'TCP 16–20' }];
const sets = [
  { value: 'all', label: 'Все домены' }, { value: 'youtube', label: 'YouTube' },
  { value: 'discord', label: 'Discord' }, { value: 'cloudflare', label: 'Cloudflare' }, { value: 'custom', label: 'Пользовательские цели' },
];
const families = [
  { value: 'current', label: 'Текущее поколение' }, { value: 'all', label: 'Все поколения' },
  { value: '1', label: 'Zapret 1.x' }, { value: '2', label: 'Zapret 2.x' },
];
const nameCollator = new Intl.Collator('en', { numeric: true, ignorePunctuation: true });
const statusCollator = new Intl.Collator('ru');

export function Profiles() {
  const ctx = useWorkspace();
  const { state, dispatch } = ctx;
  const installed = state.components.zapret.installed;
  const family = installed?.startsWith('2.') ? '2' : '1';
  const [mode, setMode] = useState<Mode>(state.run?.mode ?? 'connectivity');
  const [targetSet, setTargetSet] = useState('all');
  const [familyFilter, setFamilyFilter] = useState('current');
  const [query, setQuery] = useState('');
  const [selection, setSelection] = useState(new Set([state.activeProfile]));
  const [sort, setSort] = useState<Sort>({ field: 'name', reverse: false });
  const anchor = useRef(state.activeProfile);
  const run = state.run;
  const busy = run?.status === 'running';
  const results = state.results[mode];
  const visible = installed ? profiles.filter(profile => !state.hidden.includes(profile.id)) : [];
  const group = familyFilter === 'current' ? family : familyFilter;
  const rows = visible.filter(profile => (group === 'all' || profile.family === group)
    && profile.name.toLocaleLowerCase().includes(query.trim().toLocaleLowerCase())).sort((a, b) => {
    const { field, reverse } = sort;
    if (field === 'name') return nameCollator.compare(a.name, b.name) * (reverse ? -1 : 1);
    function metric(id: string, key: Exclude<SortField, 'name'>) {
      const result = results[id];
      switch (key) {
        case 'status': return resultLabels[result?.status ?? 'pending'];
        case 'checked': return mode === 'tcp' ? result?.counts?.OK ?? -1 : result?.checked ?? -1;
        case 'latency': return result?.latency ?? Number.MAX_SAFE_INTEGER;
      }
    }
    const first = metric(a.id, field);
    const second = metric(b.id, field);
    return (typeof first === 'number' && typeof second === 'number' ? first - second
      : statusCollator.compare(String(first), String(second))) * (reverse ? -1 : 1);
  });
  const selected = rows.filter(profile => selection.has(profile.id));
  const compatible = selected.filter(profile => profile.family === family);
  const single = selected.length === 1 ? compatible[0] : undefined;
  const custom = state.lists.targets.split(/\r?\n/).map(line => line.trim()).filter(line => line && !line.startsWith('#'));
  const targets = targetSet === 'all' ? [...new Set([...Object.values(targetPresets).flat(), ...custom])]
    : targetSet === 'custom' ? custom : targetPresets[targetSet as keyof typeof targetPresets];
  const best = Object.entries(results).filter(([id, result]) => result.status === 'success' && !state.hidden.includes(id))
    .sort((a, b) => (a[1].latency ?? Infinity) - (b[1].latency ?? Infinity))[0];
  const recommendation = best && profiles.find(profile => profile.id === best[0]);

  function start(all: boolean) {
    const ids = (all ? visible.filter(profile => profile.family === family) : compatible).map(profile => profile.id);
    dispatch({ operation: 'runProbe', payload: { mode, ids, targets } });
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
      <Button icon={FileText} disabled={!Object.keys(results).length} onClick={() => openReport(ctx, 'Отчёт проверки', probeReport(state, mode))}>Отчёт</Button>
    </PageHeader>
    <div className="config-controls">
      <Segmented label="Режим проверки" items={modes} value={mode} onChange={value => setMode(value as Mode)} />
      <Select label="Цели проверки" value={targetSet} options={sets} onChange={setTargetSet} />
      <div className="actions probe-actions">
        <Button aria-label="Проверить выбранные" title="Проверить выбранные" className="probe-selected"
          disabled={!compatible.length || busy || !!state.operation || !targets.length} onClick={() => start(false)}>
          Проверить<span aria-hidden>выбранные</span>
        </Button>
        <Button kind="primary" icon={Play} disabled={!installed || !visible.some(profile => profile.family === family) || busy || !!state.operation || !targets.length}
          onClick={() => start(true)}>Проверить все</Button>
      </div>
    </div>
    {state.network.youtube !== 'off' && (targetSet === 'youtube' || targetSet === 'all') &&
      <Callout>Режим YouTube WS может влиять на достоверность отдельных YouTube-тестов.</Callout>}
    {!installed && !busy && <Callout><span>Для проверки профилей нужен Zapret. </span>
      <Button kind="quiet" icon={ArrowDownToLine} onClick={() => ctx.navigate('components')}>Открыть компоненты</Button></Callout>}
    <section className="config-region" aria-label="Конфиги">
      <div className="table-toolbar">
        <div className="search-field"><Search size={15} aria-hidden /><Input label="Найти профиль" type="search" value={query}
          placeholder="Найти профиль" onChange={event => setQuery(event.target.value)} /></div>
        <Select label="Поколение профилей" value={familyFilter} options={families} onChange={setFamilyFilter} />
        <div className="actions profile-actions">
          <Button icon={Play} disabled={!single || busy || !!state.operation}
            onClick={() => dispatch({ operation: 'startZapret', payload: { profile: single!.id } })}>Запустить</Button>
          <Button icon={ServerCog} disabled={!single || busy || !!state.operation}
            onClick={() => installService(ctx, single!.id)}>Служба</Button>
          <Select label="Действия с конфигами" value="actions" options={[
            { value: 'actions', label: 'Действия', disabled: true },
            { value: 'choose', label: 'Выбрать профиль', disabled: !single },
            { value: 'hide', label: 'Скрыть выбранные', disabled: !selected.length || busy },
            { value: 'hidden', label: `Скрытые профили (${state.hidden.length})` },
            { value: 'edit', label: 'Редактировать цели' },
          ]} onChange={profileAction} />
        </div>
      </div>
      <ProfileTable rows={rows} results={results} selection={selection} selected={state.activeProfile}
        running={state.zapret === 'running' || state.zapret === 'service'} mode={mode} sort={sort} onSort={sortBy}
        onSelect={select} onAll={() => setSelection(selected.length === rows.length ? new Set() : new Set(rows.map(profile => profile.id)))}
        onDetails={profile => showDetails(ctx, mode, profile)} />
      <div className="table-footer">
        {busy ? <><div className="table-progress"><strong>Проверено {run.done} из {run.ids.length}</strong><Progress done={run.done}
          total={run.ids.length} label="Проверка конфигов" /></div>
          <Button onClick={() => dispatch({ operation: 'cancelProbe', payload: {} })}>Отменить</Button></>
          : <><span>{rows.length} профилей<span className="selection-count"> · Выбрано: {selected.length}</span></span>
            {run?.mode === mode && run.status === 'cancelled' ? <Status>Отменено · {run.done} из {run.ids.length}</Status>
              : recommendation && <button className="recommendation" type="button" onClick={() => showDetails(ctx, mode, recommendation)}>
                Рекомендуем: <strong>{recommendation.name}</strong></button>}</>}
      </div>
    </section>
  </div>;
}
