export type FlushResult =
  | { ok: true }
  | { ok: false; reason: 'error' | 'busy' | 'invalid'; error: string };

export interface FlushController {
  flush: () => Promise<FlushResult>;
  retry: () => Promise<FlushResult>;
  discard: () => void;
}

export interface AutosaveSnapshot {
  saving: boolean;
  error: string | null;
  hasFailed: boolean;
}

export interface AutosaveQueueOptions<TItem> {
  persist: (payload: TItem) => Promise<void>;
  merge?: (queued: TItem, incoming: TItem) => TItem;
  onStateChange?: (state: AutosaveSnapshot) => void;
  defaultBusyTimeoutMs?: number;
}

/**
 * Pure, framework-free serialized autosave queue with:
 * - Single persistent drain loop promise (never overwritten by an already-resolved Promise while in-flight);
 * - Coalescing of rapid edits (full replacement or patch merge) so newer edits always win;
 * - Busy-state waiting with bounded timeout in flush() so queued saves are never silently skipped;
 * - Monotonic edit/confirmed revision tracking to block stale backend snapshots from clobbering newer input;
 * - Safe promotion of debounced edits on component unmount.
 */
export class AutosaveQueue<TItem> {
  private persistFn: (payload: TItem) => Promise<void>;
  private readonly mergeFn: (queued: TItem, incoming: TItem) => TItem;
  private readonly onStateChange?: (state: AutosaveSnapshot) => void;
  private readonly defaultBusyTimeoutMs: number;

  private inFlight = false;
  private drainPromise: Promise<void> | null = null;
  private queued: TItem | null = null;
  private queuedRev = 0;
  private debounced: TItem | null = null;
  private debouncedRev = 0;
  private debounceTimer: ReturnType<typeof setTimeout> | undefined;
  private failed: TItem | null = null;
  private failedRev = 0;
  private lastError: string | null = null;
  private busy = false;
  private readonly busyWaiters = new Set<() => void>();

  private localRev = 0;
  private confirmedRev = 0;
  private invalidDraft = false;
  private unmounted = false;

  constructor(options: AutosaveQueueOptions<TItem>) {
    this.persistFn = options.persist;
    this.mergeFn = options.merge ?? ((_, incoming) => incoming);
    this.onStateChange = options.onStateChange;
    this.defaultBusyTimeoutMs = options.defaultBusyTimeoutMs ?? 8000;
  }

  setPersist(persist: (payload: TItem) => Promise<void>) {
    this.persistFn = persist;
  }

  setBusy(nextBusy: boolean) {
    if (this.busy === nextBusy) return;
    this.busy = nextBusy;
    if (!nextBusy) {
      const waiters = Array.from(this.busyWaiters);
      this.busyWaiters.clear();
      for (const wake of waiters) wake();
      if (this.queued !== null) {
        this.ensureDrain();
      }
    }
  }

  getState(): AutosaveSnapshot {
    return {
      saving: this.inFlight,
      error: this.lastError,
      hasFailed: this.failed !== null,
    };
  }

  private emit() {
    if (this.unmounted) return;
    this.onStateChange?.(this.getState());
  }

  private clearDebounceTimer() {
    if (this.debounceTimer !== undefined) {
      clearTimeout(this.debounceTimer);
      this.debounceTimer = undefined;
    }
  }

  private enqueueInternal(payload: TItem, rev: number) {
    if (this.failed !== null) {
      // Carry forward any previously failed patch keys (for patch-merge queues) while newer keys override.
      payload = this.mergeFn(this.failed, payload);
      this.failed = null;
      this.failedRev = 0;
    }
    this.lastError = null;
    this.queued = this.queued !== null ? this.mergeFn(this.queued, payload) : payload;
    this.queuedRev = Math.max(this.queuedRev, rev);
    this.emit();
    this.ensureDrain();
  }

  recordValidEdit(payload: TItem, debounceMs = 0) {
    this.localRev += 1;
    const rev = this.localRev;
    this.invalidDraft = false;
    this.lastError = null;

    if (debounceMs <= 0) {
      this.clearDebounceTimer();
      let combined = payload;
      if (this.debounced !== null) {
        combined = this.mergeFn(this.debounced, combined);
        this.debounced = null;
        this.debouncedRev = 0;
      }
      this.enqueueInternal(combined, rev);
      return;
    }

    this.debounced = this.debounced !== null ? this.mergeFn(this.debounced, payload) : payload;
    this.debouncedRev = rev;
    this.clearDebounceTimer();
    this.debounceTimer = setTimeout(() => {
      this.debounceTimer = undefined;
      const ready = this.debounced;
      const readyRev = this.debouncedRev;
      this.debounced = null;
      this.debouncedRev = 0;
      if (ready !== null) {
        this.enqueueInternal(ready, readyRev);
      }
    }, debounceMs);
    this.emit();
  }

  recordInvalidEdit() {
    this.localRev += 1;
    this.invalidDraft = true;
    this.clearDebounceTimer();
    this.debounced = null;
    this.debouncedRev = 0;
    this.emit();
  }

  cancelScheduled() {
    this.clearDebounceTimer();
    this.debounced = null;
    this.debouncedRev = 0;
  }

  private ensureDrain(): Promise<void> | null {
    // CRITICAL: Never replace an active drainPromise with a resolved Promise!
    if (this.drainPromise !== null) {
      return this.drainPromise;
    }
    if (this.busy || this.queued === null) {
      return null;
    }

    const loop = (async () => {
      this.inFlight = true;
      this.emit();
      try {
        while (this.queued !== null && !this.busy) {
          const batch = this.queued;
          const batchRev = this.queuedRev;
          this.queued = null;
          this.queuedRev = 0;
          try {
            await this.persistFn(batch);
            this.confirmedRev = Math.max(this.confirmedRev, batchRev);
            // Only clear error/failed if nothing newer failed in the meantime.
            if (this.failed === null) {
              this.lastError = null;
            }
          } catch (err) {
            const message = err instanceof Error && err.message
              ? err.message
              : 'Не удалось сохранить изменения.';
            this.lastError = message;
            // If newer edits arrived while this batch was in-flight, keep the loop going
            // and let newer edits supersede/merge with the failed batch on patch queues.
            if (this.queued !== null) {
              this.queued = this.mergeFn(batch, this.queued);
              this.queuedRev = Math.max(this.queuedRev, batchRev);
            } else {
              this.failed = batch;
              this.failedRev = batchRev;
            }
          }
          this.emit();
        }
      } finally {
        this.inFlight = false;
        this.drainPromise = null;
        this.emit();
        // If an item arrived or busy cleared in the microtask right as we exited, resume cleanly.
        if (this.queued !== null && !this.busy) {
          this.ensureDrain();
        }
      }
    })();

    this.drainPromise = loop;
    return loop;
  }

  private waitForNotBusy(timeoutMs: number): Promise<boolean> {
    if (!this.busy) return Promise.resolve(true);
    if (timeoutMs <= 0) return Promise.resolve(false);
    return new Promise<boolean>(resolve => {
      let settled = false;
      const wake = () => {
        if (settled) return;
        settled = true;
        clearTimeout(timer);
        this.busyWaiters.delete(wake);
        resolve(!this.busy);
      };
      const timer = setTimeout(() => {
        if (settled) return;
        settled = true;
        this.busyWaiters.delete(wake);
        resolve(!this.busy);
      }, timeoutMs);
      this.busyWaiters.add(wake);
    });
  }

  async flush(busyTimeoutMs = this.defaultBusyTimeoutMs): Promise<FlushResult> {
    this.clearDebounceTimer();
    if (this.debounced !== null) {
      const ready = this.debounced;
      const readyRev = this.debouncedRev;
      this.debounced = null;
      this.debouncedRev = 0;
      this.enqueueInternal(ready, readyRev);
    }

    const deadline = Date.now() + Math.max(0, busyTimeoutMs);
    while (this.drainPromise !== null || this.inFlight || this.queued !== null) {
      if (this.drainPromise !== null) {
        await this.drainPromise;
        continue;
      }
      if (this.queued !== null) {
        if (!this.busy) {
          const started = this.ensureDrain();
          if (started) {
            await started;
            continue;
          }
        } else {
          const remaining = deadline - Date.now();
          const cleared = await this.waitForNotBusy(remaining);
          if (!cleared) {
            return {
              ok: false,
              reason: 'busy',
              error: 'Дождитесь завершения текущей операции, чтобы сохранить изменения.',
            };
          }
          continue;
        }
      }
      break;
    }

    if (this.failed !== null) {
      return {
        ok: false,
        reason: 'error',
        error: this.lastError ?? 'Не удалось сохранить изменения.',
      };
    }

    if (this.invalidDraft) {
      return {
        ok: false,
        reason: 'invalid',
        error: 'На странице есть некорректные несохранённые значения.',
      };
    }

    return { ok: true };
  }

  async retry(busyTimeoutMs = this.defaultBusyTimeoutMs): Promise<FlushResult> {
    if (this.failed !== null) {
      const retryItem = this.failed;
      const retryRev = this.failedRev;
      this.failed = null;
      this.failedRev = 0;
      this.lastError = null;
      this.queued = this.queued !== null ? this.mergeFn(retryItem, this.queued) : retryItem;
      this.queuedRev = Math.max(this.queuedRev, retryRev);
      this.emit();
      this.ensureDrain();
    }
    return this.flush(busyTimeoutMs);
  }

  clearError() {
    this.failed = null;
    this.failedRev = 0;
    this.lastError = null;
    this.emit();
  }

  discardPendingAndErrors() {
    this.clearDebounceTimer();
    this.debounced = null;
    this.debouncedRev = 0;
    this.queued = null;
    this.queuedRev = 0;
    this.failed = null;
    this.failedRev = 0;
    this.lastError = null;
    this.invalidDraft = false;
    this.confirmedRev = this.localRev;
    this.emit();
  }

  onUnmount() {
    this.unmounted = true;
    this.clearDebounceTimer();
    if (this.debounced !== null) {
      const ready = this.debounced;
      const readyRev = this.debouncedRev;
      this.debounced = null;
      this.debouncedRev = 0;
      this.enqueueInternal(ready, readyRev);
    }
  }

  hasPendingLocalChanges(): boolean {
    return (
      this.inFlight ||
      this.drainPromise !== null ||
      this.queued !== null ||
      this.debounced !== null ||
      this.failed !== null ||
      this.invalidDraft ||
      this.localRev > this.confirmedRev
    );
  }

  /**
   * Decides whether an incoming backend snapshot should replace local UI draft.
   * Blocks stale responses (e.g. snapshot containing edit A while edit B is pending/queued/debounced/in-flight/failed/invalid),
   * while allowing external backend changes (e.g. system tray DNS toggle) when no newer local changes are pending.
   */
  shouldAdoptIncomingSnapshot<TSnapshot>(
    incoming: TSnapshot,
    currentDraft: TSnapshot,
    lastConfirmed: TSnapshot,
    equals: (a: TSnapshot, b: TSnapshot) => boolean,
  ): boolean {
    if (this.hasPendingLocalChanges()) {
      // If user manually typed back to the exact backend state and nothing is pending/invalid, allow convergence.
      if (
        !this.inFlight &&
        this.drainPromise === null &&
        this.queued === null &&
        this.debounced === null &&
        this.failed === null &&
        !this.invalidDraft &&
        equals(incoming, currentDraft)
      ) {
        this.confirmedRev = this.localRev;
      }
      return false;
    }

    return !equals(incoming, currentDraft) || !equals(incoming, lastConfirmed);
  }
}

export function shallowEqualRecord<T extends object>(a: T, b: T): boolean {
  const keys = Object.keys(a) as (keyof T)[];
  if (keys.length !== Object.keys(b).length) return false;
  for (const key of keys) {
    if (a[key] !== b[key]) return false;
  }
  return true;
}
