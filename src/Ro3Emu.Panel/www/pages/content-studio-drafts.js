'use strict';

// The creation revision is part of a draft's stable key, including keys written by older Studio versions.
const studioDraftPrefix = 'crf-content-studio:';
const studioDrafts = new Map();
const studioUnstoredDrafts = new Set();
let studioOperation = false;

window.addEventListener('beforeunload', event => {
  if (!studioUnstoredDrafts.size && !studioOperation) return;
  event.preventDefault();
  event.returnValue = '';
});

function studioDraftKey(account, origin, slot) {
  return studioDraftPrefix + JSON.stringify([account, origin, slot]);
}

function studioReadDraft(key) {
  if (studioDrafts.has(key)) return studioDrafts.get(key);
  try {
    const draft = JSON.parse(sessionStorage.getItem(key));
    if (typeof draft?.raw !== 'string' || typeof draft.slot !== 'string') return null;
    studioDrafts.set(key, draft);
    return draft;
  } catch { return null; }
}

function studioWriteDraft(key, draft) {
  studioDrafts.set(key, draft);
  try {
    if (draft) sessionStorage.setItem(key, JSON.stringify(draft));
    else sessionStorage.removeItem(key);
    studioUnstoredDrafts.delete(key);
  } catch {
    studioUnstoredDrafts.add(key);
  }
  studioRefreshDrafts();
}

function studioPendingDrafts(account) {
  const keys = new Set(studioDrafts.keys());
  try {
    for (let index = 0; index < sessionStorage.length; index++)
      keys.add(sessionStorage.key(index));
  } catch { /* use in-memory drafts */ }
  const drafts = [];
  for (const key of keys) {
    if (!key?.startsWith(studioDraftPrefix)) continue;
    let identity;
    try { identity = JSON.parse(key.slice(studioDraftPrefix.length)); }
    catch { continue; }
    if (!Array.isArray(identity) || identity.length !== 3) continue;
    const [owner, origin, slot] = identity;
    if (owner !== account) continue;
    const value = studioReadDraft(key);
    if (value) drafts.push({ key, origin, slot, value, base: value.base ?? origin });
  }
  return drafts;
}

function studioWatchDrafts(node, update) {
  node.setAttribute('data-studio-drafts', '');
  node.addEventListener('studio-drafts', update);
  update();
}

function studioRefreshDrafts() {
  for (const node of document.querySelectorAll('[data-studio-drafts]'))
    node.dispatchEvent(new Event('studio-drafts'));
}

function studioSetOperation(active) {
  studioOperation = active;
  studioRefreshDrafts();
}

function studioDraftList(drafts, revision, packs) {
  return h('ul', { class: 'studio-pack-review' }, drafts.map(({ origin, slot, value, base }) => {
    const available = !slot || packs.some(pack => pack.slot === slot);
    const target = available ? revision : base;
    return h('li', null, link(crfRevisionLink(target, slot, { draft: origin, new: slot ? null : 1 }),
      null, slot ?? (value.slot.trim() || 'New pack')),
    h('small', null, (slot ? 'Based on revision ' : 'New pack · Started in revision ') + base,
      !available && ' · Slot absent here; open its base revision'));
  }));
}

function studioDraftMenu(account, revision, packs) {
  const summary = h('summary');
  const list = h('div');
  const menu = h('details', { class: 'studio-drafts-menu' }, summary, list);
  studioWatchDrafts(menu, () => {
    const drafts = studioPendingDrafts(account);
    summary.textContent = 'Pending drafts (' + drafts.length + ')';
    list.replaceChildren(drafts.length ? studioDraftList(drafts, revision, packs)
      : h('p', { class: 'hint' }, 'No pending drafts in this tab.'));
  });
  return menu;
}
