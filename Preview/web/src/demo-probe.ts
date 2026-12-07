import type { CheckResult, LaunchFailure, Mode, ProbeRun, StandardTargetResult, TcpProtocolResult, ZapretInstallation } from './model';
import { standardSummary, tcpSummary } from './probe';

const protocols = ['http', 'tls12', 'tls13'] as const;

export function isPingOnly(target: string) { return target === '1.1.1.1'; }

export function launchFailure(id: string): LaunchFailure | undefined {
  const index = Number(id);
  if (index === 4) return 'exited';
  if (index === 11) return 'not-started';
  if (index === 14) return 'timeout';
}

export function demoResult(id: string, mode: Mode, targets: string[]): CheckResult {
  const failure = launchFailure(id);
  if (failure) return { status: 'error', launchFailure: failure };
  const number = Number(id);
  const band = (number - 1) % 7;
  const variant = band === 4 ? 'blocked' : band === 1 || band === 5 ? 'partial' : 'success';
  if (mode === 'tcp') {
    const tcp: TcpProtocolResult[] = targets.flatMap((target, targetIndex) => protocols.map((protocol, protocolIndex) => {
      const base = { target, protocol };
      if (variant !== 'success' && protocolIndex === 2 && targetIndex % 3 === 1) {
        return { ...base, status: 'UNSUPPORTED', httpCode: null, sentBytes: null, receivedBytes: null, timeMs: null };
      }
      if (variant === 'blocked' || variant === 'partial' && (targetIndex + protocolIndex) % 3 === 0) {
        return { ...base, status: 'LIKELY_BLOCKED', httpCode: null, sentBytes: 1430, receivedBytes: 0, timeMs: 5000 };
      }
      if (variant === 'partial' && protocolIndex === 0 && targetIndex % 2 === 0) {
        return { ...base, status: 'FAIL', httpCode: null, sentBytes: 0, receivedBytes: 0, timeMs: 88 };
      }
      return { ...base, status: 'OK', httpCode: 200, sentBytes: 2048 + protocolIndex * 56, receivedBytes: 3120,
        timeMs: 50 + number * 5 + targetIndex * 3 + protocolIndex };
    }));
    const counts = tcpSummary({ status: 'pending', tcp })!;
    const status = counts.OK === tcp.length ? 'success' : counts.OK > 0 ? 'partial'
      : counts.UNSUPPORTED === tcp.length ? 'unsupported' : 'blocked';
    return { status, tcp };
  }

  const standard: StandardTargetResult[] = targets.map((target, index) => {
    const failed = variant === 'blocked' || variant === 'partial' && index % 2 === 1;
    const ping = failed ? { status: 'TIMEOUT' as const } : { status: 'OK' as const, timeMs: 15 + number * 2 + index * 2 };
    if (isPingOnly(target)) return { target, checks: { ping } };
    const http = failed ? { status: 'TIMEOUT' as const }
      : { status: 'OK' as const, timeMs: 38 + number * 7 + index * 3 };
    return { target, checks: {
      http, ping,
      tls12: { status: failed ? 'ERROR' : 'OK' },
      tls13: { status: failed ? index % 3 === 1 ? 'UNSUPPORTED' : 'SKIPPED' : 'OK' },
      ...(target === 'gateway.discord.gg' ? { discordWs: { status: failed ? 'PARTIAL' : 'OK' } } : {}),
      ...(target === 'cdn.discordapp.com' && !failed && band === 2 ? { dnsFallback: { status: 'DNS_FALLBACK' } } : {}),
    } };
  });
  const summary = standardSummary({ status: 'pending', standard })!;
  const anySuccess = standard.some(row => Object.values(row.checks).some(check => check?.status === 'OK'));
  return { status: summary.passed === summary.total ? 'success' : anySuccess ? 'partial' : 'blocked', standard };
}

export function seededRun(installation: ZapretInstallation, targets: string[]): ProbeRun {
  const ids = installation.profiles.slice(0, 9).map(profile => profile.id);
  const endedAt = new Date();
  return {
    mode: 'connectivity', ids, targets, version: installation.version, done: ids.length, status: 'complete',
    startedAt: new Date(endedAt.getTime() - 3800).toISOString(), endedAt: endedAt.toISOString(), auto: false,
    results: Object.fromEntries(ids.map(id => [id, demoResult(id, 'connectivity', targets)])),
  };
}
