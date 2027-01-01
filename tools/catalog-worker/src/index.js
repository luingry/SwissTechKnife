// Cloudflare Worker that gets a new release to every running SwissTechKnife within seconds.
//
//   module release published --webhook--> POST /github --> dispatches the Sync catalog workflow
//   catalog.json pushed      --webhook--> POST /github --> sends the commit to every app connected to /updates
//
// Apps only listen: they hold one WebSocket each and ask for nothing until a message arrives. Everything lives in one
// Durable Object (Hub) whose sockets hibernate, so connected apps cost nothing while there is no news.
//
// Every minute a cron looks for what a lost webhook would have announced (with ETags, so unchanged repositories cost
// nothing). Module repositories without a webhook work too, up to a minute later.
//
// Module repositories are derived exactly like scripts/sync-catalog.mjs does: the GitHub `homepage` of each
// catalog module, or this repository for modules without one.
//
// Stored in the Hub, and written only when something changed:
//   state: { repos: { "<owner>/<repo>": { pkg, etag, etagSavedAt } }, headEtag }   (pkg: newest module zip name)
//   head:  { commit, at }   the last commit that changed the catalog
// A repository seen for the first time (including the very first run) is seeded without dispatching.

import { DurableObject } from 'cloudflare:workers';

const OWN_REPO = 'luingry/SwissTechKnife';
const CATALOG_PATH = 'catalog/catalog.json';
const WORKFLOW = 'sync-catalog.yml';
const USER_AGENT = 'stk-catalog-worker';
// An ETag can change without a new release (asset download counts are part of the response): such changes are saved
// at most this often.
const ETAG_SAVE_INTERVAL_MS = 10 * 60 * 1000;
// Enough to reach past a few app-only releases to the newest module package.
const RELEASES_PER_PAGE = 10;

export default {
  async fetch(request, env, ctx) {
    const { pathname } = new URL(request.url);
    if (pathname === '/updates') {
      if (request.headers.get('Upgrade')?.toLowerCase() !== 'websocket') {
        return new Response('WebSocket only', { status: 426 });
      }
      return hub(env).fetch(request);
    }
    if (pathname === '/github' && request.method === 'POST') return receiveWebhook(request, env, ctx);
    return new Response(null, { status: 404 });
  },

  async scheduled(_controller, env) {
    await hub(env).tick();
  },
};

const hub = (env) => env.HUB.get(env.HUB.idFromName('hub'));

async function receiveWebhook(request, env, ctx) {
  const body = await request.arrayBuffer();
  if (!(await isSigned(body, request.headers.get('X-Hub-Signature-256'), env.WEBHOOK_SECRET))) {
    return new Response(null, { status: 401 });
  }
  const event = request.headers.get('X-GitHub-Event');
  const payload = JSON.parse(new TextDecoder().decode(body));
  const repo = payload.repository?.full_name?.toLowerCase();
  if (event === 'release' && payload.action === 'published' && repo) {
    // GitHub waits 10 s at most for an answer, so the work goes on after it.
    ctx.waitUntil(hub(env).checkReleases(repo));
  } else if (event === 'push' && repo === OWN_REPO.toLowerCase() && payload.ref === 'refs/heads/main') {
    const commit = payload.commits?.findLast((c) => [...c.added, ...c.modified].includes(CATALOG_PATH));
    if (commit) await hub(env).announce({ commit: commit.id, at: Date.parse(commit.timestamp) });
  }
  return new Response(null, { status: 202 });
}

async function isSigned(body, signature, secret) {
  const hex = /^sha256=([0-9a-f]{64})$/.exec(signature ?? '')?.[1];
  if (!hex || !secret) return false;
  const key = await crypto.subtle.importKey('raw', new TextEncoder().encode(secret), { name: 'HMAC', hash: 'SHA-256' }, false, ['verify']);
  return crypto.subtle.verify('HMAC', key, Uint8Array.from(hex.match(/../g), (byte) => parseInt(byte, 16)), body);
}

export class Hub extends DurableObject {
  // Checks wait for each other: two at once would overwrite each other's state and dispatch twice.
  #checks = Promise.resolve();

  // A new listener hears the current commit right away, which covers whatever it missed while disconnected.
  async fetch() {
    const [client, server] = Object.values(new WebSocketPair());
    this.ctx.acceptWebSocket(server);
    const head = await this.ctx.storage.get('head');
    if (head) server.send(catalogMessage(head));
    return new Response(null, { status: 101, webSocket: client });
  }

  // Apps have nothing to say; anything else talking here must not keep the Hub busy.
  webSocketMessage(socket) {
    socket.close(1008, 'listen only');
  }

  webSocketError() {}

  async announce(head) {
    const known = await this.ctx.storage.get('head');
    // The API can lag behind a webhook: an older commit never replaces a newer one.
    if (known && (known.commit === head.commit || head.at < known.at)) return;
    await this.ctx.storage.put('head', head);
    const sockets = this.ctx.getWebSockets();
    for (const socket of sockets) {
      try {
        socket.send(catalogMessage(head));
      } catch {
        // Already closing: it hears the commit when it connects again.
      }
    }
    console.log(`catalog ${head.commit}: told ${sockets.length} app(s)`);
  }

  tick() {
    return this.#enqueue(async () => {
      await this.#checkReleases();
      await this.#checkCatalog();
    });
  }

  checkReleases(repo) {
    return this.#enqueue(() => this.#checkReleases(repo));
  }

  #enqueue(check) {
    const result = this.#checks.then(check);
    this.#checks = result.catch(() => {});
    return result;
  }

  // Dispatches the workflow once when a repository (only `onlyRepo`, when given) has a new module package.
  async #checkReleases(onlyRepo) {
    if (!this.env.GITHUB_TOKEN) {
      console.error('GITHUB_TOKEN secret is not set');
      return;
    }
    const state = (await this.ctx.storage.get('state')) ?? { repos: {} };
    let modules;
    try {
      modules = await catalogModules((await this.ctx.storage.get('head'))?.commit ?? 'main');
    } catch (error) {
      console.error(`catalog: ${error.message}`);
      return;
    }

    const now = Date.now();
    const before = {};
    let dirty = false;
    // Sequential on purpose: a handful of repositories, and the plan allows 50 subrequests.
    for (const [repo, ids] of modules) {
      if (onlyRepo && repo !== onlyRepo) continue;
      const seen = state.repos[repo];
      let result;
      try {
        result = await recentReleases(this.env, repo, seen?.etag);
      } catch (error) {
        console.error(`${repo}: ${error.message}`);
        continue;
      }
      if (result.notModified) continue;

      const { releases, etag } = result;
      // A release whose package is still uploading does not count yet (the sync would find nothing), so the next
      // tick looks again.
      const pkg = newestPackage(releases, ids) ?? seen?.pkg ?? null;
      if (!seen) {
        console.log(`${repo}: seeded at ${pkg ?? 'no release'}`);
      } else if (pkg !== seen.pkg) {
        console.log(`${repo}: ${seen.pkg ?? 'none'} -> ${pkg}`);
        before[repo] = seen;
      } else if (etag === seen.etag || now - (seen.etagSavedAt ?? 0) < ETAG_SAVE_INTERVAL_MS) {
        continue;
      }
      state.repos[repo] = { pkg, etag, etagSavedAt: now };
      dirty = true;
    }

    if (Object.keys(before).length) {
      try {
        await dispatchSync(this.env);
        console.log(`dispatched ${WORKFLOW}`);
      } catch (error) {
        // Forget the new packages so the next tick dispatches again.
        console.error(`dispatch: ${error.message}`);
        Object.assign(state.repos, before);
      }
    }
    if (dirty) await this.ctx.storage.put('state', state);
  }

  // The catalog's last commit, for a push whose webhook never arrived.
  async #checkCatalog() {
    if (!this.env.GITHUB_TOKEN) return;
    const state = (await this.ctx.storage.get('state')) ?? { repos: {} };
    try {
      const result = await github(this.env, `repos/${OWN_REPO}/commits?sha=main&path=${CATALOG_PATH}&per_page=1`, state.headEtag);
      if (result.notModified) return;
      const [commit] = result.body;
      if (commit) await this.announce({ commit: commit.sha, at: Date.parse(commit.commit.committer.date) });
      await this.ctx.storage.put('state', { ...state, headEtag: result.etag });
    } catch (error) {
      console.error(`catalog commit: ${error.message}`);
    }
  }
}

// What the app's UpdateListener reads. Apps ignore messages they do not know, so more kinds can follow.
const catalogMessage = (head) => `catalog ${head.commit}`;

// Map of "<owner>/<repo>" (lower case) -> module ids published from it.
async function catalogModules(ref) {
  const response = await fetch(`https://raw.githubusercontent.com/${OWN_REPO}/${ref}/${CATALOG_PATH}`, {
    headers: { 'User-Agent': USER_AGENT },
  });
  if (!response.ok) throw new Error(`HTTP ${response.status}`);
  const catalog = await response.json();
  const repos = new Map();
  for (const entry of catalog.modules ?? []) {
    if (!entry?.id) continue;
    const repo = sourceRepo(entry).toLowerCase();
    if (!repos.has(repo)) repos.set(repo, []);
    repos.get(repo).push(entry.id);
  }
  return repos;
}

// Same rule as sourceRepo() in scripts/sync-catalog.mjs.
function sourceRepo(entry) {
  const match = /^https:\/\/github\.com\/([^/]+\/[^/#?]+)/i.exec(entry.homepage || '');
  return match ? match[1].replace(/\.git$/i, '') : OWN_REPO;
}

// Name of the highest-versioned uploaded <id>-<x.y.z>.zip asset, like newestRelease() in scripts/sync-catalog.mjs.
// Repositories that also publish app releases (e.g. tags vX alongside module-vX) are why /releases/latest is not
// enough: the latest release may carry no module package at all.
function newestPackage(releases, ids) {
  let best = null;
  for (const release of releases) {
    if (release.draft || release.prerelease) continue;
    for (const asset of release.assets ?? []) {
      if (asset.state !== 'uploaded') continue;
      for (const id of ids) {
        if (!asset.name.startsWith(`${id}-`)) continue;
        const match = /^(\d+)\.(\d+)\.(\d+)\.zip$/.exec(asset.name.slice(id.length + 1));
        if (!match) continue;
        const version = match.slice(1).map(Number);
        if (!best || compareVersions(version, best.version) > 0) best = { name: asset.name, version };
      }
    }
  }
  return best?.name ?? null;
}

function compareVersions(a, b) {
  for (let i = 0; i < 3; i++) if (a[i] !== b[i]) return a[i] - b[i];
  return 0;
}

function githubHeaders(env) {
  return {
    Authorization: `Bearer ${env.GITHUB_TOKEN}`,
    Accept: 'application/vnd.github+json',
    'X-GitHub-Api-Version': '2022-11-28',
    'User-Agent': USER_AGENT,
  };
}

async function github(env, path, etag) {
  const headers = githubHeaders(env);
  if (etag) headers['If-None-Match'] = etag;
  const response = await fetch(`https://api.github.com/${path}`, { headers });
  if (response.status === 304) return { notModified: true };
  if (!response.ok) {
    const remaining = response.headers.get('X-RateLimit-Remaining');
    throw new Error(`HTTP ${response.status}${remaining === '0' ? ' (rate limited)' : ''}`);
  }
  return { body: await response.json(), etag: response.headers.get('ETag') };
}

async function recentReleases(env, repo, etag) {
  const result = await github(env, `repos/${repo}/releases?per_page=${RELEASES_PER_PAGE}`, etag);
  return result.notModified ? result : { releases: result.body, etag: result.etag };
}

async function dispatchSync(env) {
  const response = await fetch(`https://api.github.com/repos/${OWN_REPO}/actions/workflows/${WORKFLOW}/dispatches`, {
    method: 'POST',
    headers: { ...githubHeaders(env), 'Content-Type': 'application/json' },
    body: JSON.stringify({ ref: 'main' }),
  });
  if (!response.ok) throw new Error(`HTTP ${response.status}`);
}
