// Runs the Worker in workerd (Miniflare) against a scripted GitHub: npm test
import assert from 'node:assert/strict';
import { createHmac } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { after, beforeEach, test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { convertV4MiniflareOptions, Miniflare, Response } from 'miniflare';

const SECRET = 'test-secret';
const OWN = 'luingry/SwissTechKnife';
const script = readFileSync(fileURLToPath(new URL('../src/index.js', import.meta.url)), 'utf8');
const sha = (digit) => String(digit).repeat(40);
const wait = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

let github;
let mf;

function release(name) {
  return { assets: [{ name, state: 'uploaded' }] };
}

// The few GitHub answers the Worker reads. `calls` holds every request that got more than a 304.
function answer(request) {
  const url = new URL(request.url);
  if (request.method === 'POST') {
    github.calls.push(`POST ${url.pathname}`);
    return new Response(null, { status: github.dispatchStatus });
  }
  let body;
  if (url.hostname === 'raw.githubusercontent.com') body = { modules: [{ id: 'demo', homepage: 'https://github.com/luingry/Demo' }] };
  else if (url.pathname.endsWith('/releases')) body = github.releases;
  else if (url.pathname === `/repos/${OWN}/commits`) body = [{ sha: github.head.sha, commit: { committer: { date: github.head.date } } }];
  else return new Response(null, { status: 404 });
  const text = JSON.stringify(body);
  const etag = `"${Buffer.from(text).toString('base64url')}"`;
  if (request.headers.get('If-None-Match') === etag) return new Response(null, { status: 304 });
  return new Response(text, { headers: { ETag: etag } });
}

const dispatches = () => github.calls.filter((call) => call.endsWith('/dispatches')).length;

async function hook(event, payload, secret = SECRET) {
  const body = JSON.stringify(payload);
  const response = await mf.dispatchFetch('http://worker/github', {
    method: 'POST',
    body,
    headers: { 'X-GitHub-Event': event, 'X-Hub-Signature-256': `sha256=${createHmac('sha256', secret).update(body).digest('hex')}` },
  });
  return response.status;
}

const push = (id, date, files = ['catalog/catalog.json'], ref = 'refs/heads/main', repo = OWN) =>
  hook('push', { ref, repository: { full_name: repo }, commits: [{ id, timestamp: date, added: [], modified: files }] });

async function listen() {
  const { webSocket } = await mf.dispatchFetch('http://worker/updates', { headers: { Upgrade: 'websocket' } });
  const messages = [];
  let closed = null;
  webSocket.addEventListener('message', (event) => messages.push(event.data));
  webSocket.addEventListener('close', (event) => { closed = event.code; });
  webSocket.accept();
  await wait(50);
  return { messages, send: (text) => webSocket.send(text), closed: () => closed };
}

const tick = async () => (await mf.getWorker()).scheduled({ cron: '* * * * *' });

async function until(condition) {
  for (let i = 0; i < 60 && !condition(); i++) await wait(50);
  assert.ok(condition(), condition.toString());
}

beforeEach(async () => {
  github = { calls: [], dispatchStatus: 204, releases: [release('demo-1.0.0.zip')], head: { sha: sha(1), date: '2027-01-01T10:00:00Z' } };
  await mf?.dispose();
  mf = new Miniflare(convertV4MiniflareOptions({
    modules: true,
    script,
    compatibilityDate: '2026-11-01',
    durableObjects: { HUB: { className: 'Hub', useSQLite: true } },
    bindings: { GITHUB_TOKEN: 'test', WEBHOOK_SECRET: SECRET },
    outboundService: answer,
  }));
});

after(() => mf?.dispose());

test('a catalog push reaches every listener, and later ones when they connect', async () => {
  const [a, b] = [await listen(), await listen()];
  assert.equal(await push(sha(2), '2027-01-01T11:00:00Z'), 202);
  await until(() => a.messages.length === 1 && b.messages.length === 1);
  assert.deepEqual(a.messages, [`catalog ${sha(2)}`]);
  assert.deepEqual((await listen()).messages, [`catalog ${sha(2)}`]);
});

test('other pushes say nothing, and an older commit never replaces a newer one', async () => {
  const app = await listen();
  await push(sha(3), '2027-01-01T11:00:00Z', ['README.md']);
  await push(sha(3), '2027-01-01T11:00:00Z', undefined, 'refs/heads/other');
  await push(sha(3), '2027-01-01T11:00:00Z', undefined, undefined, 'luingry/Demo');
  await push(sha(4), '2027-01-01T12:00:00Z');
  await push(sha(4), '2027-01-01T12:00:00Z');
  await tick(); // the API still answers with the 10:00 commit
  await wait(100);
  assert.deepEqual(app.messages, [`catalog ${sha(4)}`]);
});

test('the cron announces a push whose webhook was lost, once', async () => {
  const app = await listen();
  await tick();
  await tick();
  await until(() => app.messages.length > 0);
  github.head = { sha: sha(5), date: '2027-01-01T13:00:00Z' };
  await tick();
  await until(() => app.messages.length > 1);
  assert.deepEqual(app.messages, [`catalog ${sha(1)}`, `catalog ${sha(5)}`]);
});

test('a published release dispatches the sync once, webhook and cron together', async () => {
  await tick();
  assert.equal(dispatches(), 0, 'the first run only seeds');
  github.releases = [release('demo-1.1.0.zip'), ...github.releases];
  await hook('release', { action: 'published', repository: { full_name: 'luingry/Demo' } });
  await tick();
  await until(() => dispatches() > 0);
  await tick();
  assert.equal(dispatches(), 1);
});

test('a failed dispatch is tried again', async () => {
  await tick();
  github.releases = [release('demo-1.1.0.zip')];
  github.dispatchStatus = 500;
  await tick();
  github.dispatchStatus = 204;
  await tick();
  await tick();
  assert.equal(dispatches(), 2);
});

test('only signed webhooks count, and only sockets may listen', async () => {
  const app = await listen();
  assert.equal(await hook('push', { ref: 'refs/heads/main' }, 'wrong'), 401);
  assert.equal((await mf.dispatchFetch('http://worker/github', { method: 'POST', body: '{}' })).status, 401);
  assert.equal((await mf.dispatchFetch('http://worker/updates')).status, 426);
  assert.equal((await mf.dispatchFetch('http://worker/')).status, 404);
  assert.deepEqual(app.messages, []);
  app.send('hello');
  await until(() => app.closed() === 1008);
});
