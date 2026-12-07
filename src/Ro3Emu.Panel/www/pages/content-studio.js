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

function studioDraftKey(revision, slot) {
  return 'crf-content-studio:' + JSON.stringify([state.session.account, revision, slot]);
}

function studioDraftCount(revision) {
  const prefix = studioDraftKey(revision, null).slice(0, -5);
  const keys = new Set([...studioDrafts.keys()].filter(key => key.startsWith(prefix)));
  try {
    for (let i = 0; i < sessionStorage.length; i++) {
      const key = sessionStorage.key(i);
      if (key?.startsWith(prefix)) keys.add(key);
    }
  } catch { /* storage is unavailable */ }
  return keys.size;
}

function crfEditor(revision, slot, manifest, packs, position) {
  const key = studioDraftKey(revision, slot);
  const base = manifest ?? JSON.stringify(studioBlank(8), null, 2);
  let draft = studioReadDraft(key) ?? { raw: base, slot: slot ?? '', mode: 'structured' };
  let saving = false;
  const status = h('span', { role: 'status', class: 'studio-save-status' });
  const alert = h('p', { role: 'alert', class: 'form-error studio-editor-error', hidden: true });
  const dialog = h('div');
  const workspace = h('div', { class: 'studio-workspace' });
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
      ? 'Draft saved in this tab'
      : 'Tab storage unavailable. Stage before closing.';
    status.dataset.draft = 'true';
  }

  async function ask(message, label, control) {
    if (saving || dialog.firstChild) return false;
    const approved = await confirmBox(dialog, message, label);
    if (control.isConnected) control.focus();
    return approved;
  }

  const structured = studioButton('Structured editor', () => show('structured'), { 'aria-pressed': 'false' });
  const advanced = studioButton('Advanced JSON', () => show('advanced'), { 'aria-pressed': 'false' });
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
    if (studioReadDraft(key)) keep();
    else { status.textContent = slot ? 'Saved revision' : 'New pack'; status.dataset.draft = 'false'; }
    workspace.replaceChildren(next === 'structured' ? structuredWorkspace(root) : advancedWorkspace());
  }

  function structuredWorkspace(root) {
    return studioStructured(root, {
      revision, slot, packs, root, position, confirm: ask,
      changed: () => { draft.raw = JSON.stringify(root, null, 2); keep(); },
      newSlot: slot ? null : studioLabeled('Pack slot', 'slot', slotInput),
      packTools: slot ? removeSlot : null,
      canChooseVersion: manifest == null && draft.raw === JSON.stringify(studioBlank(root.schemaVersion), null, 2),
      chooseVersion: version => { draft.raw = JSON.stringify(studioBlank(version), null, 2); keep(); show('structured'); },
    });
  }

  function advancedWorkspace() {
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
    return h('div', { class: 'studio-advanced' }, studioPackPicker(revision, slot, packs),
      h('section', { class: 'stack studio-advanced-editor', 'aria-label': 'Advanced JSON workspace' },
        h('h2', null, slot ?? 'New pack'),
        slot ? null : studioLabeled('Pack slot', 'slot', slotInput),
        studioJson(draft.raw, value => { draft.raw = value; keep(); }),
        studioLabeled('Import a manifest file', 'import', file)));
  }

  async function stage(remove) {
    if (saving || dialog.firstChild) return;
    if (remove && !await ask('Stage a new revision without ' + slot + '?', 'Stage slot removal', removeSlot)) return;
    const destination = slot ?? draft.slot.trim();
    if (!destination || (!slot && packs.some(pack => pack.slot === destination))) {
      const message = destination ? 'This pack slot already exists. Open it from the pack selector.' : 'Enter a pack slot in Pack settings.';
      if (draft.mode === 'structured') {
        Object.assign(position, { category: 'pack', record: null, field: null });
        show('structured');
      }
      error(message);
      slotInput.focus();
      return;
    }
    error(null);
    saving = formBody.disabled = stageButton.disabled = true;
    stageButton.classList.add('busy');
    try {
      const { revision: next } = await api('POST', crfApi + '/revisions',
        { parent: revision, slot: destination, manifest: remove ? null : draft.raw, remove });
      studioClearDraft(key);
      if (editor.isConnected) navigate(crfRevisionLink(next, remove ? null : destination, remove ? {} :
        { category: position.category, record: position.record }));
      toast('Revision ' + next + ' staged. Validate it before selecting for restart.');
    } catch (failure) {
      error(failure.message);
    } finally {
      saving = formBody.disabled = stageButton.disabled = false;
      stageButton.classList.remove('busy');
    }
  }

  const stageButton = h('button', { type: 'submit', class: 'btn primary' }, h('i', { class: 'spin' }), 'Stage new revision');
  const removeSlot = studioButton('Remove this pack in a new revision', () => stage(true));
  const formBody = h('fieldset', { class: 'studio-controls' }, workspace);
  const editor = h('form', { novalidate: true, class: 'card studio-editor-frame', onsubmit: event => {
    event.preventDefault();
    stage(false);
  }, onkeydown: event => {
    if (event.key === 'Enter' && event.target.tagName === 'INPUT') event.preventDefault();
  } }, h('div', { class: 'studio-editor-toolbar' },
    h('div', { class: 'seg', role: 'group', 'aria-label': 'Manifest editing mode' }, structured, advanced),
    h('span', { class: 'studio-toolbar-revision', 'aria-label': 'Working ' + crfRevisionLabel(revision) }, crfRevisionLabel(revision)),
    h('div', { class: 'studio-save' }, status, discard, stageButton)),
  alert, dialog, formBody);
  show(position.field ? 'structured' : draft.mode);
  return editor;
}

function studioJson(raw, change) {
  const input = h('textarea', { id: 'studio-json', class: 'input mono', rows: 18, spellcheck: 'false',
    oninput: event => change(event.target.value) });
  input.value = raw;
  return studioLabeled('Manifest JSON', 'manifest', input);
}
