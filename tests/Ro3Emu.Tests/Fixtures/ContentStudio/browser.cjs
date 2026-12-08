'use strict';

const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { verifyDraftLifecycle } = require('./drafts.cjs');
const { verifyRevisionAdmission } = require('./revision-admission.cjs');
const { chromium } = require(process.env.RO3EMU_STUDIO_PLAYWRIGHT || 'playwright');

const [base, phase, output, revision] = process.argv.slice(2);
const packOrder = [
  'trail-dialogue', 'trail-crossing', 'waystation', 'crossing-merchant',
  'crossing-workshop', 'crossing-watch', 'crossing-cellar', 'crossing-keep',
];
const sections = {
  id: 'Pack settings', dependencies: 'Pack settings', npcs: 'NPCs', spawns: 'Monster placements',
  quest: 'Quests', quests: 'Quests', dialogues: 'Dialogue', merchants: 'Merchants',
  encounters: 'World events', dungeons: 'Dungeons',
};
const recordSections = {
  npcs: { scene: 'Placement', position: 'Placement', presentation: 'Client interactions' },
  spawns: { points: 'Spawn points' },
  quests: { objectives: 'Objectives', objective: 'Objectives', prerequisites: 'Requirements', repeatable: 'Requirements',
    reward: 'Reward & interactions', presentation: 'Reward & interactions' },
  dialogues: { entries: 'Entry rules', nodes: 'Nodes & choices' },
  merchants: { offers: 'Offers' },
  encounters: { monsterTemplateId: 'Monsters', population: 'Monsters', points: 'Monsters',
    killsPerReward: 'Rewards', reward: 'Rewards' },
  dungeons: { waves: 'Waves', completion: 'Clear & return', return: 'Clear & return', reward: 'Clear & return' },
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
  const category = name => page.getByRole('navigation', { name: 'Content categories' }).getByRole('button', { name, exact: true });
  const view = name => page.getByRole('navigation', { name: 'Studio workspace' }).getByRole('link', { name, exact: true });
  const editor = page.getByRole('region', { name: 'Focused editor' });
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
  return { button, category, view, editor, at, group, edit, add };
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
  await page.getByRole('heading', { name: 'Release status', exact: true }).waitFor();
  const facts = page.locator('dl.facts').first().locator('dd');
  assert.equal(await facts.nth(0).textContent(), 'Revision ' + running);
  assert.equal(await facts.nth(1).textContent(), 'Revision ' + selected);
}

async function select(page, running, target) {
  const d = driver(page);
  await d.view('Validation').click();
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
  if (target) await target.scrollIntoViewIfNeeded();
  await page.waitForFunction(() => {
    const toast = document.querySelector('.toast');
    return !toast || Number(getComputedStyle(toast).opacity) < 0.05;
  });
  await page.evaluate(() => document.fonts.ready);
  await page.screenshot({ path: path.join(output, file + '.png'), animations: 'disabled' });
}

async function authorRecords(d, field, value, slot) {
  const category = field === 'quest' ? 'quests' : field;
  const records = Array.isArray(value) ? value : [value];
  for (const [index, record] of records.entries()) {
    await d.button('Add ' + rowNames[category]).click();
    const initial = d.editor.getByRole('group', { name: 'Record sections' }).getByRole('button').first();
    const root = field === 'quest' ? field : field + '[' + index + ']';
    let active = await initial.textContent();
    const defaultSection = active;
    for (const [key, child] of Object.entries(record)) {
      const next = recordSections[category][key] ?? defaultSection;
      if (next !== active) await d.button(next).click();
      active = next;
      await authorValue(d, root + '.' + key, child, slot);
    }
  }
}

async function stage(page, slot) {
  const expected = fixture(slot);
  const d = driver(page);
  await d.at('slot').fill(slot);
  await d.edit('schemaVersion', expected.schemaVersion);
  for (const [field, value] of Object.entries(expected)) {
    if (field === 'schemaVersion') continue;
    await d.category(sections[field]).click();
    if (sections[field] === 'Pack settings') await authorValue(d, field, value, slot);
    else await authorRecords(d, field, value, slot);
  }
  if (slot === 'trail-dialogue') {
    // Refresh an unstaged authoring draft, then inspect its JSON without editing it.
    await page.reload();
    await page.getByText('Draft saved in this tab').waitFor();
    await d.button('Discard local draft').click();
    await d.button('Cancel').click();
    await d.category('Quests').click();
    await d.view('Validation').click();
    await page.getByText(/1 unstaged pack draft in this workspace/).waitFor();
    await d.view('Author').click();
    await screenshot(page, '01-quest-workspace', d.at('quests[0].briefing'));
    await d.button('Advanced JSON').click();
    const source = await d.at('json').inputValue();
    assert.deepEqual(JSON.parse(source), expected);
    await d.button('Structured editor').click();
    await d.button('Advanced JSON').click();
    assert.equal(await d.at('json').inputValue(), source);
    await d.button('Structured editor').click();
  }
  const previous = new URL(page.url()).searchParams.get('revision');
  await d.button('Stage new revision').click();
  await page.waitForURL(url => url.searchParams.get('revision') !== previous && url.searchParams.get('slot') === slot);
  await page.getByText('Saved revision', { exact: true }).waitFor();
  const staged = new URL(page.url()).searchParams.get('revision');
  // Read the newly stored immutable version back through the panel. No API mutations occur in this script.
  await d.button('Advanced JSON').click();
  assert.deepEqual(JSON.parse(await d.at('json').inputValue()), expected, slot);
  await d.button('Structured editor').click();
  console.log('Structured manifest matches fixture', slot, 'revision', staged);
  return staged;
}

async function browseWorkshop(page) {
  const d = driver(page);
  await d.category('Workshop').click();
  const browser = page.getByRole('region', { name: 'Content browser' });
  await browser.getByRole('combobox', { name: 'Filter workshop' }).selectOption('recipes');
  await browser.getByRole('button', { name: /Make two field supplies/ }).click();
  await d.editor.getByRole('heading', { name: 'Craft recipe', exact: true }).waitFor();
  await screenshot(page, '04-workshop');
  await d.button('Open in dialogue').click();
  await d.at('dialogues[0].nodes[1].choices[1].text').waitFor({ state: 'visible' });
  await screenshot(page, '03-dialogue', d.at('dialogues[0].nodes[1].text'));
  await d.category('Workshop').click();
  await d.button('Add workshop action').click();
  await d.at('workshop-node').selectOption('1');
  await d.at('workshop-action').selectOption('trainSkill');
  await d.button('Add to node').click();
  await d.editor.getByRole('heading', { name: 'Train skill', exact: true }).waitFor();
  await d.button('Discard local draft').click();
  await d.button('Discard draft').click();
  assert.equal(await browser.getByRole('button', { name: /^(Learn the field skill|Make two field supplies)/ }).count(), 2);
}

async function browseQuest(page) {
  const d = driver(page);
  await d.category('Quests').click();
  await page.getByRole('searchbox', { name: 'Search quests' }).fill('by the marsh');
  await page.getByText('No matching records', { exact: true }).waitFor();
  await page.getByRole('searchbox', { name: 'Search quests' }).fill('open-route');
  await page.getByRole('combobox', { name: 'Filter quests' }).selectOption('repeatable');
  await page.getByRole('region', { name: 'Content browser' }).getByRole('button', { name: /open-route/ }).click();
  await d.button('Objectives').click();
  await page.locator('details[data-studio-path="quests[0].objectives[0]"] > summary').click();
  const picker = d.group('quests[0].objectives[0].spawnId').getByRole('button', { name: 'Find Spawn group' });
  await picker.click();
  await page.getByRole('searchbox', { name: 'Search Spawn group' }).fill('patrol');
  await page.getByRole('button', { name: 'trail-crossing/trail-patrol', exact: true }).waitFor();
  await screenshot(page, '02-authored-reference', picker);
}

async function compactWorkspace(page) {
  const d = driver(page);
  await d.view('Author').click();
  await page.setViewportSize({ width: 390, height: 844 });
  await page.getByRole('combobox', { name: 'Content category' }).selectOption('dungeons');
  await page.getByRole('region', { name: 'Content browser' }).getByRole('button', { name: /^keep / }).click();
  await d.editor.getByRole('heading', { name: 'keep', exact: true }).waitFor();
  async function checkWidth() {
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth));
  }
  await checkWidth();
  await screenshot(page, '07-mobile-light');
  await page.getByRole('button', { name: 'Dark or light theme' }).click();
  assert.equal(await page.locator('html').getAttribute('data-theme'), 'dark');
  await d.button('Waves').click();
  await checkWidth();
  await screenshot(page, '08-mobile-dark');
}

async function authorCampaign(page) {
  const d = driver(page);
  let staged;
  for (const [index, slot] of packOrder.entries()) {
    if (index) await page.getByRole('link', { name: 'Add a pack' }).click();
    staged = await stage(page, slot);
    if (index === 0) {
      await d.view('Validation').click();
      await d.button('Validate revision').click();
      await page.getByText('Fix an issue in trail-dialogue', { exact: true }).waitFor();
      assert.equal(await d.button('Select for restart').isDisabled(), true);
      await page.getByText('Running Revision 0', { exact: true }).waitFor();
      const correction = page.getByRole('link', { name: 'Edit flagged pack' });
      await screenshot(page, '05-validation', correction);
      await correction.click();
      await d.at('dependencies[0].id').and(page.locator(':focus')).waitFor({ state: 'visible' });
    }
    if (slot === 'waystation') await browseQuest(page);
    if (slot === 'crossing-workshop') await browseWorkshop(page);
  }
  assert.equal(staged, revision);
  await select(page, '0', revision);
  await screenshot(page, '06-revisions');
  await compactWorkspace(page);
}

async function editCliRevision(page) {
  const d = driver(page);
  await page.goto(base + '/admin/content?' + new URLSearchParams({ revision, slot: 'trail-crossing' }));
  await d.button('Advanced JSON').click();
  const raw = d.at('json');
  const manifest = JSON.parse(await raw.inputValue());
  assert.equal(manifest.npcs[0].name, 'CLI Trail Guide');
  await screenshot(page, 'cli-to-studio', raw);
  manifest.npcs[0].name = 'Studio Trail Guide';
  await raw.fill(JSON.stringify(manifest, null, 2) + '\n');
  await d.button('Stage new revision').click();
  await page.waitForURL(url => url.searchParams.get('revision') === '9');
  await page.getByText('Saved revision', { exact: true }).waitFor();
  await screenshot(page, 'studio-to-cli');
}

async function run() {
  const browser = await chromium.launch({ executablePath: process.env.RO3EMU_STUDIO_CHROMIUM });
  const context = await browser.newContext({ viewport: { width: 1440, height: 960 }, colorScheme: 'light' });
  const page = await context.newPage();
  page.setDefaultTimeout(12000);
  const errors = [];
  page.on('pageerror', error => errors.push(error.message));
  try {
    await signedIn(page);
    if (phase === 'author') await authorCampaign(page);
    else if (phase === 'drafts') await verifyDraftLifecycle(page, { base, revision, driver, screenshot });
    else if (phase === 'cli-edit') await editCliRevision(page);
    else if (phase === 'admission') await verifyRevisionAdmission(page, { base, output, driver, screenshot, fixture });
    else if (phase === 'rollback') {
      await driver(page).view('Players').click();
      await page.getByLabel('Character', { exact: true }).fill('StudioAuthor');
      await driver(page).button('Inspect saved state').click();
      await page.getByRole('heading', { name: /^StudioAuthor · / }).waitFor();
      await driver(page).view('Revisions').click();
      await release(page, revision, revision);
      await screenshot(page, '09-running-revision');
      await page.getByLabel('Revision ID').fill('0');
      await driver(page).button('Open revision').click();
      await page.waitForURL(url => url.searchParams.get('revision') === '0');
      await select(page, revision, '0');
    } else if (phase === 'restored') {
      await driver(page).view('Revisions').click();
      await release(page, '0', '0');
      await screenshot(page, '10-rolled-back');
      await driver(page).view('Validation').click();
      await page.getByText('This revision has no pack slots.', { exact: true }).waitFor();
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
