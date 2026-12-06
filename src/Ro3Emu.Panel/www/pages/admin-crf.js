'use strict';

const crfPath = '/admin/content';
const crfApi = '/api/admin/content';
const crfRoutes = [
  [/^\/(?:admin(?:\/content)?)?$/, crfPage, 'content'],
  [/^\/login$/, loginPage, null],
  [/^\/account$/, accountPage, null],
  [/^\/account\/security$/, securityPage, null],
];

const crfRevisionLink = (revision, slot) => crfPath + '?revision=' + revision + (slot ? '&slot=' + encodeURIComponent(slot) : '');
const crfRevisionApi = revision => crfApi + '/revisions/' + revision;
const crfRevisionLabel = id => id == null ? 'Recovery mode' : 'Revision ' + id;

async function crfPage() {
  if (!state.session?.account) throw new ApiError('Log in to manage content.', 401);
  if (state.session.twoFactorRequired)
    return [pageHead({ title: 'SCE Content' }), card(null, null, body(link('/account', null, 'Set up two-factor authentication')))];
  const overview = await api('GET', crfApi);
  const query = new URLSearchParams(location.search);
  const revision = query.get('revision') ?? overview.selected;
  const current = await api('GET', crfRevisionApi(revision));
  const slot = query.get('slot');
  const draft = slot ? await api('GET', crfRevisionApi(revision) + '/packs/' + encodeURIComponent(slot)) : null;
  return [
    pageHead({ title: 'SCE Content' }),
    h('div', { class: 'stack' },
      crfHistory(overview),
      crfRevision(current, overview.selected),
      crfEditor(current.info.id, slot, draft?.manifest),
      crfPlayerLookup()),
  ];
}

function crfHistory(overview) {
  return card('Release status', null, body(
    facts([['Running', overview.running == null ? 'Recovery mode' : link(crfRevisionLink(overview.running), null, crfRevisionLabel(overview.running))],
      ['Selected for restart', link(crfRevisionLink(overview.selected), null, crfRevisionLabel(overview.selected))]]),
    overview.running !== overview.selected && h('p', { class: 'hint' }, 'Restart the desktop server to load the selected revision.'),
    h('h3', null, 'Recent revisions'),
    h('ul', null, overview.revisions.map(r => h('li', null, link(crfRevisionLink(r.id), null, crfRevisionLabel(r.id)),
      r.id === 0 ? ' · empty catalogue' : [' · from revision ', r.parent, ' · ', r.author, ' · ', stamp(r.createdUtc * 1000)]))),
    form([field('Revision ID', 'revision', 'text', { inputmode: 'numeric', pattern: '[0-9]+' })], 'Open revision',
      ({ revision }) => {
        if (!/^\d+$/.test(revision)) throw new Error('Enter a revision ID.');
        navigate(crfRevisionLink(revision));
      }, 'secondary')));
}

function crfRevision({ info, packs }, selected) {
  const result = h('p', { role: 'status' });
  const publish = h('button', { type: 'button', class: 'btn primary', disabled: true, onclick: async () => {
    if (!confirm('Select revision ' + info.id + ' for the next desktop server restart?')) return;
    publish.disabled = true;
    try {
      await api('POST', crfApi + '/selection', { revision: info.id, expected: selected });
      toast('Revision ' + info.id + ' selected. Restart the desktop server to load it.');
      await route();
    } catch (error) { result.textContent = error.message; }
  } }, 'Select for restart');
  const validate = h('button', { type: 'button', class: 'btn secondary', onclick: async () => {
    validate.disabled = true;
    publish.disabled = true;
    result.textContent = 'Validating revision ' + info.id + '…';
    try {
      const report = await api('GET', crfRevisionApi(info.id) + '/validate');
      result.textContent = report.valid ? 'The full revision passed validation.' : report.error;
      publish.disabled = !report.valid || info.id === selected;
    } catch (error) { result.textContent = error.message; }
    finally { validate.disabled = false; }
  } }, 'Validate revision');
  return card(crfRevisionLabel(info.id), [validate, publish], body(
    result,
    packs.length ? h('ul', null, packs.map(crfPackRow.bind(null, info.id))) : h('p', null, 'This revision has no pack slots.')));
}

function crfPackRow(revision, pack) {
  const dependency = entry => (entry.id ?? 'Unknown ID') + ' (schema ' + (entry.schemaVersion ?? '?') + ')';
  return h('li', null, link(crfRevisionLink(revision, pack.slot), null, pack.slot),
    ' · ', dependency(pack), ' · ', pack.dependencies.length
      ? 'Requires ' + pack.dependencies.map(dependency).join(', ') : 'No declared dependencies');
}

function crfEditor(revision, slot, manifest) {
  const starter = JSON.stringify({ schemaVersion: 8, id: 'my-pack', dependencies: [], npcs: [], spawns: [], quests: [],
    dialogues: [], merchants: [], encounters: [], dungeons: [] }, null, 2);
  const area = areaField('manifest.json', 'manifest', manifest ?? starter, { rows: 18, class: 'input mono', spellcheck: 'false' });
  const picker = h('input', { id: 'crf-import', type: 'file', class: 'input', accept: '.json,application/json' });
  const importStatus = h('p', { role: 'status' });
  picker.addEventListener('change', async () => {
    const file = picker.files[0];
    if (!file) return;
    importStatus.textContent = '';
    if (file.size > 1024 * 1024) { importStatus.textContent = 'Choose a manifest of at most 1 MiB.'; return; }
    try { area.querySelector('textarea').value = await file.text(); }
    catch (error) { importStatus.textContent = error.message; }
  });
  async function stage(values, remove) {
    const { revision: next } = await api('POST', crfApi + '/revisions',
      { parent: revision, slot: slot ?? values.slot, manifest: remove ? null : values.manifest, remove });
    navigate(crfRevisionLink(next, remove ? null : slot ?? values.slot));
    toast('Revision ' + next + ' staged.');
  }
  return card(slot ? 'Edit ' + slot : 'Add a pack', slot && link(crfRevisionLink(revision), { class: 'btn secondary sm' }, 'Add a different slot'), body(
    form([slot ? null : field('Slot name', 'slot', 'text', { maxlength: '64' }),
      h('div', { class: 'field' }, h('label', { class: 'label', for: picker.id }, 'Load a manifest file'), picker, importStatus),
      area], 'Stage new revision', values => stage(values, false)),
    slot && form([], 'Remove slot in a new revision', values => {
      if (confirm('Stage a new revision without ' + slot + '?')) return stage(values, true);
    }, 'secondary')));
}

function crfPlayerLookup() {
  const details = h('div', { class: 'stack', 'aria-live': 'polite' });
  return card('Player progression and settlements', null, body(
    form([selectField('Search by', 'kind', [['name', 'Character name'], ['id', 'Character ID']], 'name'),
      field('Character', 'role', 'text', { maxlength: '64' })], 'Inspect saved state', async ({ kind, role }) => {
      details.replaceChildren();
      role = role.trim();
      if (!role || (kind === 'id' && !/^\d+$/.test(role))) throw new Error('Enter an exact character name or a numeric ID.');
      const player = await api('GET', crfApi + '/players' + (kind === 'id' ? '/' + role : '?name=' + encodeURIComponent(role)));
      details.replaceChildren(...crfPlayerDetails(player));
    }, 'secondary'), details));
}

function crfPlayerDetails({ role, progress, receipts, obligations }) {
  const show = rows => h('pre', { class: 'mono', tabindex: '0' }, JSON.stringify(rows, null, 2));
  return [
    h('h3', null, progress.name + ' · ' + role),
    facts([['Career', progress.career], ['Base level / EXP', progress.level + ' / ' + progress.exp],
      ['Job level / EXP', progress.jobLevel + ' / ' + progress.jobExp]]),
    h('h4', null, 'Saved quests'), show(progress.quests),
    h('h4', null, 'Recent retained settlement receipts'), show(receipts),
    h('h4', null, 'Dungeon reward obligations'), show(obligations),
  ];
}
