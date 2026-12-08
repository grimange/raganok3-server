'use strict';

const studioByteLimit = 1024 * 1024;
const studioVersion = value => Number.isInteger(value) && value >= studioSchemaRange.min && value <= studioSchemaRange.max;

function studioParse(raw) {
  const root = JSON.parse(raw);
  if (!studioRecord(root) || !studioVersion(root.schemaVersion))
    throw new Error('Structured editing requires a manifest object with a schema version from 1 to 8.');
  return root;
}

function studioBlank(version) {
  return { schemaVersion: version, ...studioNewObject(studioSchema(version).flatMap(section => section.fields)) };
}

function crfEditor(revision, slot, manifest, packs, position, account, pending, conflict) {
  const key = pending?.key ?? studioDraftKey(account, revision, slot);
  const base = manifest ?? JSON.stringify(studioBlank(8), null, 2);
  const cleanDraft = () => ({ raw: base, slot: slot ?? '', mode: 'structured', base: revision });
  let draft = pending ? { ...pending.value, base: pending.base } : cleanDraft();
  let editingDraft = !!pending;
  const status = h('span', { role: 'status', class: 'studio-save-status' });
  const alert = h('p', { role: 'alert', class: 'form-error studio-editor-error', hidden: true });
  const dialog = h('div');
  const recovery = h('div', { class: 'studio-draft-conflict stack', hidden: true });
  const workspace = h('div', { class: 'studio-workspace' });
  const error = message => { alert.textContent = message ?? ''; alert.hidden = !message; };
  const slotInput = h('input', { class: 'input', id: 'studio-slot', name: 'slot', maxlength: 64, value: draft.slot,
    spellcheck: 'false', oninput: event => { draft.slot = event.target.value; keep(); } });
  const discard = studioButton('Discard local draft', async () => {
    const confirmed = await ask('Discard the unstaged changes in this tab?', 'Discard draft', discard);
    if (!confirmed || studioOperation || !editor.isConnected) return;
    editingDraft = false;
    studioWriteDraft(key, null);
    if (studioPendingDrafts(account).some(entry => entry.slot === slot)) {
      navigate(crfRevisionLink(revision, slot, { new: slot ? null : 1 }), true);
      return;
    }
    if (slot && manifest == null) {
      navigate(crfRevisionLink(revision), true);
      return;
    }
    conflict = false;
    recovery.hidden = true;
    reset();
    show('structured');
    status.textContent = 'Local draft discarded.';
  }, { hidden: !studioReadDraft(key) });

  function reset() {
    draft = cleanDraft();
    slotInput.value = draft.slot;
    discard.hidden = true;
  }

  function keep() {
    editingDraft = true;
    studioWriteDraft(key, { ...draft });
    showDraftStatus();
  }

  function showDraftStatus() {
    discard.hidden = false;
    status.textContent = !studioUnstoredDrafts.has(key)
      ? 'Draft saved in this tab'
      : 'Tab storage unavailable. Stage before closing.';
    status.dataset.draft = 'true';
  }

  async function ask(message, label, control) {
    if (studioOperation || dialog.firstChild) return false;
    const approved = await confirmBox(dialog, message, label);
    if (control.isConnected) control.focus();
    return approved;
  }

  const useBase = studioButton('Use this revision as draft base', async () => {
    const message = 'Keep the draft text and use revision ' + revision + ' as its base? Staging will replace '
      + slot + ' with the draft. Review the saved manifest and merge any changes you want to keep.';
    if (!await ask(message, 'Confirm draft base', useBase) || studioOperation || !editor.isConnected) return;
    conflict = false;
    draft.base = revision;
    keep();
    show(draft.mode);
  });
  const conflictBox = h('section', { class: 'studio-draft-conflict stack', 'aria-label': 'Draft conflict' },
    h('p', { class: 'form-error' }, 'The saved manifest differs from this draft’s base. Review it before staging.'),
    h('details', null, h('summary', null, 'Compare saved manifest'),
      manifest == null ? h('p', null, 'This revision has no saved manifest for ' + slot + '.')
        : h('textarea', { class: 'input mono', rows: 8, readonly: true, 'aria-label': 'Saved manifest in this revision' }, manifest)),
    useBase, pending && link(crfRevisionLink(draft.base, slot, { draft: pending.origin }),
      { class: 'btn secondary sm' }, 'Open draft base revision'));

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
    const stored = studioReadDraft(key);
    if (stored && stored.mode !== next && !studioOperation) keep();
    else if (stored) showDraftStatus();
    else { status.textContent = slot ? 'Saved revision' : 'New pack'; status.dataset.draft = 'false'; }
    conflictBox.hidden = !conflict;
    syncControls();
    workspace.replaceChildren(next === 'structured' ? structuredWorkspace(root) : advancedWorkspace());
  }

  function structuredWorkspace(root) {
    return studioStructured(root, {
      revision, slot, packs, root, position, confirm: ask,
      changed: () => { draft.raw = JSON.stringify(root, null, 2); keep(); },
      newSlot: slot ? null : studioLabeled('Pack slot', 'slot', slotInput),
      packTools: manifest == null ? null : removeSlot,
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
          if (studioOperation || !file.isConnected) return;
          if (draft.raw !== base && !await ask('Replace the current unstaged manifest with this file?', 'Replace draft', file)) return;
          if (studioOperation || !file.isConnected) return;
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

  function stageRefused(failure, remove) {
    if (!editor.isConnected) {
      toast('Unable to stage revision. ' + failure.message);
      return;
    }
    const details = failure.details;
    if (details?.code === 'stale-base') {
      const target = () => editingDraft ? crfRevisionLink(details.latest, slot,
        { draft: pending?.origin ?? revision, new: slot ? null : 1, category: position.category, record: position.record })
        : crfRevisionLink(details.latest);
      const branch = studioButton('Stage as historical branch', async () => {
        const message = 'Create a new latest revision from revision ' + revision
          + '? Changes saved only in later revisions will be excluded.';
        if (await ask(message, 'Confirm historical branch', branch)) await stage(remove, true);
      });
      recovery.replaceChildren(link(target(), { class: 'btn secondary sm',
        onclick: event => { event.currentTarget.href = target(); } }, 'Open latest revision'), branch);
      recovery.hidden = false;
      error(failure.message);
    } else if (!failure.status || failure.status >= 500) {
      error('Staging was not confirmed. Review Revisions before retrying.');
    } else {
      error(failure.message);
    }
  }

  async function stage(remove, allowBranch = false) {
    if (studioOperation || conflict || dialog.firstChild) return;
    if (remove && studioPendingDrafts(account).some(entry => entry.slot === slot)) return;
    if (remove && !allowBranch && !await ask('Stage a new revision without ' + slot + '?', 'Stage slot removal', removeSlot)) return;
    if (studioOperation || !editor.isConnected) return;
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
    recovery.hidden = true;
    const submitted = studioReadDraft(key);
    studioSetOperation(true);
    stageButton.classList.add('busy');
    try {
      const { revision: next } = await api('POST', crfApi + '/revisions',
        { parent: revision, slot: destination, manifest: remove ? null : draft.raw, remove, allowBranch });
      if (!Number.isSafeInteger(next) || next <= revision) throw new Error('No valid staging receipt.');
      if (submitted && studioReadDraft(key) === submitted) studioWriteDraft(key, null);
      if (editor.isConnected) navigate(crfRevisionLink(next, remove ? null : destination, remove ? {} :
        { category: position.category, record: position.record }));
      toast('Revision ' + next + ' staged. Validate it before selecting for restart.');
    } catch (failure) {
      stageRefused(failure, remove);
    } finally {
      studioSetOperation(false);
      stageButton.classList.remove('busy');
    }
  }

  const stageButton = h('button', { type: 'submit', class: 'btn primary' }, h('i', { class: 'spin' }), 'Stage new revision');
  const removeSlot = studioButton('Remove this pack in a new revision', () => stage(true));
  function syncControls() {
    // Another view may finish staging this draft after the operator has navigated back into its editor.
    if (!studioOperation && editingDraft && !studioReadDraft(key)) {
      editingDraft = conflict = false;
      reset();
      show('structured');
      return;
    }
    stageButton.disabled = studioOperation || conflict;
    formBody.disabled = studioOperation;
    removeSlot.disabled = !!slot && studioPendingDrafts(account).some(entry => entry.slot === slot);
    removeSlot.title = removeSlot.disabled ? 'Stage or discard this draft before removing the pack.' : '';
    discard.disabled = studioOperation;
    useBase.disabled = studioOperation;
    structured.disabled = advanced.disabled = studioOperation;
  }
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
  alert, dialog, recovery, conflictBox, formBody);
  studioWatchDrafts(editor, syncControls);
  show(position.field ? 'structured' : draft.mode);
  return editor;
}

function studioJson(raw, change) {
  const input = h('textarea', { id: 'studio-json', class: 'input mono', rows: 18, spellcheck: 'false',
    oninput: event => change(event.target.value) });
  input.value = raw;
  return studioLabeled('Manifest JSON', 'manifest', input);
}
