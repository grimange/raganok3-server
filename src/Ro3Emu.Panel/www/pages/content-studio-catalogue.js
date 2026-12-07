'use strict';

function studioFinder(field, ctx, path, owner, choose) {
  const panelId = studioFieldId(path) + '-finder';
  const status = h('p', { class: 'hint', role: 'status' });
  const results = h('ul', { class: 'studio-results' });
  let serial = 0;
  let timer;
  const button = studioButton('Find ' + field.label, toggle, { 'aria-expanded': 'false', 'aria-controls': panelId });
  const query = h('input', {
    class: 'input', type: 'search', maxlength: 80, placeholder: 'Name or ID', 'aria-label': 'Search ' + field.label,
    oninput: () => {
      serial++;
      clearTimeout(timer);
      results.replaceChildren();
      status.textContent = 'Searching…';
      timer = setTimeout(search, 200);
    },
  });
  const pane = h('div', { id: panelId, class: 'studio-finder', hidden: true, onkeydown: event => {
    if (event.key === 'Escape') { event.stopPropagation(); close(); button.focus(); }
  } }, query, status, results);
  function close() {
    pane.hidden = true;
    serial++;
    clearTimeout(timer);
    button.setAttribute('aria-expanded', 'false');
  }
  function toggle() {
    if (!pane.hidden) { close(); return; }
    pane.hidden = false;
    button.setAttribute('aria-expanded', 'true');
    query.focus();
    search();
  }
  async function search() {
    const token = ++serial;
    status.textContent = 'Searching…';
    results.replaceChildren();
    try {
      const hits = await studioMatches(field, ctx, owner, query.value.trim());
      if (serial !== token || pane.hidden) return;
      status.textContent = hits.length ? plural(hits.length, 'match', 'matches') + '. Refine by name or exact ID.'
        : 'No matches. You can enter an ID directly.';
      results.replaceChildren(...hits.map(row => h('li', null,
        studioButton(row.name ? row.name + ' · ' + row.id : row.id, () => { close(); choose(row); }))));
    } catch (error) {
      if (serial === token) status.textContent = error.message + ' You can enter an ID directly.';
    }
  }
  return h('div', { class: 'studio-lookup' }, button, pane);
}

async function studioMatches(field, ctx, owner, query) {
  if (field.lookup.startsWith('@')) {
    const rows = await studioAuthoredMatches(field.lookup, ctx);
    const term = query.toLowerCase();
    return rows.filter(row => (row.id + ' ' + (row.name ?? '')).toLowerCase().includes(term)).slice(0, 24);
  }
  const kind = field.bossWave && ctx.rowIndex === 1 && ctx.dungeon?.partySize === 2 ? 'boss' : field.lookup;
  const params = new URLSearchParams({ kind, q: query });
  if (kind === 'interaction') {
    const npc = owner?.npcTemplateId ?? (await studioFindNpc(ctx))?.presentation?.npcTemplateId;
    if (Number.isInteger(npc) && npc > 0 && npc <= 2147483647) params.set('npc', npc);
  }
  return api('GET', crfApi + '/catalogue?' + params);
}

async function studioFindNpc(ctx) {
  const id = ctx.npcOwner?.npcId;
  if (typeof id !== 'string' || !id) return null;
  const [pack, local] = id.includes('/') ? id.split('/') : [ctx.root.id, id];
  if (pack === ctx.root.id) return studioAuthoredEntries(ctx.root, 'npcs').find(row => row.id === local);
  const dependency = studioDeclaredPacks(ctx).find(entry => entry.id === pack);
  return dependency ? studioAuthoredEntries(await ctx.readPack(dependency), 'npcs').find(row => row.id === local) : null;
}

function studioDeclaredPacks(ctx) {
  return ctx.packs.filter(pack => pack.slot !== ctx.slot && Array.isArray(ctx.root.dependencies)
    && ctx.root.dependencies.some(entry => entry?.id === pack.id && entry.schemaVersion === pack.schemaVersion));
}

function studioAuthoredEntries(root, type) {
  if (type === 'quests' && root?.schemaVersion <= 2) return root.quest?.id ? [root.quest] : [];
  return Array.isArray(root?.[type]) ? root[type].filter(row => typeof row?.id === 'string' && row.id) : [];
}

async function studioAuthoredMatches(kind, ctx) {
  if (kind === '@packs') return ctx.packs.filter(pack => pack.slot !== ctx.slot && pack.id && Number.isInteger(pack.schemaVersion))
    .map(pack => ({ id: pack.id, name: pack.slot + ' · schema ' + pack.schemaVersion, version: pack.schemaVersion }));
  const type = kind.slice(1);
  if (kind === '@nodes') return studioAuthoredEntries(ctx.dialogue, type);
  const rows = studioAuthoredEntries(ctx.root, type).map(row => ({ id: row.id, name: row.name ?? row.briefing }));
  const dependencies = await Promise.all(studioDeclaredPacks(ctx).map(async pack =>
    studioAuthoredEntries(await ctx.readPack(pack), type).map(row => ({ id: pack.id + '/' + row.id, name: row.name ?? row.briefing }))));
  return rows.concat(...dependencies);
}
