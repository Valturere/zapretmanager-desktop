import test from 'node:test';
import assert from 'node:assert/strict';
import { AutosaveQueue, shallowEqualRecord } from './.compiled/autosave-core.js';
import { buildLineIndex, computeSearchMatches, formatFindCounter } from './.compiled/search-core.js';

function deferred() {
  let resolve;
  let reject;
  const promise = new Promise((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

function delay(ms) {
  return new Promise(resolve => setTimeout(resolve, ms));
}

test('1. Multiple edits during active save: flush waits for BOTH in-flight and queued requests', async () => {
  const first = deferred();
  const second = deferred();
  const sent = [];

  const queue = new AutosaveQueue({
    persist: async payload => {
      sent.push(payload);
      if (sent.length === 1) return first.promise;
      return second.promise;
    },
  });

  // Edit A starts saving immediately.
  queue.recordValidEdit({ a: 1, b: 0 });
  assert.equal(sent.length, 1);

  // Rapid edits B and C arrive while A is still in-flight (old bug overwrote activePromise!).
  queue.recordValidEdit({ a: 1, b: 1 });
  queue.recordValidEdit({ a: 1, b: 2 });

  let flushed = false;
  const flushPromise = queue.flush().then(res => {
    flushed = true;
    return res;
  });

  await delay(15);
  assert.equal(flushed, false, 'flush() must NOT resolve while request A is still in-flight');

  // Complete A; queue must now send coalesced latest state { a: 1, b: 2 } and STILL hold flush().
  first.resolve();
  await delay(15);
  assert.equal(sent.length, 2);
  assert.deepEqual(sent[1], { a: 1, b: 2 });
  assert.equal(flushed, false, 'flush() must NOT resolve while follow-up request C is still in-flight');

  second.resolve();
  const res = await flushPromise;
  assert.deepEqual(res, { ok: true });
  assert.equal(queue.hasPendingLocalChanges(), false);
});

test('2. Debounced edit followed by immediate close/flush cancels timer and confirms backend save', async () => {
  const gate = deferred();
  const sent = [];

  const queue = new AutosaveQueue({
    persist: async payload => {
      sent.push(payload);
      return gate.promise;
    },
  });

  queue.recordValidEdit({ primary: '1.1.1.1' }, 650);
  assert.equal(sent.length, 0, 'debounced edit should not fire synchronously');

  let flushDone = false;
  const flushPromise = queue.flush().then(res => {
    flushDone = true;
    return res;
  });

  // Flush immediately promoted debounced edit without waiting 650ms.
  await delay(10);
  assert.equal(sent.length, 1);
  assert.deepEqual(sent[0], { primary: '1.1.1.1' });
  assert.equal(flushDone, false, 'flush() must wait for backend confirmation');

  gate.resolve();
  const res = await flushPromise;
  assert.deepEqual(res, { ok: true });
});

test('3. Save queued while backend is busy waits for busy=false and persists; times out cleanly if stuck busy', async () => {
  const sent = [];
  const queue = new AutosaveQueue({
    persist: async payload => {
      await delay(10);
      sent.push(payload);
    },
    defaultBusyTimeoutMs: 500,
  });

  queue.setBusy(true);
  queue.recordValidEdit({ game: 'all' });
  assert.equal(sent.length, 0);

  let resolved = false;
  const flushPromise = queue.flush(400).then(res => {
    resolved = true;
    return res;
  });

  await delay(25);
  assert.equal(resolved, false, 'flush() must wait while backend is busy and work is queued');
  assert.equal(sent.length, 0);

  queue.setBusy(false);
  const res = await flushPromise;
  assert.deepEqual(res, { ok: true });
  assert.deepEqual(sent, [{ game: 'all' }]);

  // Also test busy timeout returning explicit { ok: false, reason: 'busy' } without losing queued item.
  queue.setBusy(true);
  queue.recordValidEdit({ game: 'udp' });
  const timedOut = await queue.flush(35);
  assert.equal(timedOut.ok, false);
  assert.equal(timedOut.reason, 'busy');
  assert.equal(queue.hasPendingLocalChanges(), true);

  queue.setBusy(false);
  const finalRes = await queue.flush(200);
  assert.deepEqual(finalRes, { ok: true });
  assert.deepEqual(sent[1], { game: 'udp' });
});

test('4. Stale backend snapshot containing edit A does NOT clobber newer local edit B, while idle external change syncs', async () => {
  const saveA = deferred();
  const saveB = deferred();
  let calls = 0;

  const initial = { dns: 'system', autoIpSet: false };
  let draft = { ...initial };
  let lastConfirmed = { ...initial };

  const queue = new AutosaveQueue({
    persist: async payload => {
      calls += 1;
      if (calls === 1) {
        await saveA.promise;
      } else {
        await saveB.promise;
      }
      lastConfirmed = payload;
    },
  });

  // 1. User changes A (dns = cloudflare), save A starts.
  draft = { dns: 'cloudflare', autoIpSet: false };
  queue.recordValidEdit(draft);

  // 2. While save A is in-flight, user changes B (autoIpSet = true) with debounce.
  draft = { dns: 'cloudflare', autoIpSet: true };
  queue.recordValidEdit(draft, 650);

  // 3. Backend finishes A and sends snapshot containing A (WITHOUT B!).
  saveA.resolve();
  await delay(10);
  const staleSnapshot = { dns: 'cloudflare', autoIpSet: false };
  const adoptStale = queue.shouldAdoptIncomingSnapshot(staleSnapshot, draft, lastConfirmed, shallowEqualRecord);
  assert.equal(adoptStale, false, 'Stale snapshot A must NOT overwrite newer unsaved draft B');
  assert.deepEqual(draft, { dns: 'cloudflare', autoIpSet: true });

  // 4. Flush B to completion.
  const flushPromise = queue.flush();
  await delay(10);
  saveB.resolve();
  assert.deepEqual(await flushPromise, { ok: true });

  // 5. Now idle: an external change (e.g., tray switches DNS to quad9) MUST be adopted.
  const traySnapshot = { dns: 'quad9', autoIpSet: true };
  const adoptExternal = queue.shouldAdoptIncomingSnapshot(traySnapshot, draft, lastConfirmed, shallowEqualRecord);
  assert.equal(adoptExternal, true, 'External tray update must sync when no local edits are pending');
});

test('5. First request fails and subsequent user edit succeeds cleanly', async () => {
  let attempt = 0;
  const saved = [];
  const queue = new AutosaveQueue({
    persist: async payload => {
      attempt += 1;
      if (attempt === 1) throw new Error('Временная ошибка DNS');
      saved.push(payload);
    },
  });

  queue.recordValidEdit({ dns: 'google' });
  const failRes = await queue.flush();
  assert.equal(failRes.ok, false);
  assert.equal(failRes.reason, 'error');
  assert.match(failRes.error, /DNS/);

  // User makes a follow-up edit -> clears error and succeeds.
  queue.recordValidEdit({ dns: 'quad9' });
  const okRes = await queue.flush();
  assert.deepEqual(okRes, { ok: true });
  assert.deepEqual(saved, [{ dns: 'quad9' }]);
  assert.equal(queue.getState().error, null);
});

test('6. Explicit retry() re-sends failed payload and succeeds', async () => {
  let failOnce = true;
  const saved = [];
  const queue = new AutosaveQueue({
    persist: async payload => {
      if (failOnce) {
        failOnce = false;
        throw new Error('Нет доступа к файлу');
      }
      saved.push(payload);
    },
  });

  queue.recordValidEdit({ port: '1443' });
  const first = await queue.flush();
  assert.equal(first.ok, false);
  assert.equal(first.reason, 'error');
  assert.equal(queue.getState().hasFailed, true);

  const retried = await queue.retry();
  assert.deepEqual(retried, { ok: true });
  assert.deepEqual(saved, [{ port: '1443' }]);
  assert.equal(queue.getState().hasFailed, false);
});

test('7 & 8. Close-to-tray and full-exit lifecycle simulation during save, error, retry, and invalid draft', async () => {
  const gate = deferred();
  let shouldFail = true;
  const persisted = [];

  const queue = new AutosaveQueue({
    persist: async payload => {
      await gate.promise;
      if (shouldFail) throw new Error('Диск переполнен');
      persisted.push(payload);
    },
  });

  // Simulate user edit right before clicking Close-to-Tray or Full Exit.
  queue.recordValidEdit({ theme: 'light' }, 650);
  const closeFlush = queue.flush();
  await delay(10);
  gate.resolve();
  const closeResult = await closeFlush;

  // On failure, neither hide-to-tray nor full-exit may silently proceed!
  assert.equal(closeResult.ok, false);
  assert.equal(closeResult.reason, 'error');
  assert.equal(persisted.length, 0);

  // User chooses "Повторить" in exit dialog -> succeeds and permits exit.
  shouldFail = false;
  const retryResult = await queue.retry();
  assert.deepEqual(retryResult, { ok: true });
  assert.deepEqual(persisted, [{ theme: 'light' }]);

  // Invalid draft must NEVER be persisted and flush() must report reason='invalid'.
  queue.recordInvalidEdit();
  const invalidResult = await queue.flush();
  assert.equal(invalidResult.ok, false);
  assert.equal(invalidResult.reason, 'invalid');
  assert.equal(persisted.length, 1);
});

test('9. Rapid sequential edits across different Settings fields merge without losing any key', async () => {
  const firstGate = deferred();
  const sent = [];

  const queue = new AutosaveQueue({
    persist: async patch => {
      sent.push({ ...patch });
      if (sent.length === 1) await firstGate.promise;
    },
    merge: (queued, incoming) => ({ ...queued, ...incoming }),
  });

  // Toggle 1 starts immediately.
  queue.recordValidEdit({ theme: 'light' });
  // Toggles 2, 3, 4 arrive while Toggle 1 is still in-flight!
  queue.recordValidEdit({ closeToTray: false });
  queue.recordValidEdit({ updates: false });
  queue.recordValidEdit({ interval: '12h' });

  const flushPromise = queue.flush();
  await delay(10);
  firstGate.resolve();
  const res = await flushPromise;

  assert.deepEqual(res, { ok: true });
  assert.equal(sent.length, 2);
  assert.deepEqual(sent[0], { theme: 'light' });
  assert.deepEqual(sent[1], { closeToTray: false, updates: false, interval: '12h' });
});

test('10. Component unmount during active debounce promotes and persists valid edit instead of dropping it', async () => {
  const saved = [];
  const queue = new AutosaveQueue({
    persist: async payload => {
      await delay(10);
      saved.push(payload);
    },
  });

  queue.recordValidEdit({ tcpPorts: '27000-27200' }, 650);
  assert.equal(saved.length, 0);

  // Component unmounts before 650ms timer expires.
  queue.onUnmount();
  await delay(30);
  assert.deepEqual(saved, [{ tcpPorts: '27000-27200' }]);
});

test('11. Search match cap detects >100 000 matches in O(1) without reporting truncated total as exact', () => {
  // Exact 100,000 matches -> NOT capped.
  const exactText = '1\n'.repeat(100_000);
  const exactIndex = buildLineIndex(exactText);
  const exactResult = computeSearchMatches(exactText, '1', exactIndex);
  assert.equal(exactResult.matches.length, 100_000);
  assert.equal(exactResult.capped, false);
  assert.equal(formatFindCounter(0, exactResult.matches.length, exactResult.capped), '1/100000');

  // 100,001+ matches -> capped === true and counter displays 100 000+ (not false exact 100000).
  const overText = '1\n'.repeat(100_005);
  const overIndex = buildLineIndex(overText);
  const overResult = computeSearchMatches(overText, '1', overIndex);
  assert.equal(overResult.matches.length, 100_000);
  assert.equal(overResult.capped, true);
  const formatted = formatFindCounter(2, overResult.matches.length, overResult.capped);
  assert.match(formatted, /^3\/100[\s\u00A0]000\+$/);
});
