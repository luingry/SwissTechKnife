# Catalog worker

A Cloudflare Worker (free plan) that gets a new release to every running SwissTechKnife within seconds.

```
module release published ──webhook──▶ Worker ──dispatch──▶ Sync catalog workflow ──push──▶ main
catalog.json pushed      ──webhook──▶ Worker ──WebSocket──▶ every connected app
```

## Why

- `.github/workflows/sync-catalog.yml` has a `*/15` cron, but GitHub starves it: scheduled runs happen 4 to 12 hours
  apart. Something has to start it, with one token instead of one per module repository.
- The published catalog's address (`raw.githubusercontent.com/…/main/…`) is cached for 5 minutes, and a query string does
  not get around it. An app that polls it hears late however often it asks. The address of a commit has no such delay, but
  somebody has to name the commit.

## What it does

| Address | For |
|---|---|
| `GET /updates` (WebSocket) | The app (`UpdateListener`). Sends `catalog <commit>` when it connects and whenever the catalog changes. Apps never send anything. |
| `POST /github` | GitHub's webhooks: `release` from the module repositories, `push` from this one. Requests without a valid signature are refused. |

Everything happens in one Durable Object, `Hub`. Its sockets hibernate: connected apps cost nothing while there is no news.

Every minute (cron) it also looks for what a lost webhook would have announced: the newest `<id>-<x.y.z>.zip` of each
module's repository, and the catalog's last commit. Requests carry ETags, and a `304` costs nothing against GitHub's rate
limit. So a module repository without a webhook still works, up to a minute later. Repositories are derived like
`sourceRepo()` in `scripts/sync-catalog.mjs`; one seen for the first time is recorded without dispatching.

Not `/releases/latest`: repositories that also publish app releases (SmoothMice) would hide their module package.

## Free plan

A connection is one request, whatever its length; messages to apps and keep-alive frames are free. The limit is 100,000
requests a day, for all apps together. The cron uses 1,440. Past the limit apps cannot connect and check every 2 minutes
by themselves until midnight UTC.

## Test and deploy

Needs Node.js 22.19 or newer.

```powershell
cd tools/catalog-worker
npm ci
npm test
npx wrangler deploy
npx wrangler secret put GITHUB_TOKEN
npm run webhooks
```

- `GITHUB_TOKEN`: fine-grained PAT with **Actions: Read and write** on `luingry/SwissTechKnife`.
- `WEBHOOK_SECRET`: what GitHub signs its webhooks with. `npm run webhooks` makes and sets it.

Both live only as Worker secrets; never put them in `wrangler.toml` or the logs. A deploy drops every connection; apps come
back within seconds.

### Webhooks

`npm run webhooks` gives this repository (`push`) and every module's repository in the catalog (`release`) its webhook, with a
new secret each time. **Run it after adding a module to the catalog**; until then that module's releases are found by the
cron, up to a minute later. It needs `gh` signed in with admin rights on the repositories.

The address is also in the app (`UpdateListener.DefaultEndpoint`): changing it needs a release, and older versions go back
to checking every 2 minutes.

## Operate

- Logs: `npx wrangler tail stk-catalog-worker`, or Workers > stk-catalog-worker > Logs in the dashboard.
- Webhook deliveries, with a button to send one again: **Settings > Webhooks > Recent Deliveries** of the repository.
- Token expired or revoked: ticks log `HTTP 401`; set a new one with `npx wrangler secret put GITHUB_TOKEN`.
