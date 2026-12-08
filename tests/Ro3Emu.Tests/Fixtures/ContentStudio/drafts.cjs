'use strict';

const assert = require('node:assert/strict');

const waystation = 'waystation';
const crossing = 'trail-crossing';

async function verifyDraftLifecycle(page, { base, revision, driver, screenshot }) {
  const d = driver(page);
  const raw = d.at('json');
  const stage = d.button('Stage new revision');
  const select = d.button('Select for restart');
  const readiness = page.getByRole('region', { name: 'Workspace release readiness' });
  const conflict = page.getByRole('region', { name: 'Draft conflict' });

  async function open(revisionId, slot, options = {}) {
    const query = new URLSearchParams({ revision: revisionId, ...(slot ? { slot } : {}), ...options });
    await page.goto(base + '/admin/content?' + query);
    await d.view('Author').waitFor();
  }

  async function advanced() {
    if (await d.button('Advanced JSON').getAttribute('aria-pressed') !== 'true')
      await d.button('Advanced JSON').click();
    await raw.waitFor({ state: 'visible' });
    return raw.inputValue();
  }

  async function savedRevision(historical = false) {
    const before = new URL(page.url()).searchParams.get('revision');
    await stage.click();
    if (historical) {
      await d.button('Stage as historical branch').click();
      await d.button('Confirm historical branch').click();
    }
    await page.waitForURL(url => url.searchParams.get('revision') !== before);
    await page.getByText('Saved revision', { exact: true }).waitFor();
    return new URL(page.url()).searchParams.get('revision');
  }

  async function validate() {
    await d.view('Validation').click();
    await d.button('Validate revision').click();
    await page.getByText('The full revision passed validation.', { exact: true }).waitFor();
  }

  async function pending(count) {
    await page.getByText('Pending drafts (' + count + ')', { exact: true }).waitFor();
  }

  function withBriefing(source, text) {
    const manifest = JSON.parse(source);
    manifest.quests[0].briefing = text;
    return JSON.stringify(manifest, null, 2) + '\n';
  }

  await open(revision, waystation);
  const original = await advanced();
  const divergent = withBriefing(original, 'Saved independently on a different revision.');
  await raw.fill(divergent);
  const branch = await savedRevision();

  await open(revision, waystation, { category: 'quests', record: 'open-route' });
  await d.at('quests[0].briefing').fill('Pending edits for a second pack.');
  const local = (await advanced()) + '\n';
  await raw.fill(local);
  await d.button('Structured editor').click();
  assert.equal(await advanced(), local);
  await d.view('Revisions').click();
  await d.view('Author').click();
  await page.reload();
  assert.equal(await advanced(), local);

  await page.getByRole('combobox', { name: 'Content pack' }).selectOption(crossing);
  const crossingManifest = JSON.parse(await advanced());
  crossingManifest.npcs[0].name = 'Updated trail guide';
  await raw.fill(JSON.stringify(crossingManifest, null, 2));
  await pending(2);
  await page.getByText('Pending drafts (2)', { exact: true }).click();
  await screenshot(page, '11-two-pending-drafts');
  const first = await savedRevision(true);

  await pending(1);
  await validate();
  await readiness.getByRole('link', { name: waystation, exact: true }).waitFor();
  assert.equal(await select.isDisabled(), true);
  await screenshot(page, '12-saved-valid-release-blocked');

  await open('0', null, { view: 'validate' });
  await d.button('Validate revision').click();
  await page.getByText('The full revision passed validation.', { exact: true }).waitFor();
  assert.equal(await select.isDisabled(), true);
  await readiness.getByText('Based on revision ' + revision + ' · Slot absent here; open its base revision').waitFor();
  await readiness.getByRole('link', { name: waystation, exact: true }).click();
  assert.equal(new URL(page.url()).searchParams.get('revision'), revision);
  assert.equal(await advanced(), local);

  await open(first, waystation);
  await page.reload();
  assert.equal(await advanced(), local);
  const second = await savedRevision();
  await pending(0);
  assert.equal(await advanced(), local);
  await open(second, crossing);
  assert.deepEqual(JSON.parse(await advanced()), crossingManifest);
  await validate();
  assert.equal(await select.isEnabled(), true);
  await open(revision, waystation);
  assert.equal(await advanced(), original);
  console.log('DL-01, DL-02, DL-03, DL-06: two packs, exact JSON round trip, reload, historical recovery, sequential staging and release gate');

  await open(second, waystation);
  const nextLocal = withBriefing(await advanced(), 'A new edit waiting for conflict review.');
  await raw.fill(nextLocal);
  await open(branch, waystation);
  await conflict.waitFor();
  assert.equal(await stage.isDisabled(), true);
  await conflict.getByText('Compare saved manifest', { exact: true }).click();
  assert.equal(await conflict.getByRole('textbox', { name: 'Saved manifest in this revision' }).inputValue(), divergent);
  assert.equal(await advanced(), nextLocal);
  await screenshot(page, '13-conflict-review');
  await d.button('Use this revision as draft base').click();
  await d.button('Cancel').click();
  assert.equal(await stage.isDisabled(), true);
  await page.reload();
  await conflict.waitFor();
  assert.equal(await advanced(), nextLocal);
  await d.button('Use this revision as draft base').click();
  await d.button('Confirm draft base').click();
  await conflict.waitFor({ state: 'hidden' });
  const resolved = await savedRevision(true);
  assert.equal(await advanced(), nextLocal);
  await open(branch, waystation);
  assert.equal(await advanced(), divergent);
  console.log('DL-04: conflicting saved manifest blocks staging; confirm a new base, preserve draft bytes and original revision');

  await open(resolved, null, { new: 1 });
  await d.button('Advanced JSON').click();
  await d.at('slot').fill('Invalid slot');
  const failed = '{ "schemaVersion": 8, "id": "pending" }';
  await raw.fill(failed);
  const refused = page.waitForResponse(response => response.url().endsWith('/api/admin/content/revisions')
    && response.request().method() === 'POST');
  await stage.click();
  assert.equal((await refused).ok(), false);
  await page.getByText(/Use a slot name/).waitFor();
  await pending(1);
  await screenshot(page, '14-failed-stage-keeps-draft');
  await d.view('Revisions').click();
  await page.getByText('Pending drafts (1)', { exact: true }).click();
  await page.getByRole('link', { name: 'Invalid slot', exact: true }).click();
  assert.equal(new URL(page.url()).searchParams.get('draft'), resolved);
  await page.reload();
  assert.equal(await advanced(), failed);
  assert.equal(await d.at('slot').inputValue(), 'Invalid slot');
  await d.button('Discard local draft').click();
  await d.button('Cancel').click();
  assert.equal(await raw.inputValue(), failed);
  await d.button('Discard local draft').click();
  await d.button('Discard draft').click();
  await pending(0);
  await page.reload();
  assert.equal(await d.at('slot').inputValue(), '');
  console.log('DL-05, DL-07: real staging refusal preserves draft identity and text; cancel and deliberate discard survive reload');

  // Simulate two drafts saved by the previously published revision, before the base field was introduced.
  await page.evaluate(({ revision, branch, original, divergent }) => {
    for (const [origin, raw] of [[revision, original], [branch, divergent]]) {
      const key = 'crf-content-studio:' + JSON.stringify(['content-operator', Number(origin), 'waystation']);
      sessionStorage.setItem(key, JSON.stringify({ raw: raw + ' ', slot: 'waystation', mode: 'advanced' }));
    }
  }, { revision, branch, original, divergent });
  await open(second, waystation);
  await page.getByRole('heading', { name: 'Choose a pending draft' }).waitFor();
  await pending(2);
  const legacyDraft = page.getByRole('link', { name: waystation, exact: true })
    .and(page.locator('a[href$="&draft=' + revision + '"]'));
  await legacyDraft.click();
  assert.equal(await advanced(), original + ' ');
  await d.button('Discard local draft').click();
  await d.button('Discard draft').click();
  await pending(1);
  assert.equal(await advanced(), divergent + ' ');
  await d.button('Discard local draft').click();
  await d.button('Discard draft').click();
  await pending(0);
  console.log('DL-02, DL-04, DL-05: legacy drafts for the same slot remain independently discoverable and discardable');
}

module.exports = { verifyDraftLifecycle };
