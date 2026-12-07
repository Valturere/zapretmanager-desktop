import { RotateCcw } from 'lucide-react';
import type { CheckResult } from '../model';
import { launchMessages, missing, protocolLabels, resultLabels, resultTones, standardColumns, standardSummary, standardValue, verdictTones } from '../probe';
import { Button, Callout, Status } from '../ui/primitives';
import { ScrollArea } from '../ui/ScrollArea';
import type { Workspace } from '../workspace';

export function ProfileDetails({ result }: { result?: CheckResult }) {
  const status = result?.status ?? 'pending';
  const latency = standardSummary(result)?.latency;
  const columns = result?.standard ? standardColumns(result.standard) : [];
  return <>
    <div className="detail-result">
      <Status tone={resultTones[status]}>{resultLabels[status]}</Status>
      {latency != null && <span className="mono">Отклик HTTP · {latency} мс</span>}
    </div>
    {result?.launchFailure && <Callout tone="error">
      <strong>{result.errorMessage || launchMessages[result.launchFailure]}</strong>
      <p>Причина не подтверждена. Проверьте конфликты служб, журнал защиты, карантин и целостность файлов из официального релиза.</p>
    </Callout>}
    {result?.standard && <table className="probe-data standard" aria-label="Доступность по целям">
      <thead><tr><th scope="col">Цель</th>{columns.map(key => <th scope="col" key={key}>{protocolLabels[key]}</th>)}</tr></thead>
      <tbody>{result.standard.map(row => <tr key={row.target}>
        <th scope="row">{row.target}</th>
        {columns.map(key => {
          const sample = row.checks[key];
          return <td key={key} data-tone={sample ? verdictTones[sample.status] : 'muted'}>{standardValue(sample, key)}</td>;
        })}
      </tr>)}</tbody>
    </table>}
    {result?.tcp && <table className="probe-data tcp-detail" aria-label="Протоколы TCP 16–20">
      <thead><tr>{['Цель', 'Протокол', 'HTTP-код', 'Отправлено, байт', 'Получено, байт', 'Время, мс', 'Статус'].map(label =>
        <th scope="col" key={label}>{label}</th>)}</tr></thead>
      <tbody>{result.tcp.map((test, index) => <tr key={test.target + test.protocol}
        data-target-start={index === 0 || result.tcp![index - 1].target !== test.target}>
        <th scope="row">{test.target}</th><td>{protocolLabels[test.protocol]}</td><td>{test.httpCode ?? missing}</td>
        <td className="mono">{test.sentBytes ?? missing}</td><td className="mono">{test.receivedBytes ?? missing}</td>
        <td className="mono">{test.timeMs ?? missing}</td><td data-tone={verdictTones[test.status]}>{test.status}</td>
      </tr>)}</tbody>
    </table>}
    {!result?.standard && !result?.tcp && !result?.launchFailure &&
      <p className="muted">{status === 'cancelled' ? 'Проверка отменена до получения результатов этого профиля.'
        : status === 'testing' ? 'Получаем результаты проверок.' : 'Для выбранных целей результатов пока нет.'}</p>}
  </>;
}

export function showHidden(ctx: Workspace) {
  ctx.dialog({
    title: 'Скрытые конфиги',
    description: 'Верните в таблицу отдельные профили или весь список.',
    body: close => <HiddenList ctx={ctx} close={close} />,
  });
}

function HiddenList({ ctx, close }: { ctx: Workspace; close: () => void }) {
  const hidden = ctx.state.components.zapret.installation?.profiles.filter(profile => ctx.state.hidden.includes(profile.id)) ?? [];
  return <>
    <ScrollArea label="Скрытые профили" className="detail-scroll hidden-scroll">
      <div className="dialog-content">
        {!hidden.length && <p className="muted">Скрытых профилей нет.</p>}
        {hidden.map(profile => <div className="hidden-row" key={profile.id}>
          <span title={profile.name}>{profile.name}</span>
          <Button icon={RotateCcw} kind="quiet" onClick={() => {
            ctx.dispatch({ operation: 'setHidden', payload: { ids: [profile.id], hidden: false } });
            close();
          }}>Вернуть</Button>
        </div>)}
      </div>
    </ScrollArea>
    <footer className="dialog-actions">
      <Button onClick={close}>Закрыть</Button>
      {!!hidden.length && <Button kind="primary" onClick={() => {
        ctx.dispatch({ operation: 'setHidden', payload: { ids: hidden.map(profile => profile.id), hidden: false } });
        close();
      }}>Вернуть все</Button>}
    </footer>
  </>;
}
