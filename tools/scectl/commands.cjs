'use strict';

const { unlink } = require('node:fs/promises');
const { studioSchema, studioSchemaRange } = require('../../src/Ro3Emu.Panel/www/pages/content-studio-schema.js');
const { PanelClient, defaultUrl, connect, sessionCookie, unknownMutation } = require('./client.cjs');
const { readManifest, writeExclusive, inspectManifest, sha256 } = require('./files.cjs');
const { CliError, exits, usage } = require('./errors.cjs');

const manifestPath = (revision, slot) => `/revisions/${revision}/packs/${slot}`;
const reference = 'docs/systems/crf-content-packs.md';

async function login(opts) {
  const path = opts.session ?? process.env.SCECTL_SESSION;
  if (!path) throw usage('Provide --session FILE or SCECTL_SESSION to save a private panel session.');
  const client = new PanelClient(opts.url ?? process.env.SCECTL_URL ?? defaultUrl);
  try {
    const state = await client.login();
    client.admin(state);
    const cookie = client.cookies.get(sessionCookie);
    if (!cookie) throw new CliError(exits.authentication, 'missing-session', 'The panel did not issue a session.');
    await writeExclusive(path, JSON.stringify({ url: client.url, cookie }) + '\n');
    return { account: state.account, role: state.role, url: client.url, session: path };
  } catch (error) {
    if (client.cookies.has(sessionCookie)) await client.logout().catch(() => {});
    throw error;
  }
}

async function logout(opts) {
  const { client, path } = await connect(opts);
  if (!path) throw usage('Provide the session file to revoke.');
  if ((await client.session()).account) await client.logout();
  await unlink(path);
  return { revoked: true };
}

function schemaInfo() {
  return { versions: Array.from({ length: studioSchemaRange.max - studioSchemaRange.min + 1 },
    (_, i) => studioSchemaRange.min + i), reference };
}

function schemaShow(opts) {
  const groups = studioSchema(opts.version);
  const selected = opts.section === undefined ? groups : groups.filter(group => group.label.toLowerCase() === opts.section.toLowerCase());
  if (selected.length === 0) throw usage(`Choose a section from: ${groups.map(group => group.label).join(', ')}.`);
  return { version: opts.version, sections: selected, reference, validation: 'Use validate candidate for authoritative checks.' };
}

async function emitManifest(text, opts) {
  if (!opts.out) return { manifestText: text, sha256: sha256(text) };
  await writeExclusive(opts.out, text);
  return { file: opts.out, sha256: sha256(text) };
}

async function createPack(opts) {
  const manifest = { schemaVersion: opts.version, id: opts.id };
  for (const field of studioSchema(opts.version).flatMap(group => group.fields))
    if (field.kind === 'list') manifest[field.key] = [];
  return { ...await emitManifest(JSON.stringify(manifest, null, 2) + '\n', opts), scaffold: true };
}

async function importPack(opts) {
  const text = await readManifest(opts.file);
  inspectManifest(text);
  return emitManifest(text, opts);
}

async function exportPack(opts, client) {
  const stored = await client.content(manifestPath(opts.revision, opts.slot));
  return { revision: opts.revision, slot: opts.slot, ...await emitManifest(stored.manifest, opts) };
}

async function inspectPack(opts) {
  return inspectManifest(await readManifest(opts.file));
}

async function asset(opts, client, exact) {
  const query = new URLSearchParams({ kind: opts.kind, q: exact ? opts.id : (opts.query ?? '') });
  if (opts.npc !== undefined) {
    if (opts.kind !== 'interaction') throw usage('--npc is only valid for the interaction catalogue.');
    query.set('npc', opts.npc);
  }
  const entries = await client.content('/catalogue?' + query);
  if (!exact) return { kind: opts.kind, entries };
  if (!entries.length) throw new CliError(exits.notFound, 'asset-not-found', 'No compatible catalogue entry matched this ID.');
  return { kind: opts.kind, entry: entries[0] };
}

async function history(opts, client) {
  const revisions = await client.content(opts.before === undefined ? '/history' : `/history?before=${opts.before}`);
  return { revisions, nextBefore: revisions.at(-1)?.id ?? null };
}

async function slotDiff(client, slot, before, after, details) {
  const [left, right] = await Promise.all([before, after].map(revision => revision === undefined ? null
    : client.content(manifestPath(revision, slot)).then(value => value.manifest)));
  const fromSha256 = left === null ? null : sha256(left);
  const toSha256 = right === null ? null : sha256(right);
  const change = left === right ? 'unchanged' : left === null ? 'added' : right === null ? 'removed' : 'changed';
  return { slot, change, fromSha256, toSha256, ...(details && { fromManifest: left, toManifest: right }) };
}

async function diff(opts, client) {
  if (opts.details && !opts.slot) throw usage('--details requires --slot.');
  const [before, after] = await Promise.all([opts.from, opts.to].map(id => client.content(`/revisions/${id}`)));
  const beforeSlots = new Set(before.packs.map(pack => pack.slot));
  const afterSlots = new Set(after.packs.map(pack => pack.slot));
  const slots = opts.slot ? [opts.slot] : [...new Set([...beforeSlots, ...afterSlots])].sort();
  const changes = [];
  for (const slot of slots) {
    if (!beforeSlots.has(slot) && !afterSlots.has(slot))
      throw new CliError(exits.notFound, 'slot-not-found', 'The slot is absent from both revisions.');
    const result = await slotDiff(client, slot, beforeSlots.has(slot) ? opts.from : undefined,
      afterSlots.has(slot) ? opts.to : undefined, opts.details);
    if (opts.slot || result.change !== 'unchanged') changes.push(result);
  }
  return { from: opts.from, to: opts.to, changes };
}

function requireValid(result, details) {
  if (result.valid) return;
  const exit = result.code === 'not-found' ? exits.notFound
    : ['slot-conflict', 'stale-base'].includes(result.code) ? exits.conflict : exits.validation;
  throw new CliError(exit, result.code ?? 'invalid-content', result.error, details);
}

async function change(opts, client, stage) {
  if (Boolean(opts.remove) === Boolean(opts.file)) throw usage('Use either --file FILE or --remove.');
  if (opts.remove && !opts['expect-sha256']) throw usage('--remove requires --expect-sha256.');
  const manifest = opts.remove ? null : await readManifest(opts.file);
  const body = { parent: opts.base, slot: opts.slot, manifest, remove: Boolean(opts.remove),
    expectedDigest: opts['expect-sha256'], allowBranch: Boolean(opts.branch) };
  const details = { base: opts.base, slot: opts.slot, sha256: manifest === null ? null : sha256(manifest) };
  const dryRun = !stage || Boolean(opts['dry-run']);
  const result = await client.content(dryRun ? '/preview' : '/stage', body, dryRun ? undefined : details);
  if (!dryRun && result?.valid !== false
    && (result?.valid !== true || !Number.isSafeInteger(result.revision) || result.revision <= opts.base))
    throw unknownMutation(details);
  requireValid(result, details);
  return { ...details, ...result, dryRun };
}

async function validateRevision(opts, client) {
  const details = { revision: opts.revision };
  await client.content(`/revisions/${opts.revision}`);
  const result = await client.content(`/revisions/${opts.revision}/validate`);
  requireValid(result, details);
  return { ...details, ...result };
}

async function release(opts, client, rollback) {
  if (Boolean(opts.apply) === Boolean(opts['dry-run'])) throw usage('Use one of --dry-run or --apply.');
  if (rollback && opts.revision >= opts['expect-selected']) throw usage('Rollback requires a target older than the expected selection.');
  const before = await client.content();
  const details = { revision: opts.revision, expected: opts['expect-selected'] };
  if (before.selected !== details.expected)
    throw new CliError(exits.conflict, 'stale-selection', 'The selected revision changed. Inspect status before retrying.',
      { selected: before.selected, ...details });
  await validateRevision(opts, client);
  if (opts['dry-run']) return { ...details, running: before.running, selected: before.selected, dryRun: true };
  const result = await client.content('/selection', details, details);
  if (result?.selected !== opts.revision) throw unknownMutation(details);
  return { running: before.running, selected: result.selected, activation: 'restart', dryRun: false };
}

const candidate = ['base!', 'slot!', 'file', 'remove?', 'expect-sha256', 'branch?'];
const selection = ['revision!', 'expect-selected!', 'dry-run?', 'apply?'];

const commands = {
  'auth login': ['Create an owner-only session file. Reads credentials and optional OTP from the environment.', [], login],
  'auth logout': ['Revoke the panel session and remove its local file.', [], logout],
  'status': ['Report running, selected and latest revision and whether a restart is pending.', [], async (_, client) => {
    const { running, selected, revisions } = await client.content();
    return { running, selected, latest: revisions[0]?.id, restartPending: running !== selected };
  }, true],
  'capabilities': ['Discover managed authoring API version, schema range, limits and catalogue kinds.', [], (_, client) => client.content('/capabilities'), true],
  'schema list': ['List local schema versions and the format reference.', [], schemaInfo],
  'schema show': ['Show shared Content Studio field and variant metadata for one schema.', ['version!', 'section'], schemaShow],
  'catalogue search': ['Search compatible assets by name fragment or exact ID.', ['kind!', 'query', 'npc'], (opts, client) => asset(opts, client, false), true],
  'catalogue inspect': ['Inspect a compatible asset by exact ID.', ['kind!', 'id!', 'npc'], (opts, client) => asset(opts, client, true), true],
  'pack create': ['Construct a local manifest scaffold. Populate entries before validation.', ['id!', 'version!', 'out'], createPack],
  'pack inspect': ['Read the local JSON manifest and compute its exact UTF-8 digest.', ['file!'], inspectPack],
  'pack import': ['Copy a local JSON object into a new file without reformatting or overwriting.', ['file!', 'out!'], importPack],
  'pack export': ['Read an immutable revision manifest with its digest and optionally write a new local file.', ['revision!', 'slot!', 'out'], exportPack, true],
  'validate candidate': ['Validate the exact candidate and dependencies against the base, without a write.', candidate, (opts, client) => change(opts, client, false), true],
  'validate revision': ['Validate a saved revision against current compatibility data and stored quest shapes.', ['revision!'], validateRevision, true],
  'revision history': ['List saved revisions newest first. Use nextBefore to page backward.', ['before'], history, true],
  'revision show': ['Inspect a revision, its parent and its pack dependencies.', ['revision!'], (opts, client) => client.content(`/revisions/${opts.revision}`), true],
  'revision diff': ['Compare exact slot bytes. Use --slot --details to include both manifest texts.', ['from!', 'to!', 'slot', 'details?'], diff, true],
  'revision stage': ['Validate then save an immutable child of the explicit base. Supports preview with --dry-run.', [...candidate, 'dry-run?'], (opts, client) => change(opts, client, true), true],
  'release select': ['Validate and schedule a saved revision for restart. Requires --dry-run or --apply.', selection, (opts, client) => release(opts, client, false), true],
  'release rollback': ['Validate and schedule an older revision on the same database. Requires --dry-run or --apply.', selection, (opts, client) => release(opts, client, true), true],
};

module.exports = { commands, schemaRange: studioSchemaRange };
