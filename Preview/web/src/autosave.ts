import { useCallback, useEffect, useRef, useState } from 'react';

export interface SaveQueueState {
  saving: boolean;
  error: string | null;
  retry: () => void;
  clearError: () => void;
}

/**
 * Serialized FIFO autosave coordinator that coalesces rapid edits so older requests
 * never overwrite newer values, retries automatically if backend was temporarily busy,
 * and supports flushing pending debounced edits on page switch or hide-to-tray.
 */
export function useAutosaveCoordinator<TPayload>(
  persist: (payload: TPayload) => Promise<void>,
  busy: boolean,
) {
  const persistRef = useRef(persist);
  persistRef.current = persist;

  const inFlight = useRef(false);
  const queued = useRef<TPayload | null>(null);
  const failedPayload = useRef<TPayload | null>(null);
  const debounceTimer = useRef<number | undefined>(undefined);
  const debouncedPayload = useRef<TPayload | null>(null);
  const activePromise = useRef<Promise<void>>(Promise.resolve());
  const mounted = useRef(true);
  const busyRef = useRef(busy);
  busyRef.current = busy;

  const [saving, setSaving] = useState(false);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
      window.clearTimeout(debounceTimer.current);
    };
  }, []);

  const drain = useCallback(async () => {
    if (inFlight.current || busyRef.current) return;
    if (queued.current === null) return;
    inFlight.current = true;
    if (mounted.current) setSaving(true);

    try {
      while (queued.current !== null && !busyRef.current) {
        const next = queued.current;
        queued.current = null;
        try {
          await persistRef.current(next);
          failedPayload.current = null;
          if (mounted.current) setError(null);
        } catch (err) {
          failedPayload.current = next;
          const message = err instanceof Error ? err.message : 'Не удалось сохранить настройки.';
          if (mounted.current) setError(message);
        }
      }
    } finally {
      inFlight.current = false;
      if (mounted.current) setSaving(false);
    }
  }, []);

  useEffect(() => {
    if (!busy && queued.current !== null && !inFlight.current) {
      activePromise.current = drain();
    }
  }, [busy, drain]);

  const enqueue = useCallback((payload: TPayload) => {
    window.clearTimeout(debounceTimer.current);
    debouncedPayload.current = null;
    queued.current = payload;
    activePromise.current = drain();
  }, [drain]);

  const schedule = useCallback((payload: TPayload, delayMs = 650) => {
    debouncedPayload.current = payload;
    window.clearTimeout(debounceTimer.current);
    debounceTimer.current = window.setTimeout(() => {
      const ready = debouncedPayload.current;
      debouncedPayload.current = null;
      if (ready !== null) {
        queued.current = ready;
        activePromise.current = drain();
      }
    }, delayMs);
  }, [drain]);

  const cancelScheduled = useCallback(() => {
    window.clearTimeout(debounceTimer.current);
    debouncedPayload.current = null;
  }, []);

  const flush = useCallback(async () => {
    window.clearTimeout(debounceTimer.current);
    if (debouncedPayload.current !== null) {
      queued.current = debouncedPayload.current;
      debouncedPayload.current = null;
    }
    if (queued.current !== null && !inFlight.current && !busyRef.current) {
      activePromise.current = drain();
    }
    await activePromise.current;
  }, [drain]);

  const retry = useCallback(() => {
    if (failedPayload.current !== null) {
      queued.current = failedPayload.current;
      failedPayload.current = null;
      activePromise.current = drain();
    }
  }, [drain]);

  const clearError = useCallback(() => {
    failedPayload.current = null;
    setError(null);
  }, []);

  return {
    enqueue,
    schedule,
    cancelScheduled,
    flush,
    state: { saving, error, retry, clearError } satisfies SaveQueueState,
  };
}
