'use strict';

registerAdminPage({ id: 'rap2', label: 'RAP 2.0 players', icon: 'users', path: '/admin/rap2',
  pattern: /^\/admin\/rap2(?:\/(\d+))?$/, page: id => rap2Page(id === 'undefined' ? null : id), role: 'admin' });

const rap2Date = new Intl.DateTimeFormat(undefined, {
  month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit', second: '2-digit'
});
function rap2Time(iso) {
  const ms = Date.parse(iso);
  return Number.isFinite(ms) ? h('time', { datetime: iso, title: iso }, rap2Date.format(ms)) : 'Unavailable';
}

const rap2Number = n => n == null ? '—' : num(n);
function rap2Label(label, id, type) {
  return label && label.toLowerCase() !== (type + ' ' + id).toLowerCase() ? label : type + ' name unavailable';
}
function rap2Placement(location) {
  return location ? placement({ ...location, map: rap2Label(location.map, location.mapId, 'Map') }) : 'Unavailable';
}

const rap2Categories = {
  Combat: ['native-hit', 'native-party-hit', 'native-priest-impact', 'native-ranged-impact',
    'native-charge-approach', 'hunt-ended', 'tower-combat-end', 'native-defeat', 'native-revive'],
  Development: ['native-job-advancement', 'native-progress', 'native-job-progress', 'native-quest-delivered',
    'native-gear-equipped']
};
const rap2Category = kind => Object.keys(rap2Categories).find(key => rap2Categories[key].includes(kind)) || 'Travel & party';
const rap2Hit = e => ['native-hit', 'native-party-hit'].includes(e.kind);
const rap2Impact = e => ['native-priest-impact', 'native-ranged-impact'].includes(e.kind);
const rap2Class = s => rap2Label(s.class, s.classId, 'Class');
const rap2RoleName = r => r.sheet?.name || 'Character name unavailable';
const rap2ClassMark = s => {
  const abbreviation = s?.class?.match(/[\p{L}\d]+/gu)?.map(word => word[0]).join('').slice(0, 3);
  return h('span', { class: 'avatar bg-primary-lt text-primary rap2-class-mark', 'aria-hidden': 'true' },
    abbreviation?.length === 1 ? s.class.slice(0, 2).toUpperCase() : abbreviation?.toUpperCase() || icon('user'));
};
function rap2Details(key, label, children) {
  return h('details', { class: 'rap2-details', 'data-key': key },
    h('summary', { 'data-key': 'open-' + key }, label), children);
}
function rap2Evidence(data) {
  return h('pre', null, JSON.stringify(data, null, 2));
}
function rap2Statistic(label, value, glyph, note, tone = 'secondary') {
  return h('div', { class: 'card rap2-stat' }, h('div', { class: 'card-body' },
    h('span', { class: 'avatar avatar-sm bg-' + tone + '-lt text-' + tone, 'aria-hidden': 'true' }, icon(glyph)),
    h('div', null, h('div', { class: 'text-secondary' }, label),
      h('div', { class: 'rap2-stat-value' }, value), note && h('small', { class: 'text-secondary' }, note))));
}
function rap2Badge(row) {
  const tone = row.p && row.fresh ? 'success' : row.status === 'Offline' ? 'secondary' : 'warning';
  return h('span', { class: 'badge bg-' + tone + '-lt' }, row.status);
}

function rap2Page(selected) {
  requireRole('admin');
  setRapNavigation(true);
  const content = h('div', { class: 'rap2-page' });
  const freshness = h('span', { class: 'text-secondary small', role: 'status' }, 'Loading roster…');
  const lifetime = new AbortController();
  let roster, reports, census, sampleStart, lastSheet = -Infinity, pending = false, failed = false, errorMessage;
  let filter = 'All', sending = false, activeTab = 'overview';
  const sections = new Map();
  const activityEvidence = new WeakMap();
  const summary = h('div', { class: 'rap2-population' });
  const rosterHost = h('aside', { class: 'rap2-roster', 'aria-label': 'Character roster' });
  const character = h('div', { class: 'rap2-character' });
  const detailHeader = h('div');
  const panes = {};
  const tabs = [['overview', 'Overview', 'activity'], ['combat', 'Combat', 'sword'],
    ['loadout', 'Skills & Gear', 'box'], ['progression', 'Progression', 'flag'],
    ['activity', 'Activity', 'list'], ['runtime', 'Runtime', 'terminal']];
  const tabList = h('div', { class: 'nav nav-tabs rap2-tabs', role: 'tablist', 'aria-label': 'Character details' },
    tabs.map(([id, label, glyph], i) => {
      panes[id] = h('div', { id: 'rap2-pane-' + id, class: 'tab-pane' + (i ? '' : ' active'),
        role: 'tabpanel', 'aria-labelledby': 'rap2-tab-' + id, tabindex: '0' });
      const button = h('button', { class: 'nav-link' + (i ? '' : ' active'), id: 'rap2-tab-' + id,
        type: 'button', role: 'tab', 'data-bs-toggle': 'tab', 'data-bs-target': '#rap2-pane-' + id,
        'aria-controls': 'rap2-pane-' + id, 'aria-selected': String(!i), tabindex: i ? '-1' : '0' },
        icon(glyph), label);
      button.addEventListener('shown.bs.tab', () => { activeTab = id; render(); });
      return button;
    }));
  const tabbed = h('div', { class: 'rap2-tabbed' }, tabList, h('div', { class: 'tab-content' }, Object.values(panes)));
  const workspace = h('div', { class: 'rap2-workspace', hidden: true }, rosterHost, character);
  character.append(detailHeader, tabbed);
  content.append(h('header', { class: 'rap2-heading' },
    h('div', null, h('h1', { class: 'page-title' }, 'Autonomous Players'),
      h('div', { class: 'text-secondary' }, 'RO3Emu / RAP 2.0')),
    h('div', { class: 'rap2-refresh' }, freshness,
      h('button', { type: 'button', class: 'btn btn-outline-secondary btn-sm',
        onclick: () => { lastSheet = -Infinity; refresh(); } }, icon('refresh'), 'Refresh'))),
  summary, workspace);

  // Refresh only changed sections. Keep focus, expanded evidence and local scroll when a section changes.
  function section(key, values, build, host) {
    const signature = JSON.stringify(values);
    const previous = sections.get(key);
    if (previous?.signature === signature && host.contains(previous.node)) return;
    const node = build();
    if (previous && host.contains(previous.node)) {
      const old = previous.node;
      const focus = document.activeElement;
      const focusKey = old.contains(focus) && (focus.dataset.key || focus.getAttribute('href'));
      const details = [...node.querySelectorAll('details[data-key]')];
      const retainedDetail = oldDetail => {
        const members = activityEvidence.get(oldDetail);
        return details.find(d => d.dataset.key === oldDetail.dataset.key) ||
          (members && details.find(d => activityEvidence.get(d)?.some(key => members.includes(key))));
      };
      // Match a grouped row through its retained events if the first event has rolled out.
      for (const d of old.querySelectorAll('details[open][data-key]')) {
        const retained = retainedDetail(d);
        if (retained) retained.open = true;
      }
      const scrolls = [...old.querySelectorAll('[data-rap2-scroll]')].map(el => [el.dataset.rap2Scroll, el.scrollTop]);
      old.replaceWith(node);
      for (const el of node.querySelectorAll('[data-rap2-scroll]')) {
        el.scrollTop = scrolls.find(([id]) => id === el.dataset.rap2Scroll)?.[1] ?? 0;
      }
      if (focusKey) {
        const replacement = [...node.querySelectorAll('[data-key],a[href]')].find(el =>
          (el.dataset.key || el.getAttribute('href')) === focusKey && !el.disabled);
        const focusedDetail = focus.matches('summary') && focus.parentElement;
        const retainedSummary = focusedDetail && retainedDetail(focusedDetail)?.querySelector('summary');
        (replacement || retainedSummary || node.querySelector('[data-focus-fallback],summary'))?.focus({ preventScroll: true });
      }
    } else host.append(node);
    sections.set(key, { signature, node });
  }
  function clear() {
    sections.clear();
    for (const host of [summary, rosterHost, detailHeader, ...Object.values(panes)]) host.replaceChildren();
    workspace.hidden = true;
  }
  function selectCharacter(id) {
    selected = id;
    history.pushState(null, '', '/admin/rap2/' + id);
    render();
  }

  // Combine the server's sample age with elapsed browser time, independent of the browser wall clock.
  function recent(iso, seconds) {
    if (!iso || !reports) return false;
    const age = Date.parse(reports.now) - Date.parse(iso);
    return age >= 0 && age + performance.now() - sampleStart < seconds * 1000;
  }
  const memberName = id => roster.roles.find(r => r.roleId === id)?.sheet?.name;
  const eventText = e => rap2Event(e, memberName);

  function render() {
    if (!roster) return;
    const censusAge = census?.ageMs;
    const fresh = !failed && Number.isFinite(censusAge) && censusAge >= 0 &&
      censusAge + performance.now() - sampleStart < 5000;
    const rows = roster.roles.map(r => {
      const p = r.sheet && census?.players.find(p => p.name === r.sheet.name && p.account === r.sheet.account);
      const report = reports?.roles.find(s => s.roleId === r.roleId)?.report;
      const active = fresh && p?.state === 'inWorld' && report?.state === 'attached' && recent(report.updatedUtc, 10);
      const latest = report?.events?.at(-1);
      return { ...r, p, report, fresh, active, latest, sampleFresh: active && recent(report?.observed?.utc, 10),
        eventFresh: active && recent(latest?.utc, 10),
        status: !r.sheet ? 'Character unavailable' : !fresh ? (failed || !census?.capturedUtc ? 'Presence unavailable' : 'Stale census') :
          p ? (presence[p.state] || 'Connected') : 'Offline' };
    });
    const unknown = rows.filter(r => !r.sheet).length;
    const current = selected ? rows.find(r => r.roleId === selected) : rows.find(r => r.sheet) || rows[0];
    const censusStatus = fresh ? 'Census fresh' : census?.capturedUtc && !failed ? 'Census stale' : 'Census unavailable';
    const observation = current?.report?.observed ? (current.sampleFresh ? 'Observation current' : 'Last observed') : 'Observation unavailable';
    const status = censusStatus + ' · ' + observation;
    if (freshness.textContent !== status) freshness.textContent = status;
    section('population', [rows.length, rows.filter(r => r.p).length, rows.filter(r => r.status === 'Offline').length,
      census?.capturedUtc, censusStatus, fresh, unknown], () => h('div', { class: 'rap2-population-grid' },
      rap2Statistic('Enrolled participants', num(rows.length), 'users', null, 'primary'),
      rap2Statistic('Online participants', fresh ? num(rows.filter(r => r.p).length) : '—', 'pulse',
        fresh ? null : 'Presence unconfirmed', 'green'),
      rap2Statistic('Offline participants', fresh ? num(rows.filter(r => r.status === 'Offline').length) : '—', 'clock',
        fresh ? unknown > 0 && plural(unknown, 'unavailable character') : 'Presence unconfirmed'),
      rap2Statistic('Latest native census', rap2Time(census?.capturedUtc), 'calendar', censusStatus)), summary);
    workspace.hidden = false;
    section('roster', [current?.roleId, rows.map(r => [r.roleId, r.sheet?.name, r.sheet?.class, r.sheet?.classId,
      r.sheet?.level, r.sheet?.jobLevel, r.status])], () => card('Character roster', null, [
      h('div', { class: 'card-body rap2-mobile-roster' },
        h('label', { class: 'visually-hidden', for: 'rap2-character' }, 'Select character'),
        h('select', { class: 'form-select', id: 'rap2-character', 'data-key': 'character-selector',
          disabled: !rows.length, onchange: e => selectCharacter(e.target.value) },
        !current && h('option', { value: '', selected: true, disabled: true }, rows.length ? 'Select a character' : 'No enrolled characters'),
        rows.map(row => h('option', { value: row.roleId, selected: row.roleId === current?.roleId },
          rap2RoleName(row), row.sheet && ' · ' + rap2Class(row.sheet) + ' · Base ' + rap2Number(row.sheet.level), ' · ' + row.status)))),
      h('nav', { class: 'list-group list-group-flush rap2-roster-list', 'data-rap2-scroll': 'roster',
        'aria-label': 'Enrolled characters' }, rows.length ? rows.map(row => link('/admin/rap2/' + row.roleId, {
          class: 'list-group-item list-group-item-action' + (row.roleId === current?.roleId ? ' bg-primary-lt' : ''),
          'aria-current': row.roleId === current?.roleId ? 'true' : null,
          onclick: e => {
            if (e.button || e.ctrlKey || e.metaKey || e.shiftKey || e.altKey) return;
            e.preventDefault();
            if (row.roleId !== current?.roleId) selectCharacter(row.roleId);
          }
        }, rap2ClassMark(row.sheet), h('span', { class: 'rap2-roster-identity' },
          h('strong', null, rap2RoleName(row)), row.sheet && h('small', { class: 'text-secondary' },
            rap2Class(row.sheet), ' · Base ', rap2Number(row.sheet.level), ' / Job ', rap2Number(row.sheet.jobLevel)),
          rap2Badge(row)))) : body('No characters enrolled.'))
    ]), rosterHost);
    tabbed.hidden = !current?.sheet;
    if (!current?.sheet) {
      section('identity', [current?.roleId, selected, rows.length], () => card('Character workspace', null,
        body(current ? 'The native character sheet is unavailable.' : selected ? 'This character is no longer enrolled.' :
          'No characters are enrolled.')), detailHeader);
      return;
    }
    detail(current);
  }

  function runtimeAction(r) {
    const report = r.report;
    if (!r.active || !report.generation || report.accepted || report.pending) return null;
    return h('button', { type: 'button', 'data-key': 'end-run', class: 'btn btn-outline-danger btn-sm', disabled: sending,
      onclick: async () => {
        if (sending || !window.confirm('End this supervised attachment for ' + r.sheet.name + '?')) return;
        sending = true; render();
        try { await api('POST', '/api/admin/rap2/' + r.roleId + '/stop', { generation: report.generation }); toast('Stop requested.'); }
        catch (e) { toast(e.message); } finally { await refresh(); sending = false; if (!lifetime.signal.aborted) render(); }
      } }, 'End supervised run');
  }
  const attachment = r => !r.report ? 'Unavailable' : r.report.state === 'detached' ? 'Detached' :
    r.active ? 'Attached' : 'Unconfirmed or stale';
  const observation = r => !r.report?.observed ? 'Unavailable' : r.sampleFresh ? 'Current' : 'Last observed';
  function detail(r) {
    const s = r.sheet, report = r.report, seen = report?.observed, events = report?.events || [];
    section('identity', [r.roleId, s.name, s.class, s.level, s.jobLevel, r.status, r.active, report?.generation,
      report?.accepted, report?.pending, sending, activeTab === 'runtime'], () => h('header', { class: 'card rap2-identity' },
      h('div', { class: 'card-body' }, rap2ClassMark(s),
        h('div', { class: 'rap2-identity-copy' }, h('h2', { tabindex: '-1', 'data-focus-fallback': true }, s.name),
          h('div', { class: 'text-secondary' }, rap2Class(s), ' · Base Lv. ', rap2Number(s.level), ' · Job Lv. ', rap2Number(s.jobLevel))),
        rap2Badge(r), activeTab !== 'runtime' && runtimeAction(r))), detailHeader);
    const common = [r.roleId];
    if (activeTab === 'overview') {
      const party = !seen ? 'Unavailable' : seen.team && seen.team !== '0' ?
        ['In a party', seen.leader && seen.leader !== '0' && ' · Leader ' + (seen.leaderName || memberName(seen.leader) || 'name unavailable'),
          seen.peer && seen.peer !== '0' && ' · Partner ' + (seen.peerName || memberName(seen.peer) || 'name unavailable')] : 'No observed party';
      const activity = r.eventFresh ? eventText(r.latest) : 'No current observation';
      section('overview', [...common, seen, r.sampleFresh, r.status, r.fresh && r.p?.location, r.fresh && r.p?.destination, s.map, s.mapId, party, activity,
        attachment(r), report?.intention, report?.accepted, report?.state, events, events.map(eventText)], () =>
        h('div', { class: 'rap2-stack' }, h('div', { class: 'rap2-pair rap2-overview-pair' },
          card('Character Vitals', null, body(h('div', { class: 'rap2-vitals' },
            rap2Vital('HP', seen?.hp, seen?.maxHp, 'green'), rap2Vital('SP', seen?.sp, seen?.maxSp, 'blue')),
          h('p', { class: 'text-secondary small rap2-observation' }, observation(r), seen && [' · ', rap2Time(seen.utc)]))),
          card('Gameplay Status', null, body(facts([
            r.status === 'Offline' ? ['Saved map', rap2Label(s.map, s.mapId, 'Map')] :
              ['Current location', r.fresh ? [rap2Placement(r.p?.location),
                r.p?.destination && h('small', { class: 'd-block text-secondary' }, 'Pending: ', rap2Placement(r.p.destination))] : 'Unavailable'],
            ['Observed activity', activity], ['Runtime intention', report?.intention || 'Unavailable'],
            [r.sampleFresh ? 'Native party' : 'Native party at last observation', party],
            ['Runtime attachment', attachment(r)]
          ])))),
        card('Recent Gameplay Outcomes', h('button', { type: 'button', class: 'btn btn-sm btn-outline-secondary', 'data-key': 'view-activity',
          onclick: () => { tabList.querySelector('#rap2-tab-activity').click(); tabList.querySelector('#rap2-tab-activity').focus(); } },
        'View Activity'), recentOutcomes(events, report))), panes.overview);
    }
    if (activeTab === 'combat') section('combat', [...common, events, events.map(eventText)], () => combat(events, r.roleId), panes.combat);
    if (activeTab === 'loadout') section('loadout', [...common, s.stats, s.equipment, s.skills], () => loadout(s), panes.loadout);
    if (activeTab === 'progression') section('progression', [...common, s.level, s.jobLevel, s.exp, s.jobExp, s.statPoints,
      s.skillPoints, events, events.map(eventText)], () => progression(r, events), panes.progression);
    if (activeTab === 'activity') section('activity', [...common, events, filter, events.map(eventText)], () => activityCard(events, r.roleId), panes.activity);
    if (activeTab === 'runtime') section('runtime', [...common, r.active, r.status, r.sampleFresh, report?.state,
      report?.generation, report?.accepted, report?.pending, report?.updatedUtc, seen, census?.capturedUtc, r.fresh,
      sending, errorMessage], () => runtime(r), panes.runtime);
  }

  function recentOutcomes(events, report) {
    const meaningful = e => rap2Hit(e) || rap2Impact(e) || ['hunt-ended', 'tower-combat-end', 'native-defeat', 'native-revive',
      'native-job-advancement', 'native-progress', 'native-job-progress', 'native-quest-delivered'].includes(e.kind);
    const outcomes = [];
    const seen = new Set();
    if (report?.accepted && report.state === 'detached') outcomes.push(['terminal', 'Supervised attachment ended after stop acknowledgement']);
    for (const e of [...events].reverse().filter(meaningful)) {
      if (outcomes.length === 3) break;
      const group = rap2Hit(e) ? (e.facts?.isDead ? 'defeat' : 'hit') : e.kind;
      if (rap2Hit(e) && !e.facts?.isDead && !e.names?.skillId && !e.names?.target) continue;
      if (seen.has(group)) continue;
      seen.add(group);
      outcomes.push([rap2EventIcon(e), eventText(e), e.utc]);
    }
    return outcomes.length ? h('ul', { class: 'list-group list-group-flush rap2-outcomes' },
      outcomes.map(([glyph, label, time]) => h('li', { class: 'list-group-item' },
        icon(glyph), h('span', null, label), time && rap2Time(time)))) : body('No meaningful outcomes retained for this attachment.');
  }

  function combat(events, roleId) {
    const retained = events.filter(e => rap2Category(e.kind) === 'Combat');
    const skills = new Map();
    let hits = 0, hitDamage = 0, healing = 0, healEffects = 0;
    for (const e of retained) {
      if (!rap2Hit(e) && !rap2Impact(e)) continue;
      const f = e.facts || {}, isHit = rap2Hit(e), field = isHit ? 'skillId' : 'skill', id = f[field];
      const name = rap2Label(e.names?.[field], id, 'Skill');
      const key = id == null ? name : String(id);
      const skill = skills.get(key) || { id, name, hits: 0, damage: 0, effectDamage: 0, healing: 0 };
      if (e.names?.[field]) skill.name = name;
      if (isHit) {
        const damage = Number(f.damage) || 0;
        hits++; hitDamage += damage;
        skill.hits++; skill.damage += damage;
      } else for (const effect of f.effects || []) {
        const amount = Number(effect.amount) || 0;
        if (effect.type === 'Heal') { healing += amount; healEffects++; skill.healing += amount; }
        if (effect.type === 'Damage' || effect.type === 'DamageShare') skill.effectDamage += amount;
      }
      skills.set(key, skill);
    }
    return h('div', { class: 'rap2-stack' },
      h('p', { class: 'text-secondary small m-0' }, 'Scope: ', plural(retained.length, 'retained combat observation'),
        ' from the reported attachment. These are partial observations.'),
      h('div', { class: 'rap2-combat-stats' },
        rap2Statistic('Recorded hits', hits ? num(hits) : '—', 'sword', 'Character and party hit records', 'primary'),
        rap2Statistic('Recorded hit damage', hits ? num(hitDamage) : '—', 'activity', 'Damage in those hit records'),
        rap2Statistic('Observed effective healing', healEffects ? num(healing) : '—', 'pulse', 'Native HP recovery effects', 'green')),
      card('Observed Skill Breakdown', null, skills.size ? h('div', null,
        h('p', { class: 'text-secondary small px-3 py-2 m-0' }, 'Hit and effect damage come from distinct observations and can overlap.'),
        h('div', { class: 'table-responsive' }, h('table', { class: 'table table-vcenter rap2-skill-table' },
          h('thead', null, h('tr', null, ['Skill', 'Hits', 'Hit damage', 'Effect damage', 'Healing'].map((label, i) =>
            h('th', { scope: 'col', class: i ? 'text-end' : null }, label)))),
          h('tbody', null, [...skills.values()].map(k => h('tr', null,
            h('th', { scope: 'row' }, k.name, k.id != null && rap2Details('skill-' + k.id, 'Native ID', String(k.id))),
            [k.hits, k.damage, k.effectDamage, k.healing].map(n => h('td', { class: 'text-end' }, rap2Number(n || null))))))))) :
        body('No retained skill effects or hit records.')),
      card('Recent Combat Outcomes', null, retained.length ? feed([...retained].slice(-8), 'combat', roleId) :
        body('No retained combat observations.')));
  }

  function loadout(s) {
    const names = { STR: 'STRENGTH', AGI: 'AGILITY', VIT: 'VITALITY', INT: 'INTELLIGENCE', DEX: 'DEXTERITY', LUK: 'LUCK' };
    const stats = new Map(s.stats.map(stat => [stat.name.toUpperCase(), stat.value]));
    return h('div', { class: 'rap2-stack' }, card('Attributes', null, body(
      h('dl', { class: 'rap2-attributes' }, Object.entries(names).map(([short, full]) => h('div', null,
        h('dt', { title: full }, short), h('dd', null, rap2Number(stats.get(short) ?? stats.get(full)))))))),
    h('div', { class: 'rap2-pair' }, card('Equipment', null, s.equipment.length ? h('ul', {
      class: 'list-group list-group-flush rap2-equipment' }, s.equipment.map(e => h('li', { class: 'list-group-item' },
      h('span', { class: 'avatar avatar-sm bg-secondary-lt text-secondary' }, icon('box')),
      h('div', null, h('strong', null, rap2Label(e.name, e.itemId, 'Item')),
        h('small', { class: 'text-secondary' }, rap2Label(e.slot, e.grid, 'Slot'),
          e.refine > 0 && ' · +' + e.refine + ' refinement', e.strengthen > 0 && ' · +' + e.strengthen + ' enhancement'),
        rap2Details('equipment-' + e.grid, 'Native IDs', 'Item ' + (e.itemId ?? 'unavailable') + ' · Slot ' + (e.grid ?? 'unavailable')))))) :
      body('No equipment on the native sheet.')),
    card('Learned Skills', null, s.skills.length ? h('ul', { class: 'rap2-skills' },
      s.skills.map(k => h('li', null, h('span', null, rap2Label(k.name, k.id, 'Skill'),
        k.id != null && rap2Details('learned-' + k.id, 'Native ID', String(k.id))),
      h('span', { class: 'badge bg-secondary-lt' }, 'Rank ', rap2Number(k.level))))) : body('No learned skills on the native sheet.'))));
  }

  function progression(r, events) {
    const s = r.sheet, development = events.filter(e => ['native-progress', 'native-job-progress', 'native-job-advancement',
      'native-quest-delivered'].includes(e.kind));
    return h('div', { class: 'rap2-stack' },
      card('Native Progression', link('/characters/' + r.roleId, { class: 'btn btn-sm btn-outline-secondary' }, 'Full character sheet'),
        body(facts([['Base level', rap2Number(s.level)], ['Base EXP', rap2Number(s.exp)],
          ['Job level', rap2Number(s.jobLevel)], ['Job EXP', rap2Number(s.jobExp)], ['Available stat points', rap2Number(s.statPoints)],
          ...(s.skillPoints != null ? [['Available skill points', rap2Number(s.skillPoints)]] : [])]))),
      card('Recent Advancement & Quest Progress', null, development.length ? feed(development, 'progression', r.roleId) :
        body('No retained native advancement or quest observations.')));
  }

  function activityCard(events, roleId) {
    const filtered = events.filter(e => filter === 'All' || rap2Category(e.kind) === filter);
    return card('Recent Activity', null, [
      h('div', { class: 'rap2-controls' }, h('span', { class: 'text-secondary small' },
        num(filtered.length), ' of ', plural(events.length, 'retained event')),
      h('div', { class: 'btn-list', role: 'group', 'aria-label': 'Activity filter' }, ['All', ...Object.keys(rap2Categories), 'Travel & party'].map(label =>
        h('button', { type: 'button', class: 'btn btn-sm ' + (filter === label ? 'btn-primary' : 'btn-outline-secondary'),
          'data-key': 'filter-' + label, 'aria-pressed': String(filter === label),
          onclick: () => { filter = label; render(); } }, label)))),
      filtered.length ? feed(filtered, 'activity', roleId, filter === 'All') :
        body(events.length ? 'No retained events match this filter.' : 'No retained observations for this attachment.')
    ]);
  }

  function feed(events, id, roleId, groupHits = true) {
    const groups = [];
    for (const e of events) {
      const last = groups.at(-1);
      const previous = last?.at(-1), f = e.facts || {}, p = previous?.facts;
      if (groupHits && rap2Hit(e) && previous?.kind === e.kind && p?.source != null && p.target != null &&
        p.skillId != null && !p.isDead && !f.isDead && p.source === f.source && p.target === f.target && p.skillId === f.skillId &&
        (previous.names?.target || '') === (e.names?.target || '') &&
        Date.parse(e.utc) - Date.parse(previous.utc) >= 0 && Date.parse(e.utc) - Date.parse(last[0].utc) <= 10000) last.push(e);
      else groups.push([e]);
    }
    return h('ol', { class: 'rap2-feed list-group list-group-flush', 'data-rap2-scroll': id }, groups.reverse().map(group => {
      const e = group[0];
      const keys = group.map(event => roleId + '-' + event.utc + '-' + event.kind + '-' + JSON.stringify(event.facts));
      const text = group.length === 1 ? eventText(e) : rap2Event({ ...e, facts: { ...e.facts,
        damage: group.reduce((sum, row) => sum + (Number(row.facts.damage) || 0), 0) } }, memberName) +
        ' · ' + plural(group.length, 'recorded hit');
      const details = rap2Details(id + '-' + keys[0],
        [icon(rap2EventIcon(e)), h('span', null, text), rap2Time(group.at(-1).utc)],
        h('div', { class: 'rap2-evidence' }, h('div', { class: 'text-secondary small' }, 'Native evidence'),
          rap2Evidence(group.length === 1 ? e : group)));
      activityEvidence.set(details, keys);
      return h('li', { class: 'list-group-item p-0' }, details);
    }));
  }

  function runtime(r) {
    const report = r.report, seen = report?.observed;
    return card('Runtime Controls', null, body(facts([
      ['Attachment', attachment(r)], ['Runtime report', rap2Time(report?.updatedUtc)],
      ['Native observation', [observation(r), seen && [' · ', rap2Time(seen.utc)]]],
      ['Native census', [r.fresh ? 'Fresh' : 'Stale or unavailable', ' · ', rap2Time(census?.capturedUtc)]],
      ['Native presence', r.status],
      ['Stop request', report?.pending ? 'Requested · awaiting runtime acknowledgement' :
        report?.accepted ? 'Acknowledged by the runtime' : report ? 'None reported' : 'Unavailable'],
      ...(errorMessage ? [['Latest refresh error', errorMessage]] : [])
    ]), runtimeAction(r) || h('p', { class: 'text-secondary m-0' }, report?.pending || report?.accepted ?
      'Stop request and acknowledgement are reported separately from native presence.' :
      'No delegated control is available for this attachment.'),
    rap2Details('runtime-identifiers', 'Technical details', rap2Evidence({ roleId: r.roleId,
      classId: r.sheet.classId, mapId: r.sheet.mapId, state: report?.state, generation: report?.generation,
      pending: report?.pending, accepted: report?.accepted, observed: seen }))));
  }
  async function read(path) {
    const response = await fetch(path, { credentials: 'same-origin', cache: 'no-store',
      signal: AbortSignal.any([lifetime.signal, AbortSignal.timeout(5000)]) });
    if (!response.ok) {
      const error = await response.json();
      throw new ApiError(error.error || 'Panel data unavailable.', response.status);
    }
    return response.json();
  }
  async function refresh() {
    if (pending || lifetime.signal.aborted) return;
    pending = true;
    const started = performance.now();
    try {
      const reload = !roster || started - lastSheet >= 30000;
      const [sheets, observations, native] = await Promise.all([
        reload ? read('/api/admin/rap2') : roster, read('/api/admin/rap2/observations'), read('/api/online')
      ]);
      if (lifetime.signal.aborted) return;
      // A change to enrollment invalidates the old overview immediately.
      const enrollment = sheets.roles.map(r => r.roleId).join();
      if (enrollment !== observations.roles.map(r => r.roleId).join()) {
        roster = null; clear(); freshness.textContent = 'Roster changed · refreshing'; return;
      }
      if (reload) lastSheet = started;
      roster = sheets; reports = observations; census = native; sampleStart = started; failed = false; errorMessage = null; render();
    } catch (e) {
      if (lifetime.signal.aborted) return;
      failed = true; errorMessage = e.message;
      if (e.status === 401 || e.status === 403 || e.status === 503) { roster = null; clear(); }
      if (roster) render(); else freshness.textContent = e.message;
    } finally { pending = false; }
  }
  const polling = setInterval(refresh, 2500), aging = setInterval(render, 1000);
  stopOnline = () => { clearInterval(polling); clearInterval(aging); lifetime.abort(); };
  refresh();
  return content;
}

function rap2Vital(label, value, max, tone) {
  const filled = value != null && max > 0;
  return h('div', { class: 'rap2-vital' },
    h('div', null, h('strong', null, label), h('span', null, value == null && max == null ?
      'Unavailable' : rap2Number(value) + ' / ' + rap2Number(max))),
    filled && h('progress', { class: 'progress text-' + tone, value, max, 'aria-label': label }));
}

function rap2EventIcon(event) {
  if (rap2Category(event.kind) === 'Development') return 'flag';
  if (rap2Category(event.kind) !== 'Combat') return event.kind === 'native-party-membership' ? 'users' : 'map';
  return event.facts?.effects?.some(e => e.type === 'Heal') || event.kind === 'native-revive' ? 'pulse' : 'sword';
}

function rap2Event(event, memberName) {
  const f = event.facts || {}, names = event.names || {};
  const named = (field, type) => rap2Label(names[field], f[field], type);
  const entity = field => names[field] || memberName(f[field]) || (field === 'target' || field === 'id' ? 'Target name unavailable' : 'Character name unavailable');
  const skill = field => named(field, 'Skill');
  switch (event.kind) {
    case 'native-hit':
    case 'native-party-hit':
      return (event.kind === 'native-hit' ? '' : 'Party · ') +
        skill('skillId') + ' dealt ' + rap2Number(f.damage) + ' damage to ' + entity('target') +
        (f.isDead ? ' · target defeated' : '');
    case 'native-party-membership':
      return f.team && f.team !== '0' ? 'Observed in a party' +
        (f.leader && f.leader !== '0' ? ' · Leader ' + entity('leader') : '') +
        (f.peer && f.peer !== '0' ? ' · Partner ' + entity('peer') : '') : 'No observed party';
    case 'native-priest-impact':
    case 'native-ranged-impact':
      return skill('skill') + ' · ' + (f.effects || []).map(e => {
        const who = e.recipientName || memberName(e.recipient) || 'Target name unavailable';
        const amount = rap2Number(e.amount);
        switch (e.type) {
          case 'Heal': return amount + ' healing on ' + who;
          case 'HealMana': return amount + ' SP recovery on ' + who;
          case 'Damage': case 'DamageShare': return amount + ' damage to ' + who;
          default: return amount + ' ' + (e.type || 'effect') + ' on ' + who;
        }
      }).join(', ');
    case 'native-progress':
      return (f.full ? 'Base progression synchronized' : 'Base progression changed') + ' · Lv. ' + rap2Number(f.level) + ' · ' + rap2Number(f.exp) + ' XP';
    case 'native-job-progress':
      return (f.full ? 'Job progression synchronized' : 'Job progression changed') + (f.career ? ' · ' + named('career','Job') : '') + ' · Job Lv. ' + rap2Number(f.jobLevel) + ' · ' + rap2Number(f.jobExp) + ' XP';
    case 'native-charge-approach': return 'Approached ' + entity('target') + ' for ' + skill('skill');
    case 'hunt-ended':
      return (f.defeated ? entity('id') + ' defeated' : 'Hunt ended · ' + entity('id')) +
        (f.defeated && f.killer && f.killer !== '0' ? ' by ' + entity('killer') : '') +
        ' · ' + (f.settled ? 'Hunt settled' : 'No settlement recorded');
    case 'tower-combat-end': return 'Tower layer ' + rap2Number(f.layer) + ' · ' +
      (f.result !== 0 ? 'Settlement did not succeed' : f.climTowerResult ? 'Victory' : 'Loss');
    case 'native-revive': return (f.alive ? 'Alive after revival' : 'Down after revival attempt') + ' · ' + named('scene','Map');
    case 'native-defeat':
      return 'Defeated on ' + named('scene','Map') + (f.attacker ? ' by ' + named('attacker','Monster') : '') +
        ' · ' + skill('skillId') + ' dealt ' + rap2Number(f.damage) + ' damage';
    case 'native-gear-equipped': return 'Equipped ' + named('entry','Item') + ' · ' + named('slot','Slot');
    case 'native-job-advancement': return 'Advanced from ' + named('from','Job') + ' to ' + named('to','Job');
    case 'native-quest-delivered': return (f.full ? 'Quest state synchronized' : 'Quest delivery recorded') + ' · ' +
      named('task','Quest') + ' · Count ' + rap2Number(f.count);
    case 'native-kafra-travel':
    case 'native-field-portal': return (f.result === 0 ? 'Travel accepted' : 'Travel did not succeed') +
      ' · ' + named('scene','Map') + ' → ' + named('next','Map');
    default: return 'Participant observation';
  }
}
