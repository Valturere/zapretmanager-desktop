import { Copy, RotateCcw } from 'lucide-react';
import { profiles } from '../demo';
import { resultLabels } from '../mock';
import type { ConfigProfile, Mode, ResultStatus, Tone } from '../model';
import { Button, Callout, Status } from '../ui/primitives';
import { ScrollArea } from '../ui/ScrollArea';
import { copyText } from '../workspace';
import type { Workspace } from '../workspace';

export const resultTones: Record<ResultStatus, Tone> = {
  pending: 'muted', testing: 'muted', success: 'ok', partial: 'warn',
  blocked: 'error', error: 'error', cancelled: 'muted',
};

export function showDetails(ctx: Workspace, mode: Mode, profile: ConfigProfile) {
  const result = ctx.state.results[mode][profile.id];
  const columns = mode === 'tcp' ? ['16', '17', '18', '19', '20'] : ['HTTP', 'TLS 1.2', 'TLS 1.3', 'Ping'];
  const copy = [profile.name, result ? resultLabels[result.status] : 'Не проверен',
    ...result?.targets.map(target => [target.name, ...target.verdicts].join('\t')) ?? []].join('\n');
  ctx.dialog({
    title: profile.name, description: profile.file, wide: true,
    body: close => <>
      <ScrollArea label="Результаты по целям" className="detail-scroll">
        <div className="dialog-content">
          <div className="detail-result"><Status tone={result ? resultTones[result.status] : 'muted'}>
            {result ? resultLabels[result.status] : 'Не проверен'}</Status>
            {result?.latency != null && <span className="mono">{result.latency} мс</span>}
          </div>
          {result?.status === 'error' && <Callout tone="error">Процесс завершился до проверки целей. Подробности доступны в диагностике.</Callout>}
          {!!result?.targets.length && <table className="detail-table">
            <thead><tr><th scope="col">Цель</th>{columns.map(column => <th key={column} scope="col">{column}</th>)}</tr></thead>
            <tbody>{result.targets.map((target, index) => <tr key={target.name + index}>
              <th scope="row">{target.name}</th>
              {target.verdicts.map((verdict, index) => <td key={index} data-verdict={verdict}>{verdict}</td>)}
            </tr>)}</tbody>
          </table>}
          {!result && <p className="muted">Запустите проверку, чтобы увидеть результаты по каждой цели.</p>}
        </div>
      </ScrollArea>
      <footer className="dialog-actions">
        <Button onClick={close}>Закрыть</Button>
        <Button icon={Copy} kind="primary" onClick={() => void copyText(copy, ctx.notify)}>Скопировать результат</Button>
      </footer>
    </>,
  });
}

export function showHidden(ctx: Workspace) {
  ctx.dialog({
    title: 'Скрытые конфиги',
    description: 'Верните в таблицу отдельные профили или весь список.',
    body: close => <HiddenList ctx={ctx} close={close} />,
  });
}

function HiddenList({ ctx, close }: { ctx: Workspace; close: () => void }) {
  const hidden = profiles.filter(profile => ctx.state.hidden.includes(profile.id));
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
