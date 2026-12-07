'use strict';

const crfPath = '/admin/content';
const crfApi = '/api/admin/content';
const crfRoutes = [
  [/^\/(?:admin(?:\/content)?)?$/, crfPage, 'content'],
  [/^\/login$/, loginPage, null],
  [/^\/account$/, accountPage, null],
  [/^\/account\/security$/, securityPage, null],
];

function crfRevisionLink(revision, slot, options = {}) {
  const query = new URLSearchParams({ revision });
  for (const [key, value] of Object.entries({ slot, ...options }))
    if (value != null) query.set(key, value);
  return crfPath + '?' + query;
}

const crfRevisionApi = revision => crfApi + '/revisions/' + revision;
const crfRevisionLabel = id => id == null ? 'Recovery mode' : 'Revision ' + id;
const crfViews = [
  ['author', 'Author', 'pen'], ['validate', 'Validation', 'shield'],
  ['history', 'Revisions', 'clock'], ['players', 'Players', 'users'],
];

async function crfPage() {
  if (!state.session?.account) throw new ApiError('Log in to manage content.', 401);
  if (state.session.twoFactorRequired)
    return [pageHead({ title: 'SCE Content Studio' }), card(null, null, body(link('/account', null, 'Set up two-factor authentication')))];
  const query = new URLSearchParams(location.search);
  const overview = await api('GET', crfApi);
  const revision = query.get('revision') ?? overview.selected;
  const current = await api('GET', crfRevisionApi(revision));
  const requested = query.get('view');
  const active = crfViews.some(([id]) => id === requested) ? requested : 'author';
  const slot = query.get('slot') ?? (query.has('new') ? null : current.packs[0]?.slot ?? null);
  const position = { category: query.get('category'), record: query.get('record'), field: query.get('field') };
  let workspace;
  if (active === 'author') {
    const pack = slot ? await api('GET', crfRevisionApi(revision) + '/packs/' + encodeURIComponent(slot)) : null;
    workspace = crfEditor(current.info.id, slot, pack?.manifest, current.packs, position);
  } else if (active === 'validate') {
    workspace = crfRevision(current, overview, slot);
  } else if (active === 'history') {
    workspace = crfHistory(overview, current.info, slot);
  } else {
    workspace = crfPlayerLookup();
  }
  return h('div', { class: 'studio-app' }, crfHeader(current.info.id, slot, active, overview, position), workspace);
}

function crfHeader(revision, slot, active, overview, position) {
  const pending = overview.running !== overview.selected;
  return h('header', { class: 'studio-header' },
    h('div', { class: 'studio-heading' }, h('h1', { class: 'title' }, 'SCE Content Studio'),
      h('div', { class: 'studio-release-line' },
        h('span', null, 'Working ', h('strong', null, crfRevisionLabel(revision))),
        h('span', null, 'Running ', h('strong', null, crfRevisionLabel(overview.running))),
        pending && link(crfRevisionLink(revision, slot, { view: 'history' }), { class: 'chip studio-pending' },
          'Restart to load revision ' + overview.selected))),
    h('nav', { class: 'studio-views', 'aria-label': 'Studio workspace' }, crfViews.map(([id, name, glyph]) => {
      const target = () => crfRevisionLink(revision, slot, { view: id === 'author' ? null : id,
        new: slot ? null : 1, category: position.category, record: position.record });
      return link(target(), { 'aria-current': id === active ? 'page' : null,
        onclick: event => { event.currentTarget.href = target(); } }, icon(glyph), name);
    })));
}

function crfHistory(overview, working, slot) {
  const summary = card('Release status', null, body(
    facts([['Running', crfRevisionLabel(overview.running)], ['Selected for restart', crfRevisionLabel(overview.selected)]]),
    overview.running !== overview.selected && h('p', { class: 'hint' }, 'Restart this desktop server to load the selected revision.')));
  const rows = overview.revisions.map(r => h('tr', null,
    h('th', { scope: 'row' }, link(crfRevisionLink(r.id), null, crfRevisionLabel(r.id))),
    h('td', null, r.id === 0 ? 'Empty catalogue' : ['From revision ', r.parent, ' · ', r.author]),
    h('td', null, r.id === 0 ? '—' : stamp(r.createdUtc * 1000)),
    h('td', null, r.id === working.id && chip('info', 'Working'),
      r.id === overview.running && chip('active', 'Running'),
      r.id === overview.selected && chip('plain', 'Selected'))));
  const openRevision = form([field('Revision ID', 'revision', 'text', { inputmode: 'numeric', pattern: '[0-9]+' })], 'Open revision',
    ({ revision }) => {
      if (!/^\d+$/.test(revision)) throw new Error('Enter a revision ID.');
      navigate(crfRevisionLink(revision));
    }, 'secondary');
  return h('div', { class: 'studio-workflows' },
    card('Revision history', null, body(h('div', { class: 'studio-table' }, h('table', { class: 'data' },
      h('thead', null, h('tr', null, ['Revision', 'Origin', 'Created', 'Status'].map(label => h('th', { scope: 'col' }, label)))),
      h('tbody', null, rows))))),
    h('div', { class: 'stack' }, summary, card('Open an older revision', null, body(openRevision)),
      card('Rollback', null, body(h('p', null, 'Open an older revision, validate it, select it for restart, then restart this desktop server.'),
        link(crfRevisionLink(working.id, slot, { view: 'validate' }), { class: 'btn secondary sm' }, 'Validate working revision')))));
}

function crfRevision({ info, packs }, overview, slot) {
  const result = h('div', { class: 'studio-validation-message', role: 'status' },
    h('strong', null, 'Ready to validate'), h('p', null, 'Check the saved packs and their dependencies before choosing a revision for restart.'));
  const dialog = h('div');
  const publish = h('button', { type: 'button', class: 'btn primary', disabled: true, onclick: async () => {
    if (dialog.firstChild) return;
    const approved = await confirmBox(dialog, 'Select revision ' + info.id + ' for the next desktop server restart?', 'Confirm selection');
    publish.focus();
    if (!approved) return;
    publish.disabled = validate.disabled = true;
    try {
      await api('POST', crfApi + '/selection', { revision: info.id, expected: overview.selected });
      toast('Revision ' + info.id + ' selected. Restart the desktop server to load it.');
      navigate(crfRevisionLink(info.id, slot, { view: 'history' }));
    } catch (error) {
      crfValidationMessage(result, 'Unable to select revision', error.message, 'error');
      validate.disabled = false;
    }
  } }, 'Select for restart');
  const validate = h('button', { type: 'button', class: 'btn secondary', onclick: async () => {
    validate.disabled = publish.disabled = true;
    crfValidationMessage(result, 'Checking revision ' + info.id + '…');
    try {
      const report = await api('GET', crfRevisionApi(info.id) + '/validate');
      publish.disabled = !report.valid || info.id === overview.selected;
      if (report.valid) crfValidationMessage(result, 'The full revision passed validation.',
        info.id === overview.selected ? 'This revision is already selected for restart.' : 'You can now select it for the next desktop restart.', 'valid');
      else crfValidationError(result, info.id, packs, report.error);
    } catch (error) { crfValidationMessage(result, 'Unable to validate revision', error.message, 'error'); }
    finally { validate.disabled = false; }
  } }, 'Validate revision');
  const draftCount = studioDraftCount(info.id);
  return h('div', { class: 'studio-workflows' },
    card('Validate ' + crfRevisionLabel(info.id).toLowerCase(), [validate, publish], body(
      draftCount ? h('p', { class: 'studio-draft-warning' },
        'You have ', draftCount === 1 ? '1 unstaged pack draft' : draftCount + ' unstaged pack drafts',
        ' in this revision. Stage your edits to include them in validation.') : null,
      result, dialog)),
    card('Packs in this revision', null, body(packs.length ? h('ul', { class: 'studio-pack-review' },
      packs.map(pack => crfPackRow(info.id, pack))) : h('p', { class: 'hint' }, 'This revision has no pack slots.'))));
}

function crfValidationMessage(result, title, text, tone, action) {
  result.dataset.tone = tone ?? '';
  result.replaceChildren(h('strong', null, title), ...(text ? [h('p', null, text)] : []), ...(action ?? []));
}

function crfValidationError(result, revision, packs, error) {
  const location = /^CRF content pack '([a-z0-9-]+)\/manifest\.json' at ([^:]+):\s*([\s\S]*)$/.exec(error ?? '');
  if (!location || !packs.some(pack => pack.slot === location[1])) {
    crfValidationMessage(result, 'Revision needs attention', error, 'error');
    return;
  }
  const [, slot, field, description] = location;
  crfValidationMessage(result, 'Fix an issue in ' + slot, description, 'error', [
    link(crfRevisionLink(revision, slot, { field }), { class: 'btn secondary sm' }, 'Edit flagged pack', icon('arrow')),
    h('details', { class: 'studio-diagnostic' }, h('summary', null, 'Validation details'), h('p', null, error)),
  ]);
}

function crfPackRow(revision, pack) {
  return h('li', null, link(crfRevisionLink(revision, pack.slot), null, pack.id ?? pack.slot),
    h('small', null, 'Schema ' + (pack.schemaVersion ?? '?'), pack.dependencies.length
      ? ' · Requires ' + pack.dependencies.map(entry => (entry.id ?? 'Unknown pack') + ' v' + (entry.schemaVersion ?? '?')).join(', ') : null));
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
