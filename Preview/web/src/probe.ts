import type { CheckResult, ConfigProfile, LaunchFailure, ProbeRun, ResultStatus, Snapshot, StandardCheck, StandardStatus, TcpStatus, Tone } from './model';

export const resultLabels: Record<ResultStatus, string> = {
  pending: 'Не проверен', testing: 'Проверяется', success: 'Доступен', partial: 'Частично доступен',
  blocked: 'Недоступен', unsupported: 'Не поддерживается', error: 'Ошибка запуска', cancelled: 'Отменён',
};

export const resultTones: Record<ResultStatus, Tone> = {
  pending: 'muted', testing: 'muted', success: 'ok', partial: 'warn',
  blocked: 'error', unsupported: 'muted', error: 'error', cancelled: 'muted',
};

export const protocolLabels: Record<StandardCheck, string> = {
  http: 'HTTP/1.1', tls12: 'TLS 1.2', tls13: 'TLS 1.3', ping: 'Ping',
  discordWs: 'Discord WS', dnsFallback: 'DNS fallback',
};

export const verdictTones: Record<StandardStatus | TcpStatus, Tone> = {
  OK: 'ok', PARTIAL: 'warn', TIMEOUT: 'warn', ERROR: 'error', UNSUPPORTED: 'muted',
  DNS_FALLBACK: 'warn', SKIPPED: 'muted', LIKELY_BLOCKED: 'warn', FAIL: 'error',
};

export const tcpStatuses = ['OK', 'LIKELY_BLOCKED', 'FAIL', 'UNSUPPORTED'] as const;
export const tcpLabels: Record<TcpStatus, string> = {
  OK: 'OK', LIKELY_BLOCKED: 'Blocked', FAIL: 'Fail', UNSUPPORTED: 'Unsup',
};
export const missing = '—';
export const launchMessages: Record<LaunchFailure, string> = {
  'not-started': 'Процесс профиля не запустился.',
  exited: 'Процесс завершился до начала проверки целей.',
  timeout: 'Истёк таймаут ожидания запуска.',
};

export function activeProbe(state: Snapshot) {
  return Object.values(state.runs).find(run => run.status === 'running');
}

export function targetsMatch(first: string[], second: string[]) {
  if (first.length !== second.length) return false;
  const targets = new Set(second);
  return first.every(target => targets.has(target));
}

function isSuccess(status: StandardStatus) {
  return status === 'OK';
}

export function standardSummary(result?: CheckResult) {
  if (result?.metrics) return result.metrics;
  if (!result?.standard?.length) return null;
  const passed = result.standard.filter(target => {
    const checks = Object.values(target.checks).filter(check => check && check.status !== 'SKIPPED');
    return checks.length && checks.every(check => isSuccess(check.status));
  }).length;
  const times = result.standard.flatMap(target => {
    const http = target.checks.http;
    return http && isSuccess(http.status) && http.timeMs != null ? [http.timeMs] : [];
  });
  const latency = times.length ? Math.round(times.reduce((sum, time) => sum + time, 0) / times.length) : null;
  return { passed, total: result.standard.length, latency };
}

export function tcpSummary(result?: CheckResult) {
  if (!result?.tcp?.length) return null;
  const counts = { OK: 0, LIKELY_BLOCKED: 0, FAIL: 0, UNSUPPORTED: 0 };
  for (const test of result.tcp) counts[test.status]++;
  return counts;
}

export function recommendedProfile(run: ProbeRun | undefined, profiles: ConfigProfile[], hidden: string[]) {
  if (!run || run.status !== 'complete') return undefined;
  if (run.recommendedId !== undefined) {
    return profiles.find(profile => profile.id === run.recommendedId && !hidden.includes(profile.id));
  }
  return profiles.filter(profile => run.results[profile.id]?.status === 'success' && !hidden.includes(profile.id))
    .sort((a, b) => run.mode === 'tcp'
      ? (tcpSummary(run.results[b.id])?.OK ?? 0) - (tcpSummary(run.results[a.id])?.OK ?? 0)
      : (standardSummary(run.results[a.id])?.latency ?? Number.MAX_SAFE_INTEGER)
        - (standardSummary(run.results[b.id])?.latency ?? Number.MAX_SAFE_INTEGER))[0];
}

export function standardColumns(results: NonNullable<CheckResult['standard']>) {
  const columns: StandardCheck[] = ['http', 'tls12', 'tls13', 'ping'];
  for (const extra of ['discordWs', 'dnsFallback'] as const) {
    if (results.some(target => target.checks[extra])) columns.push(extra);
  }
  return columns;
}

export function standardValue(check: StandardTargetCell, key: StandardCheck) {
  if (!check) return missing;
  if (key === 'ping' && check.status === 'OK' && check.timeMs != null) return `${check.timeMs} мс`;
  if (check.status === 'SKIPPED') return 'Не выполнялось';
  return check.status;
}

type StandardTargetCell = NonNullable<CheckResult['standard']>[number]['checks'][StandardCheck];

export function detailRows(result?: CheckResult): (string | number)[][] {
  if (result?.tcp) {
    return [
      ['Цель', 'Протокол', 'HTTP-код', 'Отправлено, байт', 'Получено, байт', 'Время, мс', 'Статус'],
      ...result.tcp.map(test => [
        test.target, protocolLabels[test.protocol], test.httpCode ?? missing, test.sentBytes ?? missing,
        test.receivedBytes ?? missing, test.timeMs ?? missing, test.status,
      ]),
    ];
  }
  if (result?.standard) {
    const columns = standardColumns(result.standard);
    return [
      ['Цель', ...columns.map(key => protocolLabels[key])],
      ...result.standard.map(target => [target.target, ...columns.map(key => standardValue(target.checks[key], key))]),
    ];
  }
  return [];
}

export function summaryRows(run: ProbeRun, profiles: ConfigProfile[]): (string | number)[][] {
  const columns = run.mode === 'tcp' ? ['Конфиг', 'OK', 'Blocked', 'Fail', 'Unsup', 'Результат']
    : ['Конфиг', 'Результат', 'Доступно', 'Отклик HTTP, мс'];
  return [columns, ...profiles.map(profile => {
    const result = run.results[profile.id];
    const status = resultLabels[result?.status ?? 'pending'];
    if (run.mode === 'tcp') {
      const counts = tcpSummary(result);
      return [profile.name, ...tcpStatuses.map(key => counts?.[key] ?? missing), status];
    }
    const summary = standardSummary(result);
    return [profile.name, status, summary ? `${summary.passed} / ${summary.total}` : missing, summary?.latency ?? missing];
  })];
}

export function toTsv(rows: (string | number)[][]) {
  return rows.map(row => row.map(cell => {
    const text = String(cell).replace(/[\t\r\n]/g, ' ');
    return typeof cell === 'string' && /^[=+@-]/.test(text.trimStart()) ? "'" + text : text;
  }).join('\t')).join('\n');
}
