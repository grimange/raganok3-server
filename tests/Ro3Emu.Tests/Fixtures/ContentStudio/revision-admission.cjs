'use strict';

const assert = require('node:assert/strict');
const { execFile } = require('node:child_process');
const { existsSync, writeFileSync } = require('node:fs');
const path = require('node:path');

const stagePath = '/api/admin/content/revisions';
const crossing = 'trail-crossing';

async function verifyRevisionAdmission(page, { base, output, driver, screenshot, fixture }) {
  const env = { ...process.env, SCECTL_URL: base, SCECTL_SESSION: path.join(output, 'admission-session.json'),
    SCECTL_ACCOUNT: 'content-operator', SCECTL_PASSWORD: 'local-password' };
  const d = driver(page);
  const raw = d.at('json');
  const other = await page.context().newPage();
  other.setDefaultTimeout(12000);
  const conflict = page.getByRole('region', { name: 'Draft conflict' });
  const openLatest = page.getByRole('link', { name: 'Open latest revision', exact: true });
  const expectedPost = response => new URL(response.url()).pathname === stagePath && response.request().method() === 'POST';
  const sampleNpc = fixture(crossing).npcs[0];
  const actor = (id, name, face = sampleNpc.position.face) =>
    JSON.stringify({ schemaVersion: 1, id, spawns: [],
      npcs: [{ ...sampleNpc, name, position: { ...sampleNpc.position, face } }] }, null, 2) + '\n';

  function cli(args) {
    return new Promise((resolve, reject) => {
      execFile(process.env.RO3EMU_SCECTL, args.map(String), { env, timeout: 35000 }, (error, stdout, stderr) => {
        if (error && typeof error.code !== 'number') { reject(error); return; }
        try {
          assert.equal(stderr, '');
          assert.equal(stdout.trim().split('\n').length, 1);
          const reply = JSON.parse(stdout);
          const exit = error ? error.code : 0;
          assert.equal(reply.ok, exit === 0);
          console.log(JSON.stringify({ args, exit, ...reply }));
          resolve({ exit, ...reply });
        } catch (failure) { reject(failure); }
      });
    });
  }

  async function cliOk(args) {
    const reply = await cli(args);
    assert.equal(reply.exit, 0);
    return reply.result;
  }

  function cliStage(revision, slot, manifest, options = []) {
    const file = path.join(output, slot + '-r' + revision + '.json');
    writeFileSync(file, manifest);
    return cli(['revision', 'stage', '--base', revision, '--slot', slot, '--file', file, ...options]);
  }

  async function open(target, revision, slot = null) {
    await target.goto(base + '/admin/content?' + new URLSearchParams({ revision, ...(slot ? { slot } : { new: 1 }) }));
    const controls = driver(target);
    const advanced = controls.button('Advanced JSON');
    await advanced.waitFor();
    if (await advanced.getAttribute('aria-pressed') !== 'true') await advanced.click();
    await controls.at('json').waitFor();
  }

  async function newPack(target, revision, slot, manifest = actor(slot, slot)) {
    await open(target, revision);
    const controls = driver(target);
    await controls.at('slot').fill(slot);
    await controls.at('json').fill(manifest);
  }

  async function submit(target, button = 'Stage new revision') {
    const pending = target.waitForResponse(expectedPost);
    await driver(target).button(button).click();
    const response = await pending;
    const body = await response.json();
    console.log(JSON.stringify({ studio: response.request().postDataJSON().slot, status: response.status(), ...body }));
    return { status: response.status(), ...body };
  }

  async function saved(revision) {
    await page.waitForURL(url => url.searchParams.get('revision') === String(revision));
    await page.getByText('Saved revision', { exact: true }).waitFor();
  }

  const latest = async () => (await cliOk(['status'])).latest;
  const stored = (revision, slot) => cliOk(['pack', 'export', '--revision', revision, '--slot', slot]);
  const show = revision => cliOk(['revision', 'show', '--revision', revision]);
  const staleCli = reply => {
    assert.equal(reply.exit, 5);
    assert.equal(reply.diagnostics[0].code, 'stale-base');
  };
  const staleStudio = (reply, head) => {
    assert.equal(reply.status, 409);
    assert.equal(reply.code, 'stale-base');
    assert.equal(reply.latest, head);
  };

  try {
    await cliOk(['auth', 'login']);
    const initial = actor(crossing, 'Original guide', 90);
    const remote = actor(crossing, 'Original guide', 180);
    const local = actor(crossing, 'Studio guide', 90);
    assert.equal((await cliStage(0, crossing, initial)).result.revision, 1);
    await open(page, 1, crossing);
    await raw.fill(local);
    const before = await stored(1, crossing);
    const cliWin = await cliStage(1, crossing, remote, ['--expect-sha256', before.sha256]);
    assert.equal(cliWin.result.revision, 2);
    staleStudio(await submit(page), 2);
    assert.equal(await raw.inputValue(), local);
    assert.equal(await latest(), 2);
    await screenshot(page, '01-stale-studio-preserves-draft');

    await openLatest.click();
    await conflict.waitFor();
    assert.equal(await raw.inputValue(), local);
    assert.equal(await d.button('Stage new revision').isDisabled(), true);
    await conflict.getByText('Compare saved manifest').click();
    assert.equal(await conflict.getByRole('textbox', { name: 'Saved manifest in this revision' }).inputValue(), remote);
    await screenshot(page, '02-same-slot-reconciliation');
    await d.button('Use this revision as draft base').click();
    await d.button('Cancel').click();
    assert.equal(await d.button('Stage new revision').isDisabled(), true);
    const merged = actor(crossing, 'Studio guide', 180);
    await raw.fill(merged);
    await d.button('Use this revision as draft base').click();
    await d.button('Confirm draft base').click();
    assert.equal((await submit(page)).revision, 3);
    await saved(3);
    assert.equal((await stored(3, crossing)).manifestText, merged);
    assert.equal((await stored(1, crossing)).manifestText, initial);
    staleCli(await cliStage(2, 'prepared-cli', actor('prepared-cli', 'Prepared before Studio saved')));
    assert.equal(await latest(), 3);

    const afterDifferentSlot = actor(crossing, 'Studio guide with the other slot preserved', 180);
    await open(page, 3, crossing);
    await raw.fill(afterDifferentSlot);
    assert.equal((await cliStage(3, 'remote-addition', actor('remote-addition', 'Another slot'))).result.revision, 4);
    staleStudio(await submit(page), 4);
    await openLatest.click();
    await raw.waitFor();
    assert.equal(await conflict.isVisible(), false);
    assert.equal(await raw.inputValue(), afterDifferentSlot);
    assert.equal((await submit(page)).revision, 5);
    await saved(5);
    assert.deepEqual((await show(5)).packs.map(pack => pack.slot), ['remote-addition', crossing]);
    assert.equal((await stored(5, crossing)).manifestText, afterDifferentSlot);

    await newPack(page, 5, 'first-tab');
    await newPack(other, 5, 'second-tab');
    const studioRace = await Promise.all([submit(page), submit(other)]);
    const lostTab = studioRace[0].status === 409 ? page : other;
    staleStudio(studioRace.find(reply => reply.status === 409), 6);
    assert.equal(studioRace.find(reply => reply.status === 200).revision, 6);
    await lostTab.getByText('Pending drafts (1)', { exact: true }).waitFor();
    await driver(lostTab).button('Discard local draft').click();
    await driver(lostTab).button('Discard draft').click();
    await lostTab.getByText('Pending drafts (0)', { exact: true }).waitFor();
    assert.equal((await show(6)).info.parent, 5);

    const cliRace = await Promise.all([
      cliStage(6, 'cli-one', actor('cli-one', 'First CLI')),
      cliStage(6, 'cli-two', actor('cli-two', 'Second CLI')),
    ]);
    staleCli(cliRace.find(reply => reply.exit === 5));
    assert.equal(cliRace.find(reply => reply.exit === 0).result.revision, 7);
    assert.equal((await show(7)).info.parent, 6);

    await newPack(other, 7, 'studio-race');
    const [studio, command] = await Promise.all([submit(other), cliStage(7, 'cli-race', actor('cli-race', 'CLI racer'))]);
    if (studio.status === 200) {
      assert.equal(studio.revision, 8);
      staleCli(command);
    } else {
      staleStudio(studio, 8);
      assert.equal(command.result.revision, 8);
    }
    assert.equal((await show(8)).info.parent, 7);

    await verifyRecoveryAndBranch({ page, d, raw, conflict, open, submit, openLatest, screenshot, actor, stored,
      cli, cliStage, cliOk, latest, show, saved, staleStudio, expectedPost });
  } finally {
    if (existsSync(env.SCECTL_SESSION)) await cliOk(['auth', 'logout']);
    await other.close();
  }
}

async function verifyRecoveryAndBranch({ page, d, raw, conflict, open, submit, openLatest, screenshot, actor, stored,
  cli, cliStage, cliOk, latest, show, saved, staleStudio, expectedPost }) {
  const edit = actor(crossing, 'Lost confirmation guide', 270);
  await open(page, 8, crossing);
  await raw.fill(edit);
  const post = '**' + stagePath;
  let committed;
  await page.route(post, async route => {
    const response = await route.fetch({ maxRetries: 0 });
    committed = { status: response.status(), ...await response.json() };
    await route.abort();
  }, { times: 1 });
  await d.button('Stage new revision').click();
  await page.getByRole('alert').filter({ hasText: 'Staging was not confirmed' }).waitFor();
  assert.deepEqual(committed, { status: 200, revision: 9 });
  await page.reload();
  assert.equal(await raw.inputValue(), edit);
  staleStudio(await submit(page), 9);
  assert.equal((await stored(9, crossing)).manifestText, edit);
  await openLatest.click();
  await conflict.waitFor();
  assert.equal(await raw.inputValue(), edit);
  await d.button('Discard local draft').click();
  await d.button('Discard draft').click();
  await page.getByText('Pending drafts (0)', { exact: true }).waitFor();
  assert.equal(await latest(), 9);
  console.log('Studio recovered the confirmed revision after a dropped response without saving it twice.');

  await open(page, 9, crossing);
  await d.button('Structured editor').click();
  await d.category('Pack settings').click();
  const remove = d.button('Remove this pack in a new revision');
  await remove.waitFor();
  const removal = (await stored(9, crossing)).sha256;
  assert.equal((await cliOk(['revision', 'stage', '--base', 9, '--slot', crossing, '--remove',
    '--expect-sha256', removal])).revision, 10);
  await remove.click();
  staleStudio(await submit(page, 'Stage slot removal'), 10);

  await open(page, 9, crossing);
  const recovered = actor(crossing, 'Restored after remote removal', 270);
  await raw.fill(recovered);
  staleStudio(await submit(page), 10);
  await openLatest.click();
  await conflict.waitFor();
  await conflict.getByText('Compare saved manifest').click();
  await conflict.getByText(/has no saved manifest/).waitFor();
  assert.equal(await raw.inputValue(), recovered);
  assert.equal(await d.button('Stage new revision').isDisabled(), true);
  await d.button('Use this revision as draft base').click();
  await d.button('Confirm draft base').click();
  assert.equal((await submit(page)).revision, 11);
  await saved(11);
  assert.equal((await stored(11, crossing)).manifestText, recovered);

  await open(page, 1, crossing);
  const incomplete = '{ "schemaVersion": 1, "id": "trail-crossing", "npcs": [], "spawns": [] }\n';
  const digest = (await stored(1, crossing)).sha256;
  const invalid = await cliStage(1, crossing, incomplete, ['--expect-sha256', digest, '--branch']);
  assert.equal(invalid.exit, 4);
  assert.equal(invalid.diagnostics[0].code, 'invalid-content');
  await raw.fill(incomplete);
  staleStudio(await submit(page), 11);
  await d.button('Stage as historical branch').click();
  await d.button('Cancel').click();
  assert.equal(await latest(), 11);
  assert.equal(await raw.inputValue(), incomplete);
  await d.button('Stage as historical branch').click();
  await screenshot(page, '03-intentional-historical-branch');
  assert.equal((await submit(page, 'Confirm historical branch')).revision, 12);
  await saved(12);
  assert.equal((await show(12)).info.parent, 1);
  assert.deepEqual((await show(12)).packs.map(pack => pack.slot), [crossing]);
  assert.equal((await stored(12, crossing)).manifestText, incomplete);
  assert.equal((await cli(['validate', 'revision', '--revision', 12])).exit, 4);
  assert.equal((await stored(11, crossing)).manifestText, recovered);
  assert.deepEqual(await cliOk(['status']), { latest: 12, selected: 0, running: 0, restartPending: false });
}

module.exports = { verifyRevisionAdmission };
