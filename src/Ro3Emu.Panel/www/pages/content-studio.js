'use strict';

const studioDrafts = new Map();
const studioUnstoredDrafts = new Set();
const studioByteLimit = 1024 * 1024;
const studioVersion = value => Number.isInteger(value) && value >= 1 && value <= 8;

window.addEventListener('beforeunload', event => {
  if (!studioUnstoredDrafts.size) return;
  event.preventDefault();
  event.returnValue = '';
});

function studioReadDraft(key) {
  if (studioDrafts.has(key)) return studioDrafts.get(key);
  try { return JSON.parse(sessionStorage.getItem(key)); }
  catch { return null; }
}

function studioKeepDraft(key, draft) {
  studioDrafts.set(key, draft);
  try {
    sessionStorage.setItem(key, JSON.stringify(draft));
    studioUnstoredDrafts.delete(key);
    return true;
  } catch {
    studioUnstoredDrafts.add(key);
    return false;
  }
}

function studioClearDraft(key) {
  studioDrafts.delete(key);
  studioUnstoredDrafts.delete(key);
  try { sessionStorage.removeItem(key); } catch { /* storage is unavailable */ }
}

function studioParse(raw) {
  const root = JSON.parse(raw);
  if (!studioRecord(root) || !studioVersion(root.schemaVersion))
    throw new Error('Structured editing requires a manifest object with a schema version from 1 to 8.');
  return root;
}

function studioBlank(version) {
  return { schemaVersion: version, ...studioNewObject(studioSchema(version).flatMap(section => section.fields)) };
}

function crfEditor(revision, slot, manifest, packs, requestedField) {
  const key = 'crf-content-studio:' + JSON.stringify([state.session.account, revision, slot]);
  const base = manifest ?? JSON.stringify(studioBlank(8), null, 2);
  let draft = studioReadDraft(key) ?? { raw: base, slot: slot ?? '', mode: 'structured' };
  let saving = false;
  const status = h('p', { role: 'status', class: 'hint' });
  const alert = h('p', { role: 'alert', class: 'form-error', hidden: true });
  const dialog = h('div');
  const workspace = h('div', { class: 'stack studio-workspace' });
  const error = message => { alert.textContent = message ?? ''; alert.hidden = !message; };
  const slotInput = h('input', { class: 'input', id: 'studio-slot', name: 'slot', maxlength: 64, value: draft.slot,
    spellcheck: 'false', oninput: event => { draft.slot = event.target.value; keep(); } });
  const discard = studioButton('Discard local draft', async () => {
    if (!await ask('Discard the unstaged changes in this tab?', 'Discard draft', discard)) return;
    studioClearDraft(key);
    draft = { raw: base, slot: slot ?? '', mode: 'structured' };
    slotInput.value = draft.slot;
    discard.hidden = true;
    show('structured');
    status.textContent = 'Local draft discarded.';
  }, { hidden: !studioReadDraft(key) });

  function keep() {
    discard.hidden = false;
    status.textContent = studioKeepDraft(key, { ...draft })
      ? 'Unstaged changes are saved in this browser tab.'
      : 'Tab storage is full or unavailable. Stage before closing or reloading this tab.';
  }
  async function ask(message, label, control) {
    if (saving || dialog.firstChild) return false;
    const approved = await confirmBox(dialog, message, label);
    control.focus();
    return approved;
  }

  const structured = studioButton('Structured editor', () => show('structured'), { 'aria-pressed': 'false' });
  const advanced = studioButton('Advanced JSON', () => show('advanced'));
  function show(next) {
    error(null);
    let root;
    if (next === 'structured') {
      try { root = studioParse(draft.raw); }
      catch (failure) {
        error('Unable to open Structured editor. ' + failure.message);
        next = 'advanced';
      }
    }
    structured.setAttribute('aria-pressed', String(next === 'structured'));
    advanced.setAttribute('aria-pressed', String(next === 'advanced'));
    draft.mode = next;
    if (studioDrafts.has(key)) keep();
    workspace.replaceChildren(next === 'structured' ? studioStructured(root, {
      revision, slot, packs, root, confirm: ask,
      changed: () => { draft.raw = JSON.stringify(root, null, 2); keep(); },
      requestedField,
      canChooseVersion: manifest == null && draft.raw === JSON.stringify(studioBlank(root.schemaVersion), null, 2),
      chooseVersion: version => { draft.raw = JSON.stringify(studioBlank(version), null, 2); keep(); show('structured'); },
    }) : studioJson(draft.raw, value => { draft.raw = value; keep(); }));
  }

  const file = h('input', { class: 'input', type: 'file', id: 'studio-import', accept: '.json,application/json',
    onchange: async event => {
      const selected = event.target.files[0];
      event.target.value = '';
      if (!selected) return;
      error(null);
      if (selected.size > studioByteLimit) { error('Choose a manifest of at most 1 MiB.'); return; }
      try {
        const raw = await selected.text();
        if (saving || !file.isConnected) return;
        if (draft.raw !== base && !await ask('Replace the current unstaged manifest with this file?', 'Replace draft', file)) return;
        draft.raw = raw;
        show('advanced');
        keep();
      }
      catch (failure) { error(failure.message); }
    } });

  const formBody = h('fieldset', { class: 'studio-controls stack' },
    slot ? null : studioLabeled('Slot name', 'slot', slotInput),
    h('div', { class: 'row', role: 'group', 'aria-label': 'Manifest editing mode' }, structured, advanced, discard),
    studioLabeled('Load a manifest file', 'import', file), status, alert, dialog, workspace);

  async function stage(remove) {
    if (saving || dialog.firstChild) return;
    if (remove && !await ask('Stage a new revision without ' + slot + '?', 'Stage slot removal', removeSlot)) return;
    const destination = slot ?? draft.slot.trim();
    if (!destination) { error('Enter a slot name.'); slotInput.focus(); return; }
    if (!slot && packs.some(pack => pack.slot === destination)) {
      error('That slot already exists. Open it from the revision to edit its manifest.');
      slotInput.focus();
      return;
    }
    error(null);
    saving = true;
    formBody.disabled = true;
    stageButton.disabled = true;
    removeSlot.disabled = true;
    stageButton.classList.add('busy');
    try {
      const { revision: next } = await api('POST', crfApi + '/revisions',
        { parent: revision, slot: destination, manifest: remove ? null : draft.raw, remove });
      studioClearDraft(key);
      if (editor.isConnected) navigate(crfRevisionLink(next, remove ? null : destination));
      toast('Revision ' + next + ' staged. Validate it before selecting for restart.');
    } catch (failure) {
      error(failure.message);
    } finally {
      saving = formBody.disabled = stageButton.disabled = removeSlot.disabled = false;
      stageButton.classList.remove('busy');
    }
  }
  const stageButton = h('button', { type: 'submit', class: 'btn primary' }, h('i', { class: 'spin' }), 'Stage new revision');
  const removeSlot = studioButton('Remove slot in a new revision', () => stage(true));
  const editor = h('form', { novalidate: true, class: 'stack', onsubmit: event => {
    event.preventDefault();
    stage(false);
  }, onkeydown: event => {
    if (event.key === 'Enter' && event.target.tagName === 'INPUT') event.preventDefault();
  } }, formBody, h('div', { class: 'row' }, stageButton, slot && removeSlot));
  show(requestedField ? 'structured' : draft.mode);
  if (studioReadDraft(key)) keep();
  return card(slot ? 'Edit ' + slot : 'Add a pack', slot && link(crfRevisionLink(revision), { class: 'btn secondary sm' }, 'Add a different slot'),
    body(editor));
}

function studioJson(raw, change) {
  const input = h('textarea', { id: 'studio-json', class: 'input mono', rows: 18, spellcheck: 'false',
    oninput: event => change(event.target.value) });
  input.value = raw;
  return studioLabeled('manifest.json', 'manifest', input);
}

function studioStructured(root, ctx) {
  const sections = studioSchema(root.schemaVersion);
  const fields = h('div', { class: 'studio-section' });
  const cache = new Map();
  const readPack = pack => {
    if (!cache.has(pack.slot)) {
      cache.set(pack.slot, api('GET', crfRevisionApi(ctx.revision) + '/packs/' + encodeURIComponent(pack.slot))
        .then(result => JSON.parse(result.manifest))
        .catch(error => { cache.delete(pack.slot); throw error; }));
    }
    return cache.get(pack.slot);
  };
  const buttons = sections.map((section, index) => studioButton(section.label, () => draw(index), {
    'aria-pressed': 'false', 'aria-controls': 'studio-current-section',
  }));
  fields.id = 'studio-current-section';
  function draw(index) {
    for (const [position, button] of buttons.entries()) button.setAttribute('aria-pressed', String(position === index));
    const panel = studioFields(sections[index].fields, root, { ...ctx, focusPath, readPack }, '');
    fields.replaceChildren(panel);
  }
  function focusPath(path) {
    const prefixes = path.match(/[^.\[\]]+(?:\[\d+\])?/g) ?? [];
    let target;
    for (const [index] of prefixes.entries()) {
      const part = prefixes.slice(0, index + 1).join('.');
      const nodes = fields.querySelectorAll('[data-studio-path="' + CSS.escape(part) + '"]');
      for (const node of nodes) if (node.tagName === 'DETAILS') studioOpenRow(node);
      target = nodes[0] ?? target;
    }
    const control = document.getElementById(studioFieldId(path)) ?? target?.querySelector('input,textarea,select,button,summary');
    if (control) control.focus();
    else target?.scrollIntoView({ block: 'center' });
  }
  const sectionIndex = sections.findIndex(section => section.fields.some(field =>
    ctx.requestedField === field.key || ctx.requestedField?.startsWith(field.key + '[') || ctx.requestedField?.startsWith(field.key + '.')));
  draw(Math.max(sectionIndex, 0));
  const version = ctx.canChooseVersion ? studioSelectInput('Manifest schema', 'schemaVersion',
    Array.from({ length: 8 }, (_, index) => [index + 1, 'Schema ' + (index + 1)]), root.schemaVersion, ctx.chooseVersion)
    : h('p', { class: 'hint' }, 'Manifest schema ' + root.schemaVersion);
  const host = h('div', { class: 'stack' }, version,
    h('div', { class: 'row studio-sections', role: 'group', 'aria-label': 'Pack sections' }, buttons), fields);
  if (sectionIndex >= 0) requestAnimationFrame(() => { if (host.isConnected) focusPath(ctx.requestedField); });
  return host;
}
