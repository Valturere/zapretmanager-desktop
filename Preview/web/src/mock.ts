import type { BackendRequest, ComponentAction, PreviewAdapter } from './contract';
import { checks, componentNames, defaultIpSet, defaultTargets, launchProblem, makeScenario, profiles, resultFor, updateAvailable } from './demo';
import type { CheckResult, ComponentId, DiagnosticCheck, ProbeRun, Scenario, Snapshot, Tone } from './model';

class MockAdapter implements PreviewAdapter {
  private state = makeScenario('running');
  private listeners = new Set<() => void>();
  private operationTimer?: number;
  private probeTimer?: number;
  private diagnosticTimer?: number;
  private serial = 0;

  subscribe = (listener: () => void) => {
    this.listeners.add(listener);
    return () => { this.listeners.delete(listener); };
  };
  getSnapshot = () => this.state;

  restore(snapshot: Snapshot) {
    this.set({ ...snapshot, notice: null });
  }

  private set(patch: Partial<Snapshot>) {
    this.state = { ...this.state, ...patch };
    for (const listener of this.listeners) listener();
  }

  private notify(text: string, tone: Tone = 'ok', record = false) {
    const time = new Intl.DateTimeFormat('ru', { hour: '2-digit', minute: '2-digit' }).format(new Date());
    this.set({
      notice: { text, tone, serial: ++this.serial },
      ...(record ? {
        activity: [{ text, tone, time }, ...this.state.activity].slice(0, 12),
        logs: [...this.state.logs, `${time}  ${tone === 'error' ? 'ERROR' : 'INFO '}  ${text}`].slice(-150),
      } : {}),
    });
  }

  loadScenario(scenario: Scenario) {
    window.clearTimeout(this.operationTimer);
    window.clearTimeout(this.probeTimer);
    window.clearTimeout(this.diagnosticTimer);
    const theme = this.state.general.theme;
    const snapshot = makeScenario(scenario);
    this.set({ ...snapshot, general: { ...snapshot.general, theme } });
    if (scenario === 'busy') this.runProbe({
      mode: 'connectivity', ids: profiles.slice(0, 15).map(profile => profile.id), targets: defaultTargets, auto: true,
    });
  }

  private operation(label: string, apply: () => void) {
    if (this.state.operation) return;
    this.set({ operation: label });
    this.operationTimer = window.setTimeout(() => {
      this.set({ operation: null });
      apply();
    }, 750);
  }

  private start(profile: string) {
    if (!this.state.components.zapret.installed) return;
    this.operation('Запуск Zapret', () => {
      if (resultFor(profile, 'connectivity', []).status === 'error') {
        this.set({ zapret: 'error', activeProfile: profile });
        this.notify('Не удалось запустить профиль. Подробности в диагностике.', 'error', true);
        return;
      }
      this.set({ zapret: this.state.service ? 'service' : 'running', activeProfile: profile });
      this.notify('Zapret запущен', 'ok', true);
    });
  }

  private runProbe(input: Pick<ProbeRun, 'mode' | 'ids' | 'targets'> & { auto?: boolean }) {
    if (this.state.run?.status === 'running' || this.state.operation || !input.ids.length || !input.targets.length) return;
    if (!this.state.components.zapret.installed && !input.auto) return;
    if (!this.state.components.zapret.installed) {
      this.changeComponent('zapret', 'install', undefined, undefined, () => this.runProbe(input));
      return;
    }

    const { mode, ids, targets } = input;
    const run: ProbeRun = { mode, ids, targets, done: 0, status: 'running', auto: !!input.auto };
    const results = { ...this.state.results[mode] };
    const empty = { checked: 0, total: targets.length, latency: null, targets: [] };
    for (const id of ids) results[id] = { ...empty, status: 'pending' };
    results[ids[0]] = { ...empty, status: 'testing' };
    this.set({ run, results: { ...this.state.results, [mode]: results } });

    const step = () => {
      const current = this.state.run!;
      const id = ids[current.done];
      const done = current.done + 1;
      const complete = done === ids.length;
      const next = { ...this.state.results[mode], [id]: resultFor(id, mode, targets) };
      if (!complete) next[ids[done]] = { ...empty, status: 'testing' };
      this.set({
        run: { ...current, done, status: complete ? 'complete' : 'running' },
        results: { ...this.state.results, [mode]: next },
      });
      if (!complete) {
        this.probeTimer = window.setTimeout(step, 360);
        return;
      }
      this.notify(`Проверка завершена · ${done} из ${ids.length}`, 'ok', true);
      if (current.auto) {
        const best = ids.map(id => ({ id, result: next[id] })).filter(row => row.result.status === 'success')
          .sort((a, b) => (a.result.latency ?? Infinity) - (b.result.latency ?? Infinity))[0];
        if (best) this.start(best.id);
      }
    };
    this.probeTimer = window.setTimeout(step, 460);
  }

  private cancelProbe() {
    const run = this.state.run;
    if (run?.status !== 'running') return;
    window.clearTimeout(this.probeTimer);
    const results = { ...this.state.results[run.mode] };
    for (const id of run.ids.slice(run.done)) results[id] = { ...results[id], status: 'cancelled' };
    this.set({ run: { ...run, status: 'cancelled' }, results: { ...this.state.results, [run.mode]: results } });
    this.notify('Проверка отменена', 'muted', true);
  }

  private diagnostics() {
    if (this.state.diagnostic.busy) return;
    const items: DiagnosticCheck[] = this.state.zapret === 'error' ? [launchProblem, ...checks] : checks;
    this.set({ diagnostic: { busy: true, done: 0, checks: [] } });
    const step = () => {
      const done = this.state.diagnostic.done + 1;
      const busy = done < items.length;
      this.set({ diagnostic: { busy, done, checks: items.slice(0, done) } });
      if (busy) this.diagnosticTimer = window.setTimeout(step, 180);
      else this.notify('Диагностика завершена', 'ok', true);
    };
    this.diagnosticTimer = window.setTimeout(step, 280);
  }

  private changeComponent(id: ComponentId, action: ComponentAction, path?: string, version?: string, after?: () => void) {
    const item = this.state.components[id];
    if (action === 'rollback' && !item.previous) return;
    const name = componentNames[id];
    const installed = action === 'remove' ? null : action === 'rollback' ? item.previous :
      action === 'reinstall' ? item.installed : version || item.available;
    const previous = action === 'remove' ? null : installed !== item.installed ? item.installed : item.previous;
    const verbs: Record<ComponentAction, string> = {
      install: 'установлен', update: 'обновлён', reinstall: 'переустановлен',
      rollback: 'возвращён к предыдущей версии', remove: 'удалён', attach: 'подключён',
    };
    this.operation(`${name} · изменение версии`, () => {
      if (id === 'zapret') this.cancelProbe();
      this.set({
        components: { ...this.state.components, [id]: { ...item, installed, previous, path: path || item.path } },
        ...(id === 'zapret' ? {
          ...(!installed || installed !== item.installed ? { zapret: 'stopped' as const, service: false } : {}),
          ...(installed !== item.installed ? {
            activeProfile: installed?.startsWith('2.') ? '16' : '3',
            hidden: [], results: { connectivity: {}, tcp: {} },
            ...(!installed?.startsWith('2.') ? { network: { ...this.state.network, youtube: 'off' } } : {}),
          } : {}),
        } : {}),
        ...(id === 'telegram' && !installed ? { telegramRunning: false } : {}),
      });
      this.notify(`${name} ${verbs[action]}`, 'ok', true);
      after?.();
    });
  }

  dispatch(request: BackendRequest) {
    switch (request.operation) {
      case 'startZapret': this.start(request.payload.profile ?? this.state.activeProfile); break;
      case 'stopZapret':
        this.operation('Остановка Zapret', () => {
          this.set({ zapret: 'stopped' });
          this.notify('Zapret остановлен', 'muted', true);
        });
        break;
      case 'selectProfile': this.set({ activeProfile: request.payload.id }); break;
      case 'setService':
        this.operation('Настройка службы Windows', () => {
          const { enabled, profile } = request.payload;
          this.set({
            service: enabled, zapret: enabled ? 'service' : 'stopped',
            ...(profile ? { activeProfile: profile } : {}),
          });
          this.notify(enabled ? 'Служба установлена и запущена' : 'Служба удалена', 'ok', true);
        });
        break;
      case 'runProbe': this.runProbe(request.payload); break;
      case 'cancelProbe': this.cancelProbe(); break;
      case 'setHidden': {
        const { ids, hidden } = request.payload;
        this.set({ hidden: hidden ? [...new Set([...this.state.hidden, ...ids])] : this.state.hidden.filter(id => !ids.includes(id)) });
        this.notify(hidden ? 'Профили скрыты' : 'Профили возвращены');
        break;
      }
      case 'runDiagnostics': this.diagnostics(); break;
      case 'component': {
        const { id, action, path, version } = request.payload;
        this.changeComponent(id, action, path, version);
        break;
      }
      case 'checkUpdates':
        this.operation('Проверка обновлений', () => {
          const ids = request.payload.id ? [request.payload.id] : Object.keys(this.state.components) as ComponentId[];
          const available = ids.filter(id => {
            const item = this.state.components[id];
            return updateAvailable(id, item.installed, item.available);
          });
          this.notify(available.length ? `Доступно обновление · ${available.map(id => componentNames[id]).join(', ')}` : 'Установленные компоненты актуальны', 'ok', true);
        });
        break;
      case 'toggleTelegram':
        this.operation('Настройка TG WS Proxy', () => {
          const telegramRunning = request.payload.action !== 'stop';
          this.set({ telegramRunning });
          this.notify(telegramRunning ? 'Прокси Telegram запущен' : 'Прокси Telegram остановлен', telegramRunning ? 'ok' : 'muted', true);
        });
        break;
      case 'testCloudflare':
        this.operation('Проверка Cloudflare', () => this.notify(
          request.payload.domains.length ? `Проверка Cloudflare завершена · ${request.payload.domains.length} целей`
            : 'Демонстрационный маршрут Cloudflare доступен', 'ok', true));
        break;
      case 'saveTelegram': this.set({ telegram: request.payload }); this.notify('Настройки Telegram сохранены'); break;
      case 'saveNetwork': this.set({ network: request.payload }); this.notify('Настройки сети сохранены'); break;
      case 'saveGeneral': this.set({ general: request.payload }); this.notify('Настройки приложения сохранены'); break;
      case 'saveList':
        this.set({ lists: { ...this.state.lists, [request.payload.id]: request.payload.value } });
        this.notify('Изменения списка сохранены');
        break;
      case 'maintenance': {
        const labels = {
          hosts: 'Файл hosts обновлён', discord: 'Демонстрационный кэш Discord очищен',
          ipset: 'Список IPSet обновлён', restoreIpSet: 'Стандартный список IPSet восстановлен',
        };
        this.operation('Обслуживание', () => {
          if (request.payload.tool === 'ipset' || request.payload.tool === 'restoreIpSet') {
            const ipset = request.payload.tool === 'restoreIpSet' ? defaultIpSet : defaultIpSet + '\n203.0.113.0/24';
            this.set({ lists: { ...this.state.lists, ipset } });
          }
          if (request.payload.tool === 'hosts') {
            this.set({ lists: { ...this.state.lists, hosts: makeScenario('first').lists.hosts } });
          }
          this.notify(labels[request.payload.tool], 'ok', true);
        });
        break;
      }
    }
  }
}

export function probeReport(snapshot: Snapshot, mode: ProbeRun['mode']) {
  const rows = Object.entries(snapshot.results[mode]);
  return [
    'ZapretManager · демонстрационный отчёт',
    mode === 'tcp' ? 'TCP 16–20' : 'Проверка доступности', '',
    ...rows.flatMap(([id, result]: [string, CheckResult]) => [
      `${profiles.find(profile => profile.id === id)?.name ?? id} · ${resultLabels[result.status]} · ${result.checked}/${result.total}`,
      ...result.targets.map(target => `  ${target.name}  ${target.verdicts.join(' / ')}`),
    ]),
  ].join('\n');
}

export const resultLabels = {
  pending: 'Не проверен', testing: 'Проверяется', success: 'Доступен', partial: 'Частично доступен',
  blocked: 'Недоступен', error: 'Ошибка запуска', cancelled: 'Отменён',
};

export const mock = new MockAdapter();
