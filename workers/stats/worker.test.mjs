// Offline contract checks. No Cloudflare credentials, KV or sockets required.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const source = readFileSync(new URL('./worker.js', import.meta.url), 'utf8')
  .replace("import { connect } from 'cloudflare:sockets';", '')
  .replace('export default {', 'const worker = {');

function harness(players, state = {}) {
  const kv = new Map([['state', JSON.stringify({ samples: [], ...state })],
    ['payload', JSON.stringify({ launcher: { recent: [{ id: 'legacy' }] } })]]);
  const env = {
    STATS: {
      get(key, type) {
        const value = kv.get(key) ?? null;
        return type === 'json' ? JSON.parse(value) : value;
      },
      put(key, value) { kv.set(key, value); }
    },
    CF_ACCOUNT_ID: 'stub', CF_API_TOKEN: 'stub'
  };
  const api = vm.runInNewContext(source + '\n;({worker,collect,render})', {
    setTimeout, clearTimeout, AbortController, Response, URL,
    connect() { throw new Error('offline'); },
    async fetch(url, options) {
      if (url.includes('analytics_engine')) {
        assert.doesNotMatch(options.body, /LIMIT 40/);
        return Response.json({data: options.body.includes('GROUP BY installation')
          ? [{ installation: 'private-id', launches: 3 }] : []});
      }
      return Response.json({ ok: true, result: {players, peak_players: 33, status: 1} });
    }
  });
  return {
    async read() {
      const tasks = [];
      const reply = await api.worker.fetch({url: 'https://stub.invalid/', method: 'GET'}, env,
        {waitUntil(p) { tasks.push(p); }});
      await Promise.all(tasks);
      return reply.json();
    },
    collect: () => api.collect(env),
    state: () => JSON.parse(kv.get('state'))
  };
}

test('legacy payload and individual events do not appear in public JSON', async () => {
  const api = harness(12, {usage: {recent: [{id:'legacy'}]}});
  const first = await api.read();
  assert.doesNotMatch(JSON.stringify(first), /recent|legacy/);
  const payload = await api.read();
  assert.doesNotMatch(JSON.stringify(payload), /recent|legacy|private-id/);
  assert.equal(payload.launcher.usersToday, 1);
  assert.equal(payload.launcher.launchesToday, 3);
  assert.equal(payload.server.online, 12);
  assert.equal(payload.summary.peak, 33);
  assert.equal(api.state().samples.length, 1);
});

test('missing count and failed socket leave a gap while usage keeps updating', async () => {
  const api = harness(null);
  await api.collect();
  const data = await api.read();
  assert.equal(data.sampleCount, 0);
  assert.equal(data.updatedAt, null);
  assert.equal(data.launcher.usersWeek, 1);
  assert.equal(data.server.online, null);
});

test('zero is a valid sample, not a gap', async () => {
  const api = harness(0);
  await api.collect();
  const data = await api.read();
  assert.equal(data.sampleCount, 1);
  assert.equal(data.server.online, 0);
  assert.equal(data.ranges.day.buckets.at(-1).avg, 0);
});

test('stale summary disappears when the game server is unreachable', async () => {
  const api = harness(null, {summaryAt: Date.now() - 86400000, info: {peak_players: 70, players: 50}});
  await api.collect();
  const data = await api.read();
  assert.equal(data.summary.peak, null);
  assert.equal(data.server.online, null);
});
