import type { BackendRequest, ComponentAction, WorkspaceAdapter, ReleasePage, ReleaseQuery, ZapretAction } from './contract';
import { checks, componentNames, defaultIpSet, defaultTargets, launchProblem, makeScenario, networkDefaults } from './demo';
import { demoResult, isPingOnly, launchFailure } from './demo-probe';
import { connectedBuilds, demoCatalog, demoInstallation } from './demo-releases';
import { persistReleasePreferences, restoreReleasePreferences } from './mock-preferences';
import type { CatalogMode, CheckResult, ComponentId, DiagnosticCheck, ProbeRun, Scenario, Snapshot, Tone, ZapretInstallation } from './model';
import { activeProbe, recommendedProfile } from './probe';
import { availableUpdates, isNewer, latestCompatible } from './releases';

class MockAdapter implements WorkspaceAdapter {
  private state = restoreReleasePreferences(makeScenario('running'));
  private listeners = new Set<() => void>();
  private operationTimer?: number;
  private probeTimer?: number;
  private diagnosticTimer?: number;
  private serial = 0;
  private catalogFailed = false;

  subscribe = (listener: () => void) => {
    this.listeners.add(listener);
    return () => { this.listeners.delete(listener); };
  };
  getSnapshot = () => this.state;

  restore(snapshot: Snapshot) {
    this.catalogFailed = snapshot.catalogMode === 'load-error' && snapshot.components.zapret.available === null;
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
    const { theme, channel } = this.state.general;
    this.catalogFailed = false;
    const snapshot = makeScenario(scenario);
    snapshot.components.zapret.available = latestCompatible(demoCatalog('default'), channel);
    this.set({ ...snapshot, general: { ...snapshot.general, theme, channel },
      suppressedZapretReleases: this.state.suppressedZapretReleases });
    if (scenario === 'busy') this.runProbe({
      mode: 'connectivity', ids: [], targets: defaultTargets, auto: true,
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
    if (!this.state.components.zapret.installation?.profiles.some(item => item.id === profile) || activeProbe(this.state)) return;
    this.operation('Запуск Zapret', () => {
      if (launchFailure(profile)) {
        this.set({ zapret: 'error', activeProfile: profile });
        this.notify('Не удалось запустить профиль. Подробности в диагностике.', 'error', true);
        return;
      }
      this.set({ zapret: this.state.service ? 'service' : 'running', activeProfile: profile });
      this.notify('Zapret запущен', 'ok', true);
    });
  }

  private runProbe(input: Pick<ProbeRun, 'mode' | 'ids' | 'targets'> & { auto?: boolean }) {
    if (activeProbe(this.state) || this.state.operation || !input.targets.length) return;
    const installation = this.state.components.zapret.installation;
    if (!installation) {
      if (input.auto) this.changeZapret({ action: 'install' }, () => this.runProbe(input));
      return;
    }

    const { mode } = input;
    const targets = [...new Set(input.targets)].filter(target => mode !== 'tcp' || !isPingOnly(target));
    const ids = installation.profiles.filter(profile => !this.state.hidden.includes(profile.id) &&
      (input.auto || input.ids.includes(profile.id))).map(profile => profile.id);
    if (!ids.length || !targets.length) return;
    const results: Record<string, CheckResult> = {};
    for (const id of ids) results[id] = { status: 'pending' };
    results[ids[0]] = { status: 'testing' };
    const run: ProbeRun = { mode, ids, targets, version: installation.version, startedAt: new Date().toISOString(),
      done: 0, status: 'running', auto: !!input.auto, results };
    this.set({ runs: { ...this.state.runs, [mode]: run } });

    const step = () => {
      const current = this.state.runs[mode]!;
      const id = ids[current.done];
      const done = current.done + 1;
      const complete = done === ids.length;
      const next = { ...current.results, [id]: demoResult(id, mode, targets) };
      if (!complete) next[ids[done]] = { status: 'testing' };
      const updated: ProbeRun = { ...current, results: next, done, status: complete ? 'complete' : 'running',
        ...(complete ? { endedAt: new Date().toISOString() } : {}) };
      this.set({ runs: { ...this.state.runs, [mode]: updated } });
      if (!complete) {
        this.probeTimer = window.setTimeout(step, 360);
        return;
      }
      this.notify(`Проверка завершена · ${done} из ${ids.length}`, 'ok', true);
      if (current.auto) {
        const best = recommendedProfile(updated, installation.profiles, this.state.hidden);
        if (best) this.start(best.id);
      }
    };
    this.probeTimer = window.setTimeout(step, 460);
  }

  private cancelProbe() {
    const run = activeProbe(this.state);
    if (!run) return;
    window.clearTimeout(this.probeTimer);
    const results = { ...run.results };
    for (const id of run.ids.slice(run.done)) results[id] = { ...results[id], status: 'cancelled' };
    this.set({ runs: { ...this.state.runs, [run.mode]: { ...run, status: 'cancelled', endedAt: new Date().toISOString(), results } } });
    this.notify('Проверка отменена', 'muted', true);
  }

  private diagnostics() {
    if (this.state.diagnostic.busy) return;
    const items: DiagnosticCheck[] = this.state.zapret === 'error' ? [launchProblem(this.state), ...checks] : checks;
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

  private changeComponent(id: Exclude<ComponentId, 'zapret'>, action: ComponentAction, path?: string) {
    const item = this.state.components[id];
    if (action === 'rollback' && !item.previous) return;
    const name = componentNames[id];
    const installed = action === 'remove' ? null : action === 'rollback' ? item.previous :
      action === 'reinstall' ? item.installed : item.available;
    const previous = action === 'remove' ? null : installed !== item.installed ? item.installed : item.previous;
    const verbs: Record<ComponentAction, string> = {
      install: 'установлен', update: 'обновлён', reinstall: 'переустановлен',
      rollback: 'возвращён к предыдущей версии', remove: 'удалён', attach: 'подключён', discover: 'найден',
    };
    this.operation(`${name} · изменение версии`, () => {
      this.set({
        components: { ...this.state.components, [id]: { ...item, installed, previous, path: path || item.path } },
        ...(id === 'telegram' && !installed ? { telegramRunning: false } : {}),
      });
      this.notify(`${name} ${verbs[action]}`, 'ok', true);
    });
  }

  private setCatalog(mode: CatalogMode) {
    this.catalogFailed = false;
    const { components, general } = this.state;
    const available = mode === 'load-error' ? null : latestCompatible(demoCatalog(mode), general.channel);
    this.set({ catalogMode: mode, components: { ...components, zapret: { ...components.zapret, available } } });
  }

  private refreshAvailable(loaded = false) {
    const { components, catalogMode, general } = this.state;
    const available = catalogMode === 'load-error' && !loaded && !components.zapret.available
      ? null : latestCompatible(demoCatalog(catalogMode), general.channel);
    this.set({ components: { ...components, zapret: { ...components.zapret, available } } });
  }

  async loadZapretReleases(query: ReleaseQuery, signal: AbortSignal): Promise<ReleasePage> {
    signal.throwIfAborted();
    await new Promise<void>((resolve, reject) => {
      const abort = () => { window.clearTimeout(timer); reject(signal.reason); };
      const timer = window.setTimeout(() => { signal.removeEventListener('abort', abort); resolve(); }, 230);
      signal.addEventListener('abort', abort, { once: true });
    });
    signal.throwIfAborted();
    if (this.state.catalogMode === 'load-error' && !this.catalogFailed) {
      this.catalogFailed = true;
      throw new Error('Не удалось получить каталог релизов. Повторите попытку.');
    }
    this.refreshAvailable(true);
    const entries = demoCatalog(this.state.catalogMode);
    const filtered = entries.filter(release => (query.includePrerelease || !release.prerelease)
      && release.version.toLocaleLowerCase().includes(query.query.trim().toLocaleLowerCase()));
    const offset = Number(query.cursor ?? 0);
    const end = offset + 10;
    return { releases: filtered.slice(offset, end), latestStableTag: latestCompatible(entries, 'stable')?.tag ?? null,
      ...(filtered.length > end ? { nextCursor: String(end) } : {}) };
  }

  private changeZapret(request: ZapretAction, after?: () => void) {
    const zapret = this.state.components.zapret;
    const current = zapret.installation;
    const action = request.action;
    const catalog = demoCatalog(this.state.catalogMode);
    const connected = request.action === 'attach' ? connectedBuilds.find(build =>
      build.path.toLowerCase() === request.path?.trim().replace(/[\\/]+$/, '').toLowerCase()) : undefined;
    const release = request.action === 'manual' ? catalog.find(item => item.tag === request.tag)
      : action === 'attach' ? connected?.release
        : action === 'reinstall' ? catalog.find(item => item.version === current?.version) : zapret.available;
    if (action === 'update' && (!current || !release || !isNewer(release.version, current.version))) return;
    if (action === 'rollback' && !zapret.backup) return;
    if (!['rollback', 'remove', 'discover'].includes(action) && (!release?.compatibility.supported || !release.archive)) {
      this.notify(action === 'attach' ? 'Демонстрационная сборка в этой папке не найдена.' : 'Для выбранного релиза нет совместимого архива.', 'error');
      return;
    }
    if (action === 'discover') {
      this.notify('Демонстрационная сборка уже подключена.');
      return;
    }
    const fails = this.state.catalogMode === 'install-error' && action !== 'rollback' && action !== 'remove' && action !== 'attach';
    const channel = this.state.general.channel;
    const knownLatest = zapret.available;
    const path = connected?.path ?? current?.path ?? zapret.path;
    this.operation('Zapret · изменение версии', () => {
      if (fails) {
        this.notify('Не удалось установить выбранный релиз. Текущая установка сохранена.', 'error', true);
        return;
      }
      const installation: ZapretInstallation | null = action === 'remove' ? null
        : action === 'rollback' ? zapret.backup : demoInstallation(release!, path, crypto.randomUUID());
      const changed = installation?.version !== current?.version || installation?.path !== current?.path;
      const backup = installation ? (changed || action === 'rollback' ? current : zapret.backup) : null;
      this.cancelProbe();
      window.clearTimeout(this.diagnosticTimer);
      const suppressed = { ...this.state.suppressedZapretReleases };
      if ((action === 'manual' || action === 'rollback') && installation && knownLatest && isNewer(knownLatest.version, installation.version)) {
        suppressed[channel] = { tag: knownLatest.tag, version: knownLatest.version };
      }
      this.set({
        components: { ...this.state.components, zapret: { ...this.state.components.zapret, installation, backup, path: installation?.path ?? path } },
        suppressedZapretReleases: suppressed,
        zapret: 'stopped', service: false, activeProfile: installation?.profiles[0]?.id ?? '', hidden: [], runs: {},
        diagnostic: { busy: false, done: 0, checks: [] },
        network: { ...this.state.network,
          ...(!installation?.engine.capabilities.youtubeWs ? { youtube: 'off' } : {}),
          ...(!installation?.engine.capabilities.advancedGameFilter ? { tcpPorts: networkDefaults.tcpPorts,
            udpPorts: networkDefaults.udpPorts, gameFake: networkDefaults.gameFake } : {}),
        },
      });
      persistReleasePreferences(this.state, true);
      this.notify(installation ? `Zapret ${installation.version} · ${action === 'rollback' ? 'резервная копия восстановлена' : 'сборка готова'}` : 'Zapret удалён',
        'ok', true);
      after?.();
    });
  }

  private checkUpdates(id?: ComponentId, automatic = false) {
    if (automatic && !this.state.general.updates) return;
    this.operation('Проверка обновлений', () => {
      this.refreshAvailable();
      const latest = this.state.components.zapret.available;
      const { channel } = this.state.general;
      const suppressed = this.state.suppressedZapretReleases[channel];
      if ((!id || id === 'zapret') && latest && suppressed && isNewer(latest.version, suppressed.version)) {
        const next = { ...this.state.suppressedZapretReleases };
        delete next[channel];
        this.set({ suppressedZapretReleases: next });
        persistReleasePreferences(this.state);
      }
      const updates = availableUpdates(this.state).filter(item => (!id || id === item.id) &&
        !(automatic && item.id === 'zapret' && latest?.tag === this.state.suppressedZapretReleases[channel]?.tag));
      const loadError = (!id || id === 'zapret') && this.state.catalogMode === 'load-error' && !latest;
      if (updates.length) this.notify(`Доступно обновление · ${updates.map(item => `${componentNames[item.id]} ${item.version}`).join(', ')}`, 'ok', true);
      else if (!automatic) this.notify(loadError ? 'Каталог релизов Zapret недоступен.'
        : 'Установленные компоненты актуальны', loadError ? 'warn' : 'ok', true);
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
      case 'restartZapret':
        this.start(this.state.activeProfile);
        break;
      case 'saveTargetGroups':
        this.notify('Группы целей сохранены');
        break;
      case 'autoTelegram':
        this.set({ telegram: request.payload, telegramRunning: true });
        this.notify('Автонастройка Telegram завершена', 'ok', true);
        break;
      case 'openTelegramLink':
        this.notify('Ссылка tg://proxy открыта');
        break;
      case 'openFolder':
        this.notify('Папка компонента открыта');
        break;
      case 'selectProfile': this.set({ activeProfile: request.payload.id }); break;
      case 'setService':
        if (request.payload.enabled && (activeProbe(this.state) || !this.state.components.zapret.installation?.profiles.some(
          profile => profile.id === (request.payload.profile ?? this.state.activeProfile)))) break;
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
        const { id, action, path } = request.payload;
        this.changeComponent(id, action, path);
        break;
      }
      case 'zapretVersion': this.changeZapret(request.payload); break;
      case 'setDemoCatalog': this.setCatalog(request.payload.mode); break;
      case 'checkUpdates': this.checkUpdates(request.payload.id, request.payload.automatic); break;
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
      case 'saveGeneral':
        this.set({ general: request.payload });
        this.refreshAvailable();
        persistReleasePreferences(this.state);
        this.notify('Настройки приложения сохранены');
        break;
      case 'saveList':
        this.set({ lists: { ...this.state.lists, [request.payload.id]: request.payload.value } });
        this.notify('Изменения списка сохранены');
        break;
      case 'maintenance': {
        const labels: Record<string, string> = {
          hosts: 'Файл hosts обновлён', discord: 'Демонстрационный кэш Discord очищен',
          ipset: 'Список IPSet обновлён', restoreIpSet: 'Стандартный список IPSet восстановлен',
          restoreFakes: 'Стандартные файлы восстановлены',
          fixTcpTimestamps: 'TCP Timestamps включены',
          removeStaleWinDivert: 'Остаточный драйвер WinDivert очищен',
          removeConflictingServices: 'Конфликтующие службы остановлены',
          recoverIpSet: 'Список IPSet восстановлен',
        };
        this.operation('Обслуживание', () => {
          if (request.payload.tool === 'ipset' || request.payload.tool === 'restoreIpSet') {
            const ipset = request.payload.tool === 'restoreIpSet' ? defaultIpSet : defaultIpSet + '\n203.0.113.0/24';
            this.set({ lists: { ...this.state.lists, ipset } });
          }
          if (request.payload.tool === 'hosts') {
            this.set({ lists: { ...this.state.lists, hosts: makeScenario('first').lists.hosts } });
          }
          this.notify(labels[request.payload.tool] ?? 'Операция выполнена', 'ok', true);
        });
        break;
      }
    }
  }
}

export const mock = new MockAdapter();
