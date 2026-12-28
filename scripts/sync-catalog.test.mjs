// Tests for sync-catalog.mjs, without network: node --test scripts/sync-catalog.test.mjs
// Each run gets a copy of the script next to its own catalog, and a fetch that answers from a list of releases.

import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { copyFileSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath, pathToFileURL } from 'node:url';

const script = join(dirname(fileURLToPath(import.meta.url)), 'sync-catalog.mjs');
const hash = (data) => createHash('sha256').update(data).digest('hex');
const url = (id, version) => `https://github.com/test/${id}/releases/download/v${version}/${id}-${version}.zip`;

// A zip with one stored file, as much as the script's reader looks at.
function packageOf(id, version, extra = '') {
  const name = Buffer.from('module.json');
  const data = Buffer.from(JSON.stringify({ id, version, extra }));
  const local = Buffer.alloc(30);
  local.writeUInt32LE(0x04034b50, 0);
  local.writeUInt16LE(name.length, 26);
  const central = Buffer.alloc(46);
  central.writeUInt32LE(0x02014b50, 0);
  central.writeUInt32LE(data.length, 20);
  central.writeUInt16LE(name.length, 28);
  const end = Buffer.alloc(22);
  end.writeUInt32LE(0x06054b50, 0);
  end.writeUInt16LE(1, 10);
  end.writeUInt32LE(local.length + name.length + data.length, 16);
  return Buffer.concat([local, name, data, central, name, end]);
}

const entryOf = (id, version, zip) => ({
  id, name: id, version, homepage: `https://github.com/test/${id}`, package: url(id, version), sha256: hash(zip), size: zip.length,
});

function sync(entries, released, ...args) {
  const root = mkdtempSync(join(tmpdir(), 'stk-sync-'));
  try {
    mkdirSync(join(root, 'scripts'));
    mkdirSync(join(root, 'catalog'));
    copyFileSync(script, join(root, 'scripts', 'sync-catalog.mjs'));
    const catalog = join(root, 'catalog', 'catalog.json');
    writeFileSync(catalog, JSON.stringify({ schema: 1, modules: entries }));
    const answers = {};
    for (const { id, version, zip, digest = `sha256:${hash(zip)}` } of released) {
      const asset = { name: `${id}-${version}.zip`, browser_download_url: url(id, version), size: zip.length, digest };
      answers[`https://api.github.com/repos/test/${id}/releases?per_page=50`] = { json: [{ assets: [asset], body: '- Better.', published_at: '2026-12-01T12:00:00Z' }] };
      answers[url(id, version)] = { zip: zip.toString('base64') };
    }
    const mock = join(root, 'fetch.mjs');
    writeFileSync(mock, `const answers = ${JSON.stringify(answers)};
      globalThis.fetch = async (address) => {
        const answer = answers[address];
        if (!answer) return new Response('', { status: 404 });
        return new Response(answer.zip ? Buffer.from(answer.zip, 'base64') : JSON.stringify(answer.json));
      };`);
    const run = spawnSync(process.execPath, ['--import', pathToFileURL(mock).href, join(root, 'scripts', 'sync-catalog.mjs'), ...args], { encoding: 'utf8' });
    return { ...run, modules: JSON.parse(readFileSync(catalog, 'utf8')).modules };
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
}

const old = packageOf('demo', '1.0.0');

test('a newer release is published', () => {
  const zip = packageOf('demo', '1.1.0');
  const run = sync([entryOf('demo', '1.0.0', old)], [{ id: 'demo', version: '1.1.0', zip }]);
  assert.equal(run.status, 0, run.stderr);
  assert.equal(run.stdout.trim(), 'demo 1.0.0 -> 1.1.0');
  assert.equal(run.modules[0].sha256, hash(zip));
  assert.equal(run.modules[0].package, url('demo', '1.1.0'));
});

test('an unchanged release changes nothing', () => {
  const run = sync([entryOf('demo', '1.0.0', old)], [{ id: 'demo', version: '1.0.0', zip: old }]);
  assert.equal(run.status, 0, run.stderr);
  assert.equal(run.stdout + run.stderr, '');
});

test('a published version whose file changed is refused', () => {
  const changed = packageOf('demo', '1.0.0', 'changed');
  for (const digest of [undefined, null]) {
    const entry = entryOf('demo', '1.0.0', old);
    const run = sync([entry], [{ id: 'demo', version: '1.0.0', zip: changed, digest }]);
    assert.equal(run.status, 1);
    assert.match(run.stderr, /^::error::demo: /);
    assert.equal(run.stdout, '');
    assert.deepEqual(run.modules[0], entry);
  }
});

test('a lower version is refused unless it is allowed for that module', () => {
  const zip = packageOf('demo', '0.9.0');
  const entry = entryOf('demo', '1.0.0', old);
  for (const args of [[], ['--allow-downgrade=other']]) {
    const run = sync([entry], [{ id: 'demo', version: '0.9.0', zip }], ...args);
    assert.equal(run.status, 1);
    assert.match(run.stderr, /^::error::demo: .*0\.9\.0/);
    assert.deepEqual(run.modules[0], entry);
  }
  const allowed = sync([entry], [{ id: 'demo', version: '0.9.0', zip }], '--allow-downgrade=other,demo');
  assert.equal(allowed.status, 0, allowed.stderr);
  assert.equal(allowed.modules[0].version, '0.9.0');
  assert.equal(allowed.modules[0].sha256, hash(zip));
});

test('a refused module does not hold back the others', () => {
  const entry = entryOf('demo', '1.0.0', old);
  const run = sync(
    [entry, entryOf('other', '1.0.0', packageOf('other', '1.0.0'))],
    [{ id: 'demo', version: '1.0.0', zip: packageOf('demo', '1.0.0', 'changed') }, { id: 'other', version: '1.0.1', zip: packageOf('other', '1.0.1') }],
  );
  assert.equal(run.status, 0);
  assert.match(run.stderr, /^::error::demo: /);
  assert.deepEqual(run.modules[0], entry);
  assert.equal(run.modules[1].version, '1.0.1');
});
