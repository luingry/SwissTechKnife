// Gives this repository and every module's repository in catalog/catalog.json its webhook: npm run webhooks
//
// Run it after adding a module to the catalog. It can run any number of times: existing webhooks are updated. Each run
// makes a new secret, which goes to Cloudflare and GitHub over stdin and is never printed or saved.
// Needs wrangler and gh signed in, with admin rights on the repositories.

import { spawnSync } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

const OWN_REPO = 'luingry/SwissTechKnife';
const ENDPOINT = 'https://stk-catalog-worker.luingry-winputlan.workers.dev/github';
const here = (path) => fileURLToPath(new URL(path, import.meta.url));
const secret = randomBytes(32).toString('hex');

function run(command, args, input) {
  const result = spawnSync(command, args, { input, encoding: 'utf8', cwd: here('.') });
  if (result.status !== 0) throw new Error(`${result.stderr || result.stdout || result.error}`.replaceAll(secret, '***').trim());
  return result.stdout;
}

const api = (path, method = 'GET', body) =>
  JSON.parse(run('gh', ['api', '-X', method, path, ...(body ? ['--input', '-'] : [])], body && JSON.stringify(body)));

// Same rule as sourceRepo() in scripts/sync-catalog.mjs.
function sourceRepo(entry) {
  const match = /^https:\/\/github\.com\/([^/]+\/[^/#?]+)/i.exec(entry.homepage || '');
  return match ? match[1].replace(/\.git$/i, '') : OWN_REPO;
}

const events = new Map([[OWN_REPO, ['push']]]);
for (const entry of JSON.parse(readFileSync(here('../../catalog/catalog.json'), 'utf8')).modules) {
  const repo = sourceRepo(entry);
  if (repo === OWN_REPO) events.set(OWN_REPO, ['push', 'release']);
  else events.set(repo, ['release']);
}

run(process.execPath, [here('node_modules/wrangler/bin/wrangler.js'), 'secret', 'put', 'WEBHOOK_SECRET'], secret);

// One repository that fails must not leave the others with the old secret.
for (const [repo, wanted] of events) {
  try {
    const existing = api(`repos/${repo}/hooks`).find((hook) => hook.config.url === ENDPOINT);
    const body = { active: true, events: wanted, config: { url: ENDPOINT, content_type: 'json', insecure_ssl: '0', secret } };
    if (existing) api(`repos/${repo}/hooks/${existing.id}`, 'PATCH', body);
    else api(`repos/${repo}/hooks`, 'POST', { name: 'web', ...body });
    console.log(`${repo}: ${wanted.join(', ')} (${existing ? 'updated' : 'created'})`);
  } catch (error) {
    process.exitCode = 1;
    console.error(`${repo}: ${error.message}`);
  }
}
