import { ChevronRight, FileCode2 } from 'lucide-react';
import type { MouseEvent } from 'react';
import { missing, resultLabels, resultTones, standardSummary, tcpStatuses, tcpSummary } from '../probe';
import type { CheckResult, ConfigProfile, Mode } from '../model';
import { Checkbox, IconButton, SortHeader, Status } from '../ui/primitives';
import { ScrollArea } from '../ui/ScrollArea';

export type SortField = 'name' | 'status' | 'checked' | 'latency';
export type Sort = { field: SortField; reverse: boolean };

export function ProfileTable({ rows, results, selection, selected, running, mode, sort, onSort, onSelect, onAll, onDetails }: {
  rows: ConfigProfile[]; results: Record<string, CheckResult>; selection: Set<string>; selected: string;
  running: boolean; mode: Mode; sort: Sort; onSort: (field: SortField) => void;
  onSelect: (id: string, event: MouseEvent, checkbox?: boolean) => void; onAll: () => void; onDetails: (profile: ConfigProfile) => void;
}) {
  const count = rows.filter(profile => selection.has(profile.id)).length;
  function header(field: SortField, text: string, className?: string) {
    return <SortHeader className={className} order={sort.field === field ? sort.reverse ? 'descending' : 'ascending' : undefined}
      onClick={() => onSort(field)}>{text}</SortHeader>;
  }
  return <ScrollArea label="Список конфигов" className="config-scroll">
    <table className="config-table" data-mode={mode} aria-label="Результаты проверки конфигов">
      <colgroup><col className="check-col" /><col /><col className="status-col" />
        <col className="coverage-col" />{mode !== 'tcp' && <col className="latency-col" />}<col className="details-col" /></colgroup>
      <thead><tr>
        <th scope="col"><Checkbox label="Выбрать все видимые профили" checked={!!rows.length && count === rows.length ? true : count ? 'mixed' : false}
          disabled={!rows.length} onChange={onAll} /></th>
        {header('name', 'Профиль')}
        {header('status', 'Результат')}
        {header('checked', mode === 'tcp' ? 'OK / Blocked / Fail / Unsup' : 'Доступно', 'metric coverage-cell')}
        {mode !== 'tcp' && header('latency', 'Отклик HTTP', 'metric latency-cell')}
        <th scope="col"><span className="sr-only">Действия</span></th>
      </tr></thead>
      <tbody>{rows.map(profile => {
        const result = results[profile.id];
        const isSelected = selection.has(profile.id);
        const active = selected === profile.id;
        const status = result?.status ?? 'pending';
        const tcp = tcpSummary(result);
        const standard = standardSummary(result);
        return <tr key={profile.id} data-selected={isSelected}
          onClick={event => onSelect(profile.id, event)} onDoubleClick={() => onDetails(profile)}>
          <td><Checkbox label={'Выбрать ' + profile.name} checked={isSelected} onChange={event => {
            event.stopPropagation(); onSelect(profile.id, event, true);
          }} /></td>
          <th scope="row"><button type="button" className="profile-link" title={profile.name}
            aria-pressed={isSelected} onClick={event => { event.stopPropagation(); onSelect(profile.id, event); }}>
            <FileCode2 size={16} aria-hidden />
            <span className="profile-name">{profile.name}<small>{profile.format}</small></span>
            {active && <span className="active-tag" title={running ? 'Активный профиль' : 'Выбранный профиль'}>
              {running ? 'Активный' : 'Выбран'}
            </span>}
          </button></th>
          <td><Status tone={resultTones[status]}>{resultLabels[status]}</Status></td>
          <td className="mono metric coverage-cell">{mode === 'tcp' ? tcp ? tcpStatuses.map(status => tcp[status]).join(' / ') : missing
            : standard ? `${standard.passed} / ${standard.total}` : missing}</td>
          {mode !== 'tcp' && <td className="mono metric latency-cell">{standard?.latency == null ? missing : `${standard.latency} мс`}</td>}
          <td className="details-cell"><IconButton kind="quiet" label={'Подробности · ' + profile.name}
            icon={ChevronRight} onClick={event => { event.stopPropagation(); onDetails(profile); }} /></td>
        </tr>;
      })}</tbody>
    </table>
    {!rows.length && <div className="table-empty"><FileCode2 size={25} aria-hidden />
      <strong>Конфиги не найдены</strong><p>Измените фильтр или проверьте список скрытых профилей.</p></div>}
  </ScrollArea>;
}
