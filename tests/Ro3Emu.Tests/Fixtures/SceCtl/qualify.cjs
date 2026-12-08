'use strict';

const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { spawnSync } = require('node:child_process');

const [launcher, url, output, phase] = process.argv.slice(2);
const session = path.join(output, 'panel-session.json');
const crossing = 'trail-crossing';
const studioRevision = 9;
const order = [crossing, 'trail-dialogue', 'waystation', 'crossing-merchant', 'crossing-workshop',
  'crossing-watch', 'crossing-cellar', 'crossing-keep'];
const env = { ...process.env, SCECTL_URL: url, SCECTL_SESSION: session,
  SCECTL_ACCOUNT: 'content-operator', SCECTL_PASSWORD: 'local-password' };

function invoke(args, exit = 0, code = undefined, changes = {}) {
  const result = spawnSync(launcher, args.map(String), { env: { ...env, ...changes }, encoding: 'utf8', timeout: 35_000 });
  assert.ifError(result.error);
  console.log(JSON.stringify({ args, exit: result.status, stdout: result.stdout.trim() }));
  assert.equal(result.stderr, '');
  assert.equal(result.status, exit);
  assert.equal(result.stdout.trim().split('\n').length, 1);
  const reply = JSON.parse(result.stdout);
  assert.equal(reply.ok, exit === 0);
  if (code) assert.equal(reply.diagnostics[0].code, code);
  return exit === 0 ? reply.result : reply.diagnostics[0];
}

function expectStatus(running, selected, latest) {
  assert.deepEqual(invoke(['status']), { running, selected, latest, restartPending: running !== selected });
}

function buildPack(slot) {
  const source = JSON.parse(fs.readFileSync(path.join(__dirname, '../ContentPacks', slot, 'manifest.json')));
  const { schemaVersion } = source;
  assert.equal(invoke(['schema', 'show', '--version', schemaVersion]).version, schemaVersion);
  const scaffold = invoke(['pack', 'create', '--id', slot, '--version', schemaVersion]).manifestText;
  const manifest = Object.assign(JSON.parse(scaffold), source);
  if (slot === crossing) {
    const guide = manifest.npcs[0];
    const scene = invoke(['catalogue', 'search', '--kind', 'scene', '--query', 'synthetic']);
    assert(scene.entries.some(entry => entry.id === guide.scene));
    for (const [kind, id, extra] of [
      ['scene', guide.scene, []], ['npc', guide.presentation.npcTemplateId, []],
      ['interaction', guide.presentation.interactionId, ['--npc', guide.presentation.npcTemplateId]],
      ['monster', manifest.spawns[0].monsterTemplateId, []],
    ]) assert.equal(invoke(['catalogue', 'inspect', '--kind', kind, '--id', id, ...extra]).entry.id, id);
    guide.name = 'CLI Trail Guide';
  }
  const original = path.join(output, slot + '.source.json');
  const imported = path.join(output, slot + '.pack.json');
  fs.writeFileSync(original, JSON.stringify(manifest, null, 2) + '\n');
  const { sha256 } = invoke(['pack', 'import', '--file', original, '--out', imported]);
  invoke(['pack', 'import', '--file', original, '--out', imported], 7, 'EEXIST');
  assert.deepEqual(invoke(['pack', 'inspect', '--file', imported]), { sha256, manifest });
  return { file: imported, sha256 };
}

function stageArgs(base, slot, file) {
  return ['--base', base, '--slot', slot, '--file', file];
}

function author() {
  assert(invoke(['--help']).commands.some(command => command.name === 'revision stage'));
  assert(invoke(['revision', 'stage', '--help']).commands[0].options.some(option => option.name === '--dry-run'));
  invoke(['status'], 3, 'credentials-required', { SCECTL_SESSION: '', SCECTL_PASSWORD: '' });
  invoke(['auth', 'login']);
  assert.equal(fs.statSync(session).mode & 0o777, 0o600);
  expectStatus(0, 0, 0);
  const capabilities = invoke(['capabilities']);
  assert.equal(capabilities.authoringApi, 1);
  assert(capabilities.catalogueKinds.includes('interaction'));
  assert.deepEqual(invoke(['schema', 'list']).versions,
    Array.from({ length: capabilities.maxSchema - capabilities.minSchema + 1 }, (_, i) => capabilities.minSchema + i));
  const packs = new Map(order.map(slot => [slot, buildPack(slot)]));
  const trail = packs.get(crossing);
  const missing = stageArgs(0, 'trail-dialogue', packs.get('trail-dialogue').file);
  assert.match(invoke(['revision', 'stage', ...missing], 4, 'invalid-content').message, /depend|trail-crossing/i);
  expectStatus(0, 0, 0);
  for (const [base, slot] of order.entries()) {
    const { file, sha256 } = packs.get(slot);
    const args = stageArgs(base, slot, file);
    assert.equal(invoke(['validate', 'candidate', ...args]).valid, true);
    assert.equal(invoke(['revision', 'stage', ...args, '--dry-run']).dryRun, true);
    expectStatus(0, 0, base);
    assert.equal(invoke(['revision', 'stage', ...args]).revision, base + 1);
    assert.equal(invoke(['pack', 'export', '--revision', base + 1, '--slot', slot]).sha256, sha256);
  }
  const stale = stageArgs(0, crossing, trail.file);
  invoke(['revision', 'stage', ...stale], 5, 'stale-base');
  assert.equal(invoke(['revision', 'stage', ...stale, '--branch', '--dry-run']).valid, true);
  const occupied = stageArgs(8, crossing, trail.file);
  invoke(['revision', 'stage', ...occupied], 5, 'slot-conflict');
  invoke(['revision', 'stage', ...occupied, '--expect-sha256', '0'.repeat(64)], 5, 'slot-conflict');
  invoke(['revision', 'stage', '--base', 8, '--slot', crossing, '--remove', '--expect-sha256', trail.sha256],
    4, 'invalid-content');
  const saved = invoke(['revision', 'show', '--revision', 8]);
  assert.equal(saved.info.parent, 7);
  assert.deepEqual(saved.packs.find(pack => pack.slot === 'trail-dialogue').dependencies, [{ id: crossing, schemaVersion: 1 }]);
  assert.equal(invoke(['validate', 'revision', '--revision', 8]).valid, true);
  expectStatus(0, 0, 8);
}

function releaseArgs(revision, expected) {
  return ['--revision', revision, '--expect-selected', expected];
}

function select() {
  expectStatus(0, 0, studioRevision);
  const { changes: [changed] } = invoke(['revision', 'diff', '--from', 8, '--to', studioRevision, '--slot', crossing, '--details']);
  assert.equal(changed.change, 'changed');
  assert.equal(JSON.parse(changed.fromManifest).npcs[0].name, 'CLI Trail Guide');
  assert.equal(JSON.parse(changed.toManifest).npcs[0].name, 'Studio Trail Guide');
  const page = invoke(['revision', 'history', '--before', studioRevision]);
  assert.equal(page.revisions[0].id, 8);
  const target = releaseArgs(studioRevision, 0);
  invoke(['release', 'select', ...target], 2, 'usage');
  assert.equal(invoke(['release', 'select', ...target, '--dry-run']).dryRun, true);
  invoke(['release', 'select', ...releaseArgs(studioRevision, 1), '--apply'], 5, 'stale-selection');
  expectStatus(0, 0, studioRevision);
  assert.equal(invoke(['release', 'select', ...target, '--apply']).activation, 'restart');
  expectStatus(0, studioRevision, studioRevision);
  invoke(['auth', 'logout']);
  assert(!fs.existsSync(session));
}

function rollback() {
  invoke(['auth', 'login']);
  expectStatus(studioRevision, studioRevision, studioRevision);
  const current = invoke(['pack', 'export', '--revision', studioRevision, '--slot', crossing]);
  const manifest = JSON.parse(current.manifestText);
  manifest.npcs[0].name = 'Recovered Trail Guide';
  const lost = path.join(output, 'lost-response.json');
  fs.writeFileSync(lost, JSON.stringify(manifest, null, 2) + '\n');
  const fault = path.join(__dirname, 'lost-response.cjs');
  const options = [process.env.NODE_OPTIONS, '--require', JSON.stringify(fault)].filter(Boolean).join(' ');
  const args = ['revision', 'stage', ...stageArgs(studioRevision, crossing, lost), '--expect-sha256', current.sha256];
  const failure = invoke(args, 8, 'mutation-unconfirmed', { NODE_OPTIONS: options });
  const child = studioRevision + 1;
  expectStatus(studioRevision, studioRevision, child);
  assert.equal(invoke(['revision', 'show', '--revision', child]).info.parent, studioRevision);
  assert.equal(invoke(['pack', 'export', '--revision', child, '--slot', crossing]).sha256, failure.sha256);
  invoke(args, 5, 'stale-base');
  const target = releaseArgs(0, studioRevision);
  assert.equal(invoke(['release', 'rollback', ...target, '--dry-run']).dryRun, true);
  expectStatus(studioRevision, studioRevision, child);
  invoke(['release', 'rollback', ...target, '--apply']);
  expectStatus(studioRevision, 0, child);
  invoke(['auth', 'logout']);
}

function restored() {
  invoke(['auth', 'login']);
  expectStatus(0, 0, studioRevision + 1);
  assert.equal(invoke(['revision', 'show', '--revision', studioRevision]).packs.length, order.length);
  invoke(['auth', 'logout']);
}

const phases = { author, select, rollback, restored };
assert(Object.hasOwn(phases, phase), 'Unknown qualification phase');
phases[phase]();
