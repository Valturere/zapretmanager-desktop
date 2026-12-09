import { AlertTriangle, Check, CircleX, FileText, Pencil, Play, RotateCw, Trash2, Wrench } from 'lucide-react';
import { checks, launchProblem } from '../demo';
import { editList } from '../list-editor';
import type { DiagnosticCheck } from '../model';
import { Button, PageHeader, Progress } from '../ui/primitives';
import { confirm, openReport, useWorkspace } from '../workspace';
import type { Workspace } from '../workspace';

function CheckRow({ check, ctx, disabled }: { check: DiagnosticCheck; ctx: Workspace; disabled: boolean }) {
  const { tone, action, repair, repairLabel } = check;
  const Icon = tone === 'ok' ? Check : tone === 'error' ? CircleX : AlertTriangle;
  function runRepair() {
    if (!repair) return;
    if (repair === 'removeConflictingServices' || repair === 'removeStaleWinDivert') {
      confirm(ctx, `${repairLabel ?? 'Выполнить исправление'}?`,
        repair === 'removeConflictingServices'
          ? 'Конфликтующие сетевые службы обхода (например, GoodbyeDPI) будут остановлены и отключены.'
          : 'Остаточная служба драйвера WinDivert будет остановлена и удалена.',
        repairLabel ?? 'Исправить',
        () => ctx.dispatch({ operation: 'maintenance', payload: { tool: repair } }),
        true);
      return;
    }
    ctx.dispatch({ operation: 'maintenance', payload: { tool: repair } });
  }
  return <li className="check-row" data-tone={tone}>
    <div className="check-symbol"><Icon size={16} aria-hidden /></div>
    <div><strong>{check.name}</strong><p>{check.detail}</p>{action && <p className="check-action">{action}</p>}</div>
    <div className="actions">
      {repair && <Button icon={Wrench} kind="quiet" disabled={disabled} onClick={runRepair}>{repairLabel ?? 'Исправить'}</Button>}
      <span className="check-caption">{tone === 'ok' ? 'Пройдено' : tone === 'error' ? 'Ошибка' : 'Внимание'}</span>
    </div>
  </li>;
}

export function Diagnostics() {
  const ctx = useWorkspace();
  const { state, dispatch } = ctx;
  const diagnostic = state.diagnostic;
  const problem = launchProblem(state);
  const needsLaunchCheck = ctx.preview && state.zapret === 'error' && !diagnostic.checks.some(item => item.name === problem.name);
  const visible = needsLaunchCheck && !diagnostic.busy ? [problem, ...diagnostic.checks] : diagnostic.checks;
  const warnings = visible.filter(check => check.tone !== 'ok');
  const passed = visible.filter(check => check.tone === 'ok');
  const errors = warnings.filter(check => check.tone === 'error').length;
  const total = diagnostic.total ?? (ctx.preview ? checks.length + (state.zapret === 'error' ? 1 : 0) : visible.length);

  function report() {
    openReport(ctx, 'Отчёт диагностики', ['ZapretManager · диагностика', '',
      ...visible.flatMap(check => [`${check.tone === 'ok' ? 'OK' : check.tone === 'error' ? 'Ошибка' : 'Внимание'} · ${check.name}`,
        check.detail, ...(check.action ? [check.action] : []), ''])].join('\n'));
  }

  function maintenance(tool: 'hosts' | 'discord') {
    confirm(ctx, tool === 'hosts' ? 'Обновить файл hosts?' : 'Очистить кэш Discord?',
      tool === 'hosts' ? (ctx.preview ? 'Будет заменён демонстрационный файл hosts.' : 'Будет обновлён управляемый блок файла hosts.')
        : (ctx.preview ? 'Будет смоделирована очистка кэша Discord.' : 'Будут удалены временные файлы кэша Discord.'),
      tool === 'hosts' ? 'Обновить hosts' : 'Очистить кэш', () => dispatch({ operation: 'maintenance', payload: { tool } }),
      tool === 'discord');
  }

  return <div className="page diagnostics-page">
    <PageHeader title="Диагностика" description="Проверяйте окружение Windows и разбирайте ошибки запуска.">
      <Button icon={FileText} disabled={!visible.length} onClick={report}>Отчёт</Button>
      <Button kind="primary" icon={visible.length ? RotateCw : Play} busy={diagnostic.busy}
        onClick={() => dispatch({ operation: 'runDiagnostics', payload: {} })}>{visible.length ? 'Проверить снова' : 'Запустить диагностику'}</Button>
    </PageHeader>
    {diagnostic.busy && <div className="diagnostic-progress">
      <div className="diagnostic-progress-head">
        <span>Проверено {diagnostic.done} из {total}</span>
        {diagnostic.currentCheck && <small className="diagnostic-current">{diagnostic.currentCheck}</small>}
      </div>
      <Progress done={diagnostic.done} total={total} label="Диагностика" />
    </div>}
    {!visible.length && !diagnostic.busy && <div className="diagnostic-empty">
      <strong>Диагностика ещё не проводилась</strong><p>Запустите проверку, чтобы увидеть состояние системы и сетевого окружения.</p>
    </div>}
    {!!visible.length && <div className="diagnostic-summary">
      <span><Check size={16} aria-hidden /><strong>{passed.length}</strong> пройдено</span>
      <span data-tone={warnings.length > errors ? 'warn' : undefined}><AlertTriangle size={16} aria-hidden /><strong>{warnings.length - errors}</strong> предупреждения</span>
      <span data-tone={errors ? 'error' : undefined}><CircleX size={16} aria-hidden /><strong>{errors}</strong> ошибок</span>
    </div>}
    {diagnostic.busy && !!visible.length && <section className="diagnostic-group">
      <h2>Ход проверки</h2>
      <ul>{visible.map(check => <CheckRow key={check.name} check={check} ctx={ctx} disabled />)}</ul>
    </section>}
    {!diagnostic.busy && !!warnings.length && <section className="diagnostic-group">
      <h2>Требуют внимания</h2><ul>{warnings.map(check => <CheckRow key={check.name} check={check} ctx={ctx} disabled={!!state.operation || diagnostic.busy} />)}</ul>
    </section>}
    {!diagnostic.busy && !!passed.length && <section className="diagnostic-group">
      <h2>Пройденные проверки</h2><ul>{passed.map(check => <CheckRow key={check.name} check={check} ctx={ctx} disabled={!!state.operation || diagnostic.busy} />)}</ul>
    </section>}
    <section className="diagnostic-group maintenance">
      <h2>Обслуживание</h2>
      <div className="actions">
        <Button icon={Pencil} onClick={() => editList(ctx, 'hosts')}>Редактор hosts</Button>
        <Button icon={RotateCw} disabled={!!state.operation} onClick={() => maintenance('hosts')}>Обновить hosts</Button>
        <Button icon={Trash2} disabled={!!state.operation} onClick={() => maintenance('discord')}>Очистить кэш Discord</Button>
        <Button icon={FileText} onClick={() => openReport(ctx, 'Журнал приложения', state.logs.join('\n') || 'Журнал пока пуст.')}>Журнал приложения</Button>
      </div>
    </section>
  </div>;
}
