'use strict';

const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { chromium } = require(process.env.RO3EMU_STUDIO_PLAYWRIGHT || 'playwright');

const [base, phase, output, revision] = process.argv.slice(2);
const packOrder = [
  'trail-dialogue', 'trail-crossing', 'waystation', 'crossing-merchant',
  'crossing-workshop', 'crossing-watch', 'crossing-cellar', 'crossing-keep',
];
const sections = {
  id: 'Pack', dependencies: 'Pack', npcs: 'Placements', spawns: 'Placements',
  quest: 'Quests', quests: 'Quests', dialogues: 'Dialogue', merchants: 'Merchants',
  encounters: 'World events', dungeons: 'Dungeons',
};
const rowNames = {
  dependencies: 'Dependency', npcs: 'NPC', spawns: 'Spawn group', points: 'Point', quests: 'Quest',
  objectives: 'Objective', completedQuests: 'Quest reference', dialogues: 'Dialogue', entries: 'Entry rule',
  when: 'Condition', nodes: 'Node', choices: 'Choice', merchants: 'Merchant', offers: 'Offer',
  cost: 'Cost', encounters: 'Encounter', dungeons: 'Dungeon', entryWhen: 'Condition', waves: 'Wave',
};
const fixture = slot => JSON.parse(fs.readFileSync(path.join(__dirname, '../ContentPacks', slot, 'manifest.json')));

function driver(page) {
  const button = name => page.getByRole('button', { name, exact: true });
  const at = key => page.locator('[id=' + JSON.stringify('studio-' + key) + ']');
  const group = key => page.locator('[data-studio-path=' + JSON.stringify(key) + ']');
  const edit = async (key, value, useFinder = false) => {
    const control = at(key);
    if (useFinder) {
      const field = group(key).filter({ has: control });
      await field.getByRole('button', { name: /^Find / }).click();
      const finder = field.getByRole('searchbox');
      await finder.fill(useFinder === true ? String(value) : useFinder);
      const results = field.locator('.studio-results button');
      const label = new RegExp('(^| · )' + String(value).replace(/[.*+?^${}()|[\]\\]/g, '\\$&') + '$');
      await results.filter({ hasText: label }).click();
      assert.equal(await control.inputValue(), String(value));
    } else if (typeof value === 'boolean') {
      await group(key).getByRole('checkbox').setChecked(value);
    } else if (await control.evaluate(node => node.tagName) === 'SELECT') {
      await control.selectOption(String(value));
    } else {
      await control.fill(String(value));
    }
  };
  async function add(key, item, label) {
    await group(key).locator(':scope > button', { hasText: 'Add ' + label }).click();
    await page.locator('details[open][data-studio-path=' + JSON.stringify(item) + ']').waitFor();
  }
  return { button, at, group, edit, add };
}

async function authorValue(d, key, value, slot) {
  if (Array.isArray(value)) {
    for (const [index, row] of value.entries()) {
      const name = key.split('.').at(-1);
      const current = key + '[' + index + ']';
      await d.add(key, current, rowNames[name]);
      if (name === 'when' || name === 'entryWhen')
        await d.edit(current + '-type', row.questId == null ? 'level' : 'quest');
      if (name === 'objectives') await d.edit(current + '-type', row.type);
      await authorValue(d, current, row, slot);
    }
    return;
  }
  if (value && typeof value === 'object') {
    if (key.endsWith('.prerequisites')) await d.group(key).getByRole('button', { name: 'Add Prerequisites' }).click();
    if (key === 'quest') await d.group(key).getByRole('button', { name: 'Add Quest' }).click();
    if (key.endsWith('.action')) await d.edit(key + '-type', value.type);
    for (const [field, child] of Object.entries(value)) {
      if (field !== 'type') await authorValue(d, key + '.' + field, child, slot);
    }
    return;
  }
  let useFinder = false;
  if (key === 'npcs[0].scene' && slot === 'trail-crossing') useFinder = 'synthetic';
  if (key === 'npcs[0].presentation.npcTemplateId' && slot === 'trail-crossing') useFinder = true;
  if (key === 'dependencies[0].id' && slot !== 'trail-dialogue') useFinder = true;
  if (key === 'quests[0].objectives[0].spawnId' && slot === 'waystation') useFinder = true;
  if (key === 'merchants[0].offers[0].commodityId' && slot === 'crossing-merchant') useFinder = true;
  if (key === 'dungeons[0].waves[1].monsterTemplateId' && slot === 'crossing-keep') useFinder = true;
  if (typeof value === 'boolean') await d.group(key).getByRole('checkbox').setChecked(value);
  else await d.edit(key, value, useFinder);
}

async function release(page, running, selected) {
  const facts = page.locator('dl.facts').first().locator('dd');
  await facts.nth(0).getByRole('link', { name: 'Revision ' + running, exact: true }).waitFor();
  await facts.nth(1).getByRole('link', { name: 'Revision ' + selected, exact: true }).waitFor();
}

async function select(page, running, target) {
  const d = driver(page);
  await d.button('Validate revision').click();
  await page.getByText('The full revision passed validation.', { exact: true }).waitFor();
  await d.button('Select for restart').click();
  await d.button('Confirm selection').click();
  await release(page, running, target);
}

async function signedIn(page) {
  await page.goto(base + '/admin/content');
  await page.getByLabel('Account name', { exact: true }).fill('content-operator');
  await page.getByLabel('Password', { exact: true }).fill('local-password');
  await driver(page).button('Log in').click();
  await page.getByRole('heading', { name: 'SCE Content Studio', exact: true }).waitFor();
}

async function screenshot(page, file, target) {
  if (target) await target.evaluate(node => node.scrollIntoView({ block: 'center' }));
  await page.screenshot({ path: path.join(output, file + '.png'), animations: 'disabled' });
}

async function stage(page, slot) {
  const expected = fixture(slot);
  const d = driver(page);
  await d.at('slot').fill(slot);
  await d.edit('schemaVersion', expected.schemaVersion);
  for (const [field, value] of Object.entries(expected)) {
    if (field === 'schemaVersion') continue;
    await d.button(sections[field]).click();
    await authorValue(d, field, value, slot);
  }
  if (slot === 'trail-dialogue') {
    // Refresh an unstaged authoring draft, then inspect its JSON without editing it.
    await page.reload();
    await page.getByText('Unstaged changes are saved in this browser tab.').waitFor();
    await d.button('Discard local draft').click();
    await d.button('Cancel').click();
    await d.button('Quests').click();
    await page.locator('details[data-studio-path="quests[0]"] > summary').click();
    await screenshot(page, '01-structured-quest', d.at('quests[0].briefing'));
    await d.button('Advanced JSON').click();
    const source = await d.at('json').inputValue();
    assert.deepEqual(JSON.parse(source), expected);
    await d.button('Structured editor').click();
    await d.button('Advanced JSON').click();
    assert.equal(await d.at('json').inputValue(), source);
    await d.button('Structured editor').click();
  }
  await d.button('Stage new revision').click();
  await page.getByRole('heading', { name: 'Edit ' + slot, exact: true }).waitFor();
  const staged = new URL(page.url()).searchParams.get('revision');
  // Read the newly stored immutable version back through the panel. No API mutations occur in this script.
  await d.button('Advanced JSON').click();
  assert.deepEqual(JSON.parse(await d.at('json').inputValue()), expected, slot);
  await d.button('Structured editor').click();
  console.log('Structured manifest matches fixture', slot, 'revision', staged);
  return staged;
}

async function authorCampaign(page) {
  const d = driver(page);
  let staged;
  for (const [index, slot] of packOrder.entries()) {
    if (index) await page.getByRole('link', { name: 'Add a different slot' }).click();
    staged = await stage(page, slot);
    if (index === 0) {
      await d.button('Validate revision').click();
      await page.getByText(/trail-dialogue\/manifest.json.*dependencies\[0\].*trail-crossing/).waitFor();
      assert.equal(await d.button('Select for restart').isDisabled(), true);
      await release(page, '0', '0');
      const correction = page.getByRole('link', { name: 'Edit flagged pack' });
      await screenshot(page, '02-unresolved-dependency', correction);
      await correction.click();
      await d.at('dependencies[0].id').waitFor({ state: 'visible' });
    }
    if (slot === 'waystation') {
      await d.button('Quests').click();
      await page.locator('details[data-studio-path="quests[0]"] > summary').click();
      await page.locator('details[data-studio-path="quests[0].objectives[0]"] > summary').click();
      const picker = d.group('quests[0].objectives[0].spawnId').getByRole('button', { name: 'Find Spawn group' });
      await picker.click();
      await page.getByRole('searchbox', { name: 'Search Spawn group' }).fill('patrol');
      await page.getByRole('button', { name: 'trail-crossing/trail-patrol', exact: true }).waitFor();
      await screenshot(page, '03-authored-reference', picker);
    }
  }
  assert.equal(staged, revision);
  await select(page, '0', revision);
  await screenshot(page, '04-selected-for-restart', page.getByRole('heading', { name: 'Release status' }));
  await page.getByRole('button', { name: 'Dark or light theme' }).click();
  assert.equal(await page.locator('html').getAttribute('data-theme'), 'dark');
  await page.setViewportSize({ width: 390, height: 844 });
  await d.button('Placements').click();
  const placements = d.group('npcs');
  await placements.getByRole('heading', { name: 'NPCs' }).waitFor({ state: 'visible' });
  assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth));
  await screenshot(page, '07-mobile-dark', placements);
}

async function run() {
  const browser = await chromium.launch({ executablePath: process.env.RO3EMU_STUDIO_CHROMIUM });
  const page = await browser.newPage({ viewport: { width: 1440, height: 1060 }, colorScheme: 'light' });
  page.setDefaultTimeout(12000);
  const errors = [];
  page.on('pageerror', error => errors.push(error.message));
  try {
    await signedIn(page);
    if (phase === 'author') await authorCampaign(page);
    else if (phase === 'rollback') {
      await release(page, revision, revision);
      await screenshot(page, '05-running-revision', page.getByRole('heading', { name: 'Release status' }));
      await page.getByLabel('Revision ID').fill('0');
      await driver(page).button('Open revision').click();
      await page.getByText('This revision has no pack slots.', { exact: true }).waitFor();
      await select(page, revision, '0');
    } else if (phase === 'restored') {
      await release(page, '0', '0');
      await page.getByText('This revision has no pack slots.', { exact: true }).waitFor();
      await screenshot(page, '06-rolled-back', page.getByRole('heading', { name: 'Release status' }));
    } else throw new Error('Unknown browser phase ' + phase);
    assert.deepEqual(errors, []);
    console.log('Content Studio browser phase passed:', phase);
  } catch (error) {
    console.error(await page.locator('body').innerText());
    throw error;
  } finally {
    await browser.close();
  }
}

run().catch(error => { console.error(error); process.exitCode = 1; });
