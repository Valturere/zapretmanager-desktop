import { ArrowLeft, ChevronRight, Copy, FileText } from 'lucide-react';
import { useState } from 'react';
import type { ConfigProfile, Mode, ProbeRun } from '../model';
import {
  detailRows, launchMessages, recommendedProfile, resultLabels, resultTones, standardSummary, summaryRows, tcpStatuses, tcpSummary, toTsv,
} from '../probe';
import { Button, SortHeader, Status, Switch } from '../ui/primitives';
import { ScrollArea } from '../ui/ScrollArea';
import { Select } from '../ui/Select';
import { copyText, useWorkspace } from '../workspace';
import type { Workspace } from '../workspace';
import { ProfileDetails } from './ProfileDetails';

const modeLabels: Record<Mode, string> = { connectivity: 'Проверка доступности', tcp: 'TCP 16–20' };
const timestamp = new Intl.DateTimeFormat('ru', { dateStyle: 'short', timeStyle: 'medium' });
type SortKey = 'name' | 'status' | 'passed' | 'latency' | typeof tcpStatuses[number];

export function showProbeReport(ctx: Workspace, mode: Mode, profile?: ConfigProfile, matching?: ProbeRun) {
  const run = profile ? matching : ctx.state.runs[mode];
  if (!profile && !run) return;
  ctx.dialog({
    title: profile && !run ? 'Подробности профиля' : modeLabels[mode], wide: 'report',
    body: close => <ProbeReport initial={run} initialProfile={profile} close={close} />,
  });
}

function getStats(run: ProbeRun, profiles: ConfigProfile[]) {
  const states = profiles.map(profile => run.results[profile.id]?.status);
  return [
    { name: 'Запланировано', value: run.ids.length },
    { name: 'Завершено', value: run.done },
    { name: 'Ошибки запуска', value: states.filter(status => status === 'error').length },
    { name: 'Отменено', value: states.filter(status => status === 'cancelled').length },
    { name: 'Не проверено', value: states.filter(status => !status || status === 'pending').length },
  ];
}

function reportText(run: ProbeRun, profiles: ConfigProfile[], recommendation?: ConfigProfile) {
  return [
    'ZapretManager · отчёт проверки', modeLabels[run.mode], `Zapret ${run.version}`,
    `Начало: ${timestamp.format(new Date(run.startedAt))}`,
    ...(run.endedAt ? [`Завершение: ${timestamp.format(new Date(run.endedAt))}`] : []),
    `Цели: ${run.targets.join(', ')}`,
    getStats(run, profiles).map(item => `${item.name}: ${item.value}`).join(' · '), '', toTsv(summaryRows(run, profiles)), '',
    ...(recommendation ? [`Рекомендуемый профиль: ${recommendation.name}`, ''] : []),
    ...profiles.flatMap(profile => {
      const result = run.results[profile.id];
      return [profile.name, resultLabels[result?.status ?? 'pending'],
        ...(result?.launchFailure ? [result.errorMessage || launchMessages[result.launchFailure]] : []), toTsv(detailRows(result)), ''];
    }),
  ].join('\n');
}

function ProbeReport({ initial, initialProfile, close }: {
  initial?: ProbeRun; initialProfile?: ConfigProfile; close: () => void;
}) {
  const ctx = useWorkspace();
  const current = initial && ctx.state.runs[initial.mode];
  const run = current?.startedAt === initial?.startedAt ? current ?? initial : initial;
  const available = ctx.state.components.zapret.installation?.profiles ?? [];
  const profiles = run ? available : [];
  const [detail, setDetail] = useState(initialProfile?.id);
  const [text, setText] = useState(false);
  const [problems, setProblems] = useState(false);
  const [sort, setSort] = useState<{ key: SortKey; descending: boolean }>({ key: 'name', descending: false });
  const selected = available.find(profile => profile.id === detail) ?? initialProfile;
  const result = detail ? run?.results[detail] : undefined;
  const detailExport = detailRows(result);
  if (!detailExport.length && selected && result) {
    detailExport.push(['Профиль', 'Результат', 'Подробности'], [selected.name, resultLabels[result.status],
      result.launchFailure ? result.errorMessage || launchMessages[result.launchFailure] : '—']);
  }
  const recommended = recommendedProfile(run, profiles, ctx.state.hidden);
  const visible = run ? profiles.filter(profile => !problems || ['partial', 'blocked', 'error', 'unsupported'].includes(run.results[profile.id]?.status ?? ''))
    .sort((a, b) => {
      function value(profile: ConfigProfile) {
        const row = run!.results[profile.id];
        switch (sort.key) {
          case 'name': return profile.name;
          case 'status': return resultLabels[row?.status ?? 'pending'];
          case 'passed': return standardSummary(row)?.passed ?? -1;
          case 'latency': return standardSummary(row)?.latency ?? Number.MAX_SAFE_INTEGER;
          default: return tcpSummary(row)?.[sort.key] ?? -1;
        }
      }
      const av = value(a), bv = value(b);
      return (typeof av === 'number' && typeof bv === 'number' ? av - bv : String(av).localeCompare(String(bv), 'ru', { numeric: true }))
        * (sort.descending ? -1 : 1);
    }) : [];
  const fullText = () => run ? reportText(run, profiles, recommended) : '';
  const copy = (format: 'TSV' | 'text') => {
    const content = format === 'text' ? fullText()
      : detail ? toTsv(detailExport) : run ? toTsv(summaryRows(run, visible)) : '';
    if (content) void copyText(content, ctx.notify, format === 'TSV' ? 'Таблица TSV скопирована' : 'Текстовый отчёт скопирован');
  };
  function header(key: SortKey, label: string) {
    return <SortHeader key={key} order={sort.key === key ? sort.descending ? 'descending' : 'ascending' : undefined}
      onClick={() => setSort({ key, descending: sort.key === key && !sort.descending })}>{label}</SortHeader>;
  }
  return <>
    {run && <div className="probe-meta">
      <div className="probe-time"><strong>Zapret {run.version}</strong>
        <time dateTime={run.startedAt}>{timestamp.format(new Date(run.startedAt))}</time>
        <span>{run.status === 'cancelled' ? 'Проверка отменена' : run.status === 'running' ? 'Проверяется' : 'Проверка завершена'}</span>
      </div>
      <div className="probe-targets" title={run.targets.join(', ')}>Цели ({run.targets.length}) · {run.targets.join(', ')}</div>
      <dl className="probe-stats">{getStats(run, profiles).map(stat => <div key={stat.name}>
        <dt>{stat.name}</dt><dd>{stat.value}</dd>
      </div>)}</dl>
    </div>}
    {text ? <div className="probe-toolbar">
      <Button icon={ArrowLeft} kind="quiet" onClick={() => setText(false)}>К таблице</Button>
      <strong>Полный текстовый отчёт</strong>
    </div> : detail && selected ? <div className="probe-toolbar">
      {run && <Button icon={ArrowLeft} kind="quiet" onClick={() => setDetail(undefined)}>К отчёту</Button>}
      {profiles.length > 1 ? <Select label="Профиль отчёта" value={detail}
        options={profiles.some(profile => profile.id === detail) ? profiles.map(profile => ({ value: profile.id, label: profile.name }))
          : [selected, ...profiles].map(profile => ({ value: profile.id, label: profile.name }))}
        onChange={setDetail} /> : <strong>{selected.name}</strong>}
      <small title={selected.file}>{selected.file}</small>
    </div> : <div className="probe-toolbar">
      {recommended && <button className="recommendation" type="button" onClick={() => setDetail(recommended.id)}>
        Рекомендуем: <strong>{recommended.name}</strong>
      </button>}
      <div className="probe-filter"><span>Только проблемные</span>
        <Switch label="Только проблемные профили" checked={problems} onChange={setProblems} />
      </div>
    </div>}
    <ScrollArea key={text ? 'text' : detail ?? 'summary'} label={text ? 'Текстовый отчёт' : detail ? 'Результаты по целям' : 'Таблица отчёта'}
      className="probe-report-scroll">
      {text ? <pre className="probe-text">{fullText()}</pre>
        : detail ? <ProfileDetails result={result} />
          : run && <table className={`probe-data probe-summary ${run.mode}`} aria-label="Сводка проверки">
            <thead><tr>{header('name', 'Конфиг')}
              {run.mode === 'tcp' ? <>{header('OK', 'OK')}{header('LIKELY_BLOCKED', 'Blocked')}
                {header('FAIL', 'Fail')}{header('UNSUPPORTED', 'Unsup')}{header('status', 'Результат')}</>
                : <>{header('status', 'Результат')}{header('passed', 'Доступно')}{header('latency', 'Отклик HTTP, мс')}</>}
            </tr></thead>
            <tbody>{summaryRows(run, visible).slice(1).map((cells, index) => {
              const profile = visible[index];
              const status = run.results[profile.id]?.status ?? 'pending';
              const statusIndex = run.mode === 'tcp' ? 5 : 1;
              return <tr key={profile.id} data-recommended={recommended?.id === profile.id}>
                <th scope="row"><button title={profile.name} type="button" className="probe-profile"
                  aria-label={'Подробности · ' + profile.name} onClick={() => setDetail(profile.id)}>
                  <span>{profile.name}</span><ChevronRight size={14} aria-hidden />
                </button></th>
                {cells.slice(1).map((cell, i) => <td key={i}>
                  {i + 1 === statusIndex ? <Status tone={resultTones[status]}>{cell}</Status> : cell}
                </td>)}
              </tr>;
            })}</tbody>
          </table>}
      {!detail && !text && !visible.length && <p className="release-state">Профилей с таким фильтром нет.</p>}
    </ScrollArea>
    <footer className="dialog-actions">
      {run && !text && <Button icon={FileText} onClick={() => setText(true)}>Текстовый отчёт</Button>}
      <Button onClick={close}>Закрыть</Button>
      {text ? <Button kind="primary" icon={Copy} onClick={() => copy('text')}>Скопировать текст</Button>
        : <Button kind="primary" icon={Copy} disabled={detail ? !detailExport.length : !visible.length}
          onClick={() => copy('TSV')}>{detail ? 'Скопировать профиль · TSV' : 'Скопировать таблицу · TSV'}</Button>}
    </footer>
  </>;
}
