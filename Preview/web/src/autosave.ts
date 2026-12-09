import { useCallback, useEffect, useRef, useState } from 'react';
import { AutosaveQueue } from './autosave-core';
import type { FlushController, FlushResult } from './autosave-core';

export type { FlushController, FlushResult };

export interface SaveQueueState {
  saving: boolean;
  error: string | null;
  retry: () => void;
  clearError: () => void;
}

/**
 * Serialized autosave coordinator backed by AutosaveQueue.
 * - Never overwrites an active drain Promise with an already-resolved Promise;
 * - Coalesces rapid edits and waits for backend busy state during flush();
 * - Tracks monotonic edit revisions so stale snapshots never clobber newer local edits;
 * - Promotes pending debounced valid edits on component unmount instead of dropping them.
 */
export function useAutosaveCoordinator<TPayload>(
  persist: (payload: TPayload) => Promise<void>,
  busy: boolean,
  options?: { merge?: (queued: TPayload, incoming: TPayload) => TPayload },
) {
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const queueRef = useRef<AutosaveQueue<TPayload> | null>(null);
  if (!queueRef.current) {
    queueRef.current = new AutosaveQueue<TPayload>({
      persist,
      merge: options?.merge,
      onStateChange: next => {
        setSaving(next.saving);
        setError(next.error);
      },
    });
  }

  queueRef.current.setPersist(persist);

  useEffect(() => {
    queueRef.current?.setBusy(busy);
  }, [busy]);

  useEffect(() => {
    const queue = queueRef.current;
    return () => {
      queue?.onUnmount();
    };
  }, []);

  const enqueue = useCallback((payload: TPayload) => {
    queueRef.current?.recordValidEdit(payload, 0);
  }, []);

  const schedule = useCallback((payload: TPayload, delayMs = 650) => {
    queueRef.current?.recordValidEdit(payload, delayMs);
  }, []);

  const recordInvalid = useCallback(() => {
    queueRef.current?.recordInvalidEdit();
  }, []);

  const cancelScheduled = useCallback(() => {
    queueRef.current?.cancelScheduled();
  }, []);

  const flush = useCallback(async (busyTimeoutMs?: number): Promise<FlushResult> => {
    if (!queueRef.current) return { ok: true };
    return queueRef.current.flush(busyTimeoutMs);
  }, []);

  const retryAsync = useCallback(async (busyTimeoutMs?: number): Promise<FlushResult> => {
    if (!queueRef.current) return { ok: true };
    return queueRef.current.retry(busyTimeoutMs);
  }, []);

  const retry = useCallback(() => {
    void retryAsync();
  }, [retryAsync]);

  const clearError = useCallback(() => {
    queueRef.current?.clearError();
  }, []);

  const discard = useCallback(() => {
    queueRef.current?.discardPendingAndErrors();
  }, []);

  const shouldAdoptSnapshot = useCallback(<TSnapshot,>(
    incoming: TSnapshot,
    currentDraft: TSnapshot,
    lastConfirmed: TSnapshot,
    equals: (a: TSnapshot, b: TSnapshot) => boolean,
  ): boolean => {
    return queueRef.current?.shouldAdoptIncomingSnapshot(incoming, currentDraft, lastConfirmed, equals) ?? true;
  }, []);

  const hasPendingChanges = useCallback((): boolean => {
    return queueRef.current?.hasPendingLocalChanges() ?? false;
  }, []);

  const controllerRef = useRef<FlushController | null>(null);
  if (!controllerRef.current) {
    controllerRef.current = {
      flush: () => flush(),
      retry: () => retryAsync(),
      discard: () => discard(),
    };
  }

  return {
    enqueue,
    schedule,
    recordInvalid,
    cancelScheduled,
    flush,
    retryAsync,
    discard,
    shouldAdoptSnapshot,
    hasPendingChanges,
    controller: controllerRef.current,
    state: { saving, error, retry, clearError } satisfies SaveQueueState,
  };
}
