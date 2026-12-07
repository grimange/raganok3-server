'use strict';

const studioCategories = [
  ['pack', 'Pack settings', 'box'], ['npcs', 'NPCs', 'user'], ['spawns', 'Monster placements', 'map'],
  ['quests', 'Quests', 'flag'], ['dialogues', 'Dialogue', 'mail'], ['merchants', 'Merchants', 'coins'],
  ['workshop', 'Workshop', 'hammer'], ['encounters', 'World events', 'calendar'], ['dungeons', 'Dungeons', 'shield'],
];

const studioEditorGroups = {
  npcs: [['Identity', 'id', 'name', 'action'], ['Placement', 'scene', 'position'], ['Client interactions', 'presentation']],
  spawns: [['Group', 'id', 'scene', 'monsterTemplateId', 'population', 'respawnSeconds'], ['Spawn points', 'points']],
  quests: [['Briefing', 'id', 'npcId', 'briefing'], ['Objectives', 'objective', 'objectives'],
    ['Requirements', 'prerequisites', 'repeatable'], ['Reward & interactions', 'reward', 'presentation']],
  dialogues: [['Dialogue', 'id', 'npcId'], ['Entry rules', 'entries'], ['Nodes & choices', 'nodes']],
  merchants: [['Merchant', 'id', 'npcId', 'when'], ['Offers', 'offers']],
  encounters: [['Event', 'id', 'scene', 'opensAt', 'windowSeconds', 'autoStartAfterSeconds', 'durationSeconds', 'minimumLevel'],
    ['Monsters', 'monsterTemplateId', 'population', 'points'], ['Rewards', 'killsPerReward', 'reward']],
  dungeons: [['Room', 'id', 'scene', 'partySize', 'durationSeconds', 'entryWhen'],
    ['Waves', 'waves'], ['Clear & return', 'completion', 'return', 'reward']],
};

function studioPackPicker(revision, slot, packs) {
  const picker = h('select', { class: 'input', id: 'studio-pack-picker', onchange: event => {
    const next = event.target.value;
    navigate(crfRevisionLink(revision, next || null, next ? {} : { new: 1 }));
  } }, slot ? null : h('option', { value: '' }, 'New pack'),
  packs.map(pack => h('option', { value: pack.slot }, pack.id ?? pack.slot)));
  picker.value = slot ?? '';
  return h('div', { class: 'studio-pack-picker' },
    studioLabeled('Content pack', 'pack-picker', picker),
    slot && link(crfRevisionLink(revision, null, { new: 1 }), { class: 'btn secondary sm studio-add-pack' },
      h('span', { 'aria-hidden': 'true' }, '+'), ' Add a pack'));
}

function studioStructured(root, ctx) {
  const fields = studioSchema(root.schemaVersion).flatMap(section => section.fields);
  const byKey = Object.fromEntries(fields.map(field => [field.key, field]));
  const packFields = [byKey.id, byKey.dependencies].filter(Boolean);
  byKey.quests ??= byKey.quest;
  const workshop = root.schemaVersion >= 6;
  const categories = studioCategories.filter(([key]) => key === 'pack' || byKey[key] || (key === 'workshop' && workshop));
  const target = studioFieldPath(root, ctx.position.field);
  const [targetKey, index] = target ? /^([^.[\]]+)(?:\[(\d+)\])?/.exec(target).slice(1) : [];
  const requested = targetKey === 'quest' ? 'quests' : targetKey;
  let category = categories.some(([key]) => key === requested) ? requested : ctx.position.category;
  if (!categories.some(([key]) => key === category)) category = 'pack';
  let selected = index == null ? studioSelectedIndex(ctx.position.record) : Number(index);

  const cache = new Map();
  function readPack(pack) {
    if (!cache.has(pack.slot))
      cache.set(pack.slot, api('GET', crfRevisionApi(ctx.revision) + '/packs/' + encodeURIComponent(pack.slot))
        .then(result => JSON.parse(result.manifest))
        .catch(error => { cache.delete(pack.slot); throw error; }));
    return cache.get(pack.slot);
  }

  const browser = h('div', { class: 'studio-browser', role: 'region', 'aria-label': 'Content browser' });
  const editor = h('div', { class: 'studio-inspector', role: 'region', 'aria-label': 'Focused editor' });
  const nav = h('nav', { class: 'studio-categories', 'aria-label': 'Content categories' });
  const categoryInput = h('select', { class: 'input studio-category-select', 'aria-label': 'Content category',
    onchange: event => choose(event.target.value) }, categories.map(([key, name]) => h('option', { value: key }, name)));
  const compact = studioButton('Browse', () => toggleCompact(workspace.dataset.compact === 'editor'),
    { 'aria-expanded': 'false' });
  const rail = h('aside', { class: 'studio-rail' }, studioPackPicker(ctx.revision, ctx.slot, ctx.packs),
    nav, h('div', { class: 'studio-compact-controls' }, categoryInput, compact));
  const workspace = h('div', { class: 'studio-grid', 'data-compact': 'editor' }, rail, browser, editor);
  const scope = { ...ctx, readPack, focusPath: path => studioFocus(editor, path) };

  function toggleCompact(browse) {
    workspace.dataset.compact = browse ? 'browser' : 'editor';
    compact.textContent = browse ? 'Editor' : 'Browse';
    compact.setAttribute('aria-expanded', String(browse));
  }

  function collection(key) {
    return key === 'workshop' ? studioWorkshopRows(root) : studioEntries(root, byKey[key]);
  }

  function choose(next, record = null, field = null) {
    category = next;
    selected = record;
    draw(field);
    toggleCompact(!field && record == null && next !== 'pack');
    if (field) studioFocus(editor, field);
  }

  const buttons = categories.map(([key, name, glyph]) => {
    const count = h('small', { class: 'studio-count', 'aria-hidden': 'true' });
    const button = h('button', { type: 'button', class: 'studio-category', onclick: () => choose(key) }, icon(glyph), name, count);
    nav.append(button);
    return { key, button, count };
  });

  function syncNavigation() {
    for (const { key, button, count } of buttons) {
      button.setAttribute('aria-pressed', String(key === category));
      count.textContent = key === 'pack' ? '' : collection(key).length;
    }
    categoryInput.value = category;
    compact.hidden = category === 'pack';
    if (!workspace.isConnected) return;
    const url = new URL(location.href);
    url.searchParams.set('category', category);
    if (selected == null) url.searchParams.delete('record');
    else url.searchParams.set('record', selected);
    url.searchParams.delete('field');
    history.replaceState(null, '', url);
  }

  function draw(field = null) {
    const [, title, glyph] = categories.find(([key]) => key === category);
    const rows = collection(category);
    const record = rows.find(row => row.index === selected) ?? rows[0];
    selected = record?.index ?? null;
    Object.assign(ctx.position, { category, record: selected, field: null });
    syncNavigation();
    workspace.classList.toggle('studio-pack-grid', category === 'pack');
    browser.hidden = category === 'pack';
    if (category === 'pack') {
      const version = ctx.canChooseVersion ? studioSelectInput('Manifest schema', 'schemaVersion',
        Array.from({ length: 8 }, (_, i) => [i + 1, 'Version ' + (i + 1)]), root.schemaVersion, ctx.chooseVersion) :
        h('span', { class: 'studio-record-meta' }, 'Schema ' + root.schemaVersion);
      editor.replaceChildren(studioInspectorHeading('box', 'Pack settings', ctx.slot ?? 'New pack', version),
        h('div', { class: 'studio-inspector-body stack' }, ctx.newSlot,
          studioFields(packFields, root, scope, ''), ctx.packTools && h('div', { class: 'studio-pack-tools' }, ctx.packTools)));
      return;
    }
    const active = category;
    const descriptor = byKey[category];
    const invalidList = descriptor?.kind === 'list' && root[descriptor.key] != null && !Array.isArray(root[descriptor.key]);
    const refresh = studioContentBrowser(browser, title, glyph, active, collection,
      () => selected, (row, focus) => select(row, focus),
      invalidList ? null : () => active === 'workshop' ? openWorkshopCreate() : addRecord(descriptor));
    function select(row, focus) {
      selected = row.index;
      ctx.position.record = selected;
      toggleCompact(false);
      syncNavigation();
      drawEditor(row);
      refresh(focus ? row.index : null);
      if (focus && compact.getClientRects().length) editor.querySelector('h2')?.focus();
    }
    function addRecord(descriptor) {
      const entry = descriptor.kind === 'list' ? studioInitial(descriptor.entry) : studioNewObject(descriptor.fields);
      if (descriptor.kind === 'list') (root[descriptor.key] ??= []).push(entry);
      else root[descriptor.key] = entry;
      ctx.changed();
      const row = collection(active).at(-1);
      select(row, false);
      editor.querySelector('input')?.focus();
    }
    function openWorkshopCreate() {
      toggleCompact(false);
      editor.replaceChildren(studioInspectorHeading('hammer', 'Add workshop action', null),
        studioWorkshopCreate(root, byKey.dialogues, scope, row => select(row, false), () => choose('dialogues')));
      editor.querySelector('h2')?.focus();
    }
    function drawEditor(row) {
      const onChange = () => { ctx.changed(); refresh(); syncNavigation(); };
      const recordScope = { ...scope, changed: onChange };
      if (invalidList) {
        editor.replaceChildren(studioInspectorHeading(glyph, title, null), h('div', { class: 'studio-inspector-body' },
          studioShapeError(descriptor.label, descriptor.key, 'a list')));
      } else if (!row) {
        editor.replaceChildren(studioInspectorHeading(glyph, title, null), h('div', { class: 'studio-inspector-body' },
          emptyState(glyph, 'No ' + title.toLowerCase() + ' in this pack', 'Add a record from the content browser.')));
      } else if (active === 'workshop') {
        editor.replaceChildren(studioWorkshopEditor(row, recordScope, () => choose('dialogues', row.dialogue, row.path)));
      } else {
        editor.replaceChildren(studioRecordEditor(row, active, descriptor, scope, onChange,
          offset => moveRecord(row, offset), () => removeRecord(row), field));
      }
      editor.scrollTop = 0;
    }
    function moveRecord(row, offset) {
      const list = root[descriptor.key];
      const next = row.index + offset;
      [list[row.index], list[next]] = [list[next], list[row.index]];
      ctx.changed();
      select(collection(active)[next], false);
      editor.querySelector('h2')?.focus();
    }
    async function removeRecord(row) {
      const control = editor.querySelector('.studio-remove-record');
      if (!await scope.confirm('Remove ' + studioRecordLabel(row, active) + ' from this draft?', 'Remove record', control)) return;
      if (descriptor.kind === 'list') root[descriptor.key].splice(row.index, 1);
      else delete root[descriptor.key];
      ctx.changed();
      const next = collection(active)[row.index] ?? collection(active).at(-1);
      if (next) select(next, false);
      else { selected = ctx.position.record = null; draw(); }
      editor.querySelector('h2')?.focus();
    }
    drawEditor(record);
  }

  draw(target);
  if (target) requestAnimationFrame(() => { if (workspace.isConnected) studioFocus(editor, target); });
  return workspace;
}

function studioSelectedIndex(record) {
  return /^\d+$/.test(record ?? '') ? Number(record) : record ?? null;
}

function studioEntries(root, descriptor) {
  if (!descriptor) return [];
  const group = root[descriptor.key];
  if (descriptor.kind === 'list') return Array.isArray(group)
    ? group.map((item, index) => ({ index, item, count: group.length, path: descriptor.key + '[' + index + ']' })) : [];
  return group == null ? [] : [{ index: 0, item: group, count: 1, path: descriptor.key }];
}

function studioRecordLabel({ item }, category) {
  const singular = {
    npcs: 'NPC', spawns: 'Spawn group', quests: 'Quest', dialogues: 'Dialogue', merchants: 'Merchant',
    workshop: 'Action', encounters: 'Encounter', dungeons: 'Dungeon',
  }[category];
  return category === 'workshop' ? (item?.text || item?.id || singular) : (item?.name || item?.id || 'Untitled ' + singular);
}

function studioRecordMeta({ item, type, location }, category) {
  if (category === 'workshop') return [type === 'craft' ? 'Recipe' : 'Training', location].join(' · ');
  const count = (values, label) => plural(Array.isArray(values) ? values.length : 0, label);
  switch (category) {
    case 'npcs': return [item?.name && item.id, item?.scene && 'Scene ' + item.scene].filter(Boolean).join(' · ');
    case 'spawns': return [item?.scene && 'Scene ' + item.scene, count(item?.points, 'spawn point')].filter(Boolean).join(' · ');
    case 'quests': return [item?.objective ? '1 objective' : count(item?.objectives, 'objective'), item?.repeatable && 'Repeatable'].filter(Boolean).join(' · ');
    case 'dialogues': return [item?.npcId, count(item?.nodes, 'node')].filter(Boolean).join(' · ');
    case 'merchants': return [item?.npcId, count(item?.offers, 'offer')].filter(Boolean).join(' · ');
    case 'encounters': return [item?.opensAt && item.opensAt + ' realm time', item?.population && item.population + ' monsters'].filter(Boolean).join(' · ');
    case 'dungeons': return [item?.partySize === 2 ? 'Two players' : 'Solo', count(item?.waves, 'wave')].join(' · ');
    default: return '';
  }
}

function studioFilters(category) {
  if (category === 'quests') return [['one-time', 'One-time', row => !row.item?.repeatable], ['repeatable', 'Repeatable', row => row.item?.repeatable]];
  if (category === 'dungeons') return [['solo', 'Solo', row => row.item?.partySize !== 2], ['co-op', 'Cooperative', row => row.item?.partySize === 2]];
  if (category === 'workshop') return [['training', 'Training', row => row.type === 'trainSkill'], ['recipes', 'Recipes', row => row.type === 'craft']];
  return [];
}

function studioContentBrowser(host, title, glyph, category, collection, active, select, add) {
  const rows = h('ul', { class: 'studio-records' });
  const feedback = h('p', { class: 'studio-browse-status hint', role: 'status' });
  const search = h('input', { id: 'studio-record-search', class: 'input', type: 'search', placeholder: 'Search ' + title.toLowerCase(),
    'aria-label': 'Search ' + title.toLowerCase(), oninput: () => refresh() });
  const filters = studioFilters(category);
  const filter = h('select', { class: 'input', 'aria-label': 'Filter ' + title.toLowerCase(), onchange: () => refresh() },
    h('option', { value: '' }, 'All ' + title.toLowerCase()), filters.map(([id, label]) => h('option', { value: id }, label)));
  const addLabel = category === 'workshop' ? 'Add workshop action' : 'Add ' + studioRecordLabel({}, category).replace('Untitled ', '');
  const addButton = studioButton(addLabel, () => { search.value = filter.value = ''; add(); });
  host.replaceChildren(h('div', { class: 'studio-browser-head' }, h('h2', null, icon(glyph), title), addButton),
    h('div', { class: 'studio-browser-search' }, search, filters.length ? filter : null), feedback, rows);

  function refresh(focus = null) {
    const all = collection(category);
    const term = search.value.trim().toLowerCase();
    const match = filters.find(([id]) => id === filter.value)?.[2];
    const hits = all.filter(row => (!match || match(row)) && [
      studioRecordLabel(row, category), studioRecordMeta(row, category), row.item?.id, row.item?.briefing,
    ].some(value => String(value ?? '').toLowerCase().includes(term)));
    addButton.disabled = !add || (category === 'quests' && all[0]?.path === 'quest');
    feedback.textContent = hits.length ? hits.length + (hits.length === 1 ? ' record' : ' records') :
      all.length ? 'No matching records' : 'No records yet';
    rows.replaceChildren(...hits.map(row => h('li', null, h('button', {
      type: 'button', class: 'studio-record', 'aria-pressed': String(active() === row.index),
      'data-record': row.index, onclick: () => select(row, true),
    }, h('strong', null, studioRecordLabel(row, category)), h('small', null, studioRecordMeta(row, category)),
    category === 'quests' && row.item?.briefing && h('span', { class: 'studio-record-summary' }, row.item.briefing)))));
    if (focus != null) rows.querySelector('[data-record="' + CSS.escape(String(focus)) + '"]')?.focus();
  }

  refresh();
  return refresh;
}

function studioInspectorHeading(glyph, title, meta, action) {
  return h('div', { class: 'studio-inspector-head' },
    h('span', { class: 'studio-inspector-icon' }, icon(glyph)),
    h('div', { class: 'studio-inspector-title' }, h('h2', { tabindex: '-1' }, title), h('p', null, meta)),
    action);
}

function studioRecordEditor(row, category, descriptor, ctx, changed, move, remove, focus) {
  const [, , glyph] = studioCategories.find(([key]) => key === category);
  if (!studioRecord(row.item)) return studioShapeError(descriptor.label, row.path, 'an object');
  const properties = descriptor.entry?.fields ?? descriptor.fields;
  const available = studioEditorGroups[category].map(([label, ...keys]) =>
    [label, keys.flatMap(key => properties.filter(field => field.key === key))]).filter(([, fields]) => fields.length);
  const overview = h('div', { class: 'studio-record-body' });
  const title = studioInspectorHeading(glyph, studioRecordLabel(row, category), studioRecordMeta(row, category));
  const name = title.querySelector('h2');
  const scope = { ...ctx, npcOwner: row.item, [descriptor.entry?.context ?? 'record']: row.item, changed: () => {
    name.textContent = studioRecordLabel(row, category);
    const meta = studioRecordMeta(row, category);
    const line = title.querySelector('p');
    if (line) line.textContent = meta;
    changed();
  } };
  const buttons = available.map(([label], index) => studioButton(label, () => open(index), { 'aria-pressed': 'false' }));
  const group = h('div', { class: 'seg studio-record-tabs', role: 'group', 'aria-label': 'Record sections' }, buttons);
  function open(index) {
    for (const [i, button] of buttons.entries()) button.setAttribute('aria-pressed', String(i === index));
    overview.replaceChildren(studioFields(available[index][1], row.item, scope, row.path));
  }
  const first = available.findIndex(([, set]) => set.some(field => studioPathMatches(focus, row.path + '.' + field.key)));
  open(Math.max(first, 0));
  return h('div', { class: 'studio-editor-record', 'data-studio-path': row.path },
    title, group, h('div', { class: 'studio-inspector-body' }, overview,
      descriptor.hint && h('p', { class: 'hint studio-record-hint' }, descriptor.hint),
      h('details', { class: 'studio-record-actions' }, h('summary', null, 'Record actions'),
        h('div', { class: 'row' },
          descriptor.kind === 'list' && studioButton('Move up', () => move(-1), { disabled: row.index === 0 }),
          descriptor.kind === 'list' && studioButton('Move down', () => move(1), { disabled: row.index === row.count - 1 }),
          studioButton('Remove record', remove, { class: 'btn secondary sm studio-remove-record' })))));
}

const studioWorkshopTypes = [['trainSkill', 'Train skill'], ['craft', 'Craft recipe']];
const studioArray = value => Array.isArray(value) ? value : [];

function studioWorkshopRows(root) {
  return studioArray(root.dialogues).flatMap((dialogue, di) =>
    studioArray(dialogue?.nodes).flatMap((node, ni) =>
      studioArray(node?.choices).flatMap((item, ci) => {
        const type = item?.action?.type;
        if (!studioWorkshopTypes.some(([id]) => id === type)) return [];
        return [{ item, type, index: [di, ni, ci].join('/'), dialogue: di, dialogueRecord: dialogue,
          path: 'dialogues[' + di + '].nodes[' + ni + '].choices[' + ci + ']',
          location: [dialogue.id, node.id].filter(Boolean).join(' / ') }];
      })));
}

function studioWorkshopChoiceFields(descriptor) {
  const nodes = descriptor.entry.fields.find(field => field.key === 'nodes');
  return nodes.entry.fields.find(field => field.key === 'choices').entry.fields;
}

function studioWorkshopEditor(row, ctx, openDialogue) {
  const heading = studioInspectorHeading('hammer', studioRecordLabel(row, 'workshop'), studioRecordMeta(row, 'workshop'),
    studioButton('Open in dialogue', openDialogue));
  const scope = { ...ctx, dialogue: row.dialogueRecord, npcOwner: row.dialogueRecord, changed: () => {
    heading.querySelector('h2').textContent = studioRecordLabel(row, 'workshop');
    ctx.changed();
  } };
  const schema = studioDialogueField(ctx.root.schemaVersion);
  const choiceFields = studioWorkshopChoiceFields(schema).filter(field => field.key !== 'action');
  const action = studioActions(ctx.root.schemaVersion)[row.type];
  return h('div', null, heading, h('div', { class: 'studio-inspector-body stack' },
    h('section', { class: 'studio-workshop-section', 'aria-label': action.label },
      h('h3', null, action.label), studioFields(action.fields, row.item.action, scope, row.path + '.action')),
    h('details', { class: 'studio-row' }, h('summary', null, 'Dialogue choice'),
      h('div', { class: 'studio-row-body' }, studioFields(choiceFields, row.item, scope, row.path)))));
}

function studioWorkshopCreate(root, descriptor, ctx, onCreate, openDialogue) {
  const nodes = h('div');
  const available = studioArray(root.dialogues).flatMap((dialogue, index) => studioArray(dialogue?.nodes).some(studioRecord)
    ? [[index, dialogue.id || 'Untitled dialogue']] : []);
  if (!available.length) return h('div', { class: 'studio-inspector-body stack' },
    h('p', null, 'Create a dialogue and a node before adding a recipe or training action.'),
    studioButton('Open Dialogue', openDialogue));
  let selectedNode;
  let type = 'trainSkill';
  const fields = studioWorkshopChoiceFields(descriptor);
  const action = fields.find(field => field.key === 'action');
  const add = studioButton('Add to node', () => {
    const item = studioNewObject(fields);
    item.next = selectedNode.id ?? '';
    item.action = studioChangeVariant(null, action, action.variants, false, type);
    (selectedNode.choices ??= []).push(item);
    ctx.changed();
    onCreate(studioWorkshopRows(root).find(row => row.item === item));
  });
  const invalid = h('p', { class: 'hint', hidden: true }, 'Repair this node’s choices in Advanced JSON before adding an action.');
  function chooseNode(node) {
    selectedNode = node;
    add.disabled = node.choices != null && !Array.isArray(node.choices);
    invalid.hidden = !add.disabled;
  }
  function chooseDialogue(index) {
    const entries = root.dialogues[index].nodes.filter(studioRecord);
    chooseNode(entries[0]);
    nodes.replaceChildren(studioSelectInput('Dialogue node', 'workshop-node',
      entries.map((node, i) => [i, node.id || 'Untitled node']), 0, next => chooseNode(entries[next])));
  }
  chooseDialogue(available[0][0]);
  return h('div', { class: 'studio-inspector-body stack' },
    h('p', null, 'Attach the action to a dialogue node. The player will see it as a dialogue choice.'),
    h('div', { class: 'studio-fields' }, studioSelectInput('Dialogue', 'workshop-dialogue', available, available[0][0], chooseDialogue),
      nodes, studioSelectInput('Action', 'workshop-action', studioWorkshopTypes, type, next => { type = next; })),
    invalid, h('div', { class: 'row' }, add));
}

function studioPathMatches(path, prefix) {
  return path === prefix || path?.startsWith(prefix + '.') || path?.startsWith(prefix + '[');
}

function studioFieldPath(root, raw) {
  if (!raw || raw === '$') return null;
  const parts = raw.replace(/^\$\.?/, '').match(/[^./\[\]]+/g) ?? [];
  let path = '';
  let node = root;
  for (const part of parts) {
    if (Array.isArray(node)) {
      const index = /^\d+$/.test(part) ? Number(part) : node.findIndex(item => item?.id === part);
      if (index < 0) break;
      path += '[' + index + ']';
      node = node[index];
    } else {
      path += (path ? '.' : '') + part;
      node = node && Object.hasOwn(node, part) ? node[part] : null;
    }
  }
  return path;
}

function studioFocus(editor, path) {
  const parts = path.match(/[^.\[\]]+(?:\[\d+\])?/g) ?? [];
  let target;
  for (const [i] of parts.entries()) {
    const prefix = parts.slice(0, i + 1).join('.');
    const nodes = editor.querySelectorAll('[data-studio-path="' + CSS.escape(prefix) + '"]');
    for (const node of nodes) if (node.tagName === 'DETAILS') studioOpenRow(node);
    target = nodes[0] ?? target;
  }
  const control = document.getElementById(studioFieldId(path)) ??
    target?.querySelector('input,textarea,select') ?? target?.querySelector('button,summary') ?? editor.querySelector('h2');
  control?.focus();
  if (!control) target?.scrollIntoView({ block: 'center' });
}
