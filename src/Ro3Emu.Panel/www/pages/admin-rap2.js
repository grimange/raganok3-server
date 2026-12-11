'use strict';

registerAdminPage({ id: 'rap2', label: 'RAP 2.0 players', icon: 'users', path: '/admin/rap2',
  pattern: /^\/admin\/rap2(?:\/(\d+))?$/, page: rap2Page, role: 'admin' });

const rap2Date = new Intl.DateTimeFormat(undefined, {
  month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit', second: '2-digit'
});
function rap2Time(iso) {
  const ms = Date.parse(iso);
  return Number.isFinite(ms) ? h('time', { datetime: iso, title: iso }, rap2Date.format(ms)) : 'Unavailable';
}

const rap2Number = n => n == null ? '—' : num(n);
function rap2Label(label, id, type) {
  if (label && label !== type + ' ' + id) return label;
  return id == null ? type + ' unavailable' : 'Unresolved ' + type.toLowerCase() + ' #' + id;
}
function rap2Placement(location) {
  return location ? placement({ ...location, map: rap2Label(location.map, location.mapId, 'Map') }) : placement(location);
}

function rap2Category(kind) {
  if (['native-hit', 'native-party-hit', 'native-priest-impact', 'native-ranged-impact', 'native-charge-approach',
    'hunt-ended', 'tower-combat-end', 'native-defeat', 'native-revive'].includes(kind)) return 'Combat';
  if (['native-job-advancement', 'native-progress', 'native-job-progress', 'native-quest-delivered',
    'native-gear-equipped'].includes(kind)) return 'Development';
  return 'Travel & party';
}

function rap2Page(selected) {
  requireRole('admin');
  const content = h('div', { class: 'rap2-page vstack gap-3' }), status = h('span', { role: 'status' }, 'Loading roster…');
  const lifetime = new AbortController();
  let roster, reports, census, sampleStart, lastSheet = -Infinity, pending = false, failed = false;
  let filter = 'All', sending = false;
  const sections = new Map();
  let workspace;

  function characterWorkspace() {
    const roster = h('aside', { class: 'g-col-12 g-col-xl-3' });
    const details = h('div', { class: 'g-col-12 g-col-xl-9 vstack gap-3' });
    const tabs = [['overview', 'Overview', 'activity'], ['loadout', 'Skills & gear', 'sword'], ['sheet', 'Native sheet', 'report']];
    const panes = {};
    const tabList = h('div', { class: 'nav nav-tabs card-header-tabs', role: 'tablist', 'aria-label': 'Character details' },
      tabs.map(([id, label, glyph], i) => {
        const active = i === 0;
        panes[id] = h('div', { id: 'rap2-pane-' + id, class: 'tab-pane' + (active ? ' active' : ''),
          role: 'tabpanel', 'aria-labelledby': 'rap2-tab-' + id, tabindex: '0' }, h('div', { class: 'vstack gap-3' }));
        return h('button', { class: 'nav-link' + (active ? ' active' : ''), id: 'rap2-tab-' + id,
          type: 'button', role: 'tab', 'data-bs-toggle': 'tab', 'data-bs-target': '#rap2-pane-' + id,
          'aria-controls': 'rap2-pane-' + id, 'aria-selected': String(active), tabindex: active ? null : '-1' },
        icon(glyph), label);
      }));
    const header = h('div', { class: 'vstack gap-3' });
    const activity = h('div', { class: 'g-col-12 g-col-xl-8' });
    const management = h('div', { class: 'g-col-12 g-col-xl-4 order-first order-xl-last rap2-management' });
    panes.overview.firstChild.append(h('div', { class: 'grid align-items-start' }, activity, management));
    const tabbed = h('div', { class: 'vstack gap-3' },
      h('div', { class: 'card' }, h('div', { class: 'card-header' }, tabList)),
      h('div', { class: 'tab-content' }, Object.values(panes)));
    details.append(header, tabbed);
    content.append(h('div', { class: 'grid align-items-start' }, roster, details));
    return { roster, header, tabbed, activity, management, loadout: panes.loadout.firstChild, sheet: panes.sheet.firstChild };
  }

  // Poll each source at its own cadence. Keep an unchanged card and its interaction state in the DOM.
  function section(key, values, build, host = content) {
    const signature = JSON.stringify(values);
    const previous = sections.get(key);
    if (previous?.signature === signature && content.contains(previous.node)) return;
    const node = build();
    if (previous && content.contains(previous.node)) {
      const old = previous.node;
      const focus = document.activeElement;
      const focusKey = old.contains(focus) && (focus.dataset.key || focus.getAttribute('href'));
      const open = new Set([...old.querySelectorAll('details[open]')].map(d => d.dataset.key));
      for (const d of node.querySelectorAll('details')) d.open = open.has(d.dataset.key);
      const scrollTop = old.querySelector('.rap2-feed')?.scrollTop;
      old.replaceWith(node);
      const newScroll = node.querySelector('.rap2-feed');
      if (scrollTop != null && newScroll) newScroll.scrollTop = scrollTop;
      if (focusKey) [...node.querySelectorAll('[data-key],a[href]')].find(el =>
        (el.dataset.key || el.getAttribute('href')) === focusKey)?.focus({ preventScroll: true });
    } else host.append(node);
    sections.set(key, { signature, node });
  }

  function clear() {
    sections.clear();
    workspace = null;
    content.replaceChildren();
  }

  // Combine the server's sample age with elapsed browser time, independent of the browser wall clock.
  function recent(iso, seconds) {
    if (!iso || !reports) return false;
    const age = Date.parse(reports.now) - Date.parse(iso);
    return age >= 0 && age + performance.now() - sampleStart < seconds * 1000;
  }

  function badge(row) {
    const tone = row.status === 'In world' ? 'success' : row.status === 'Offline' ? 'secondary' : 'warning';
    return h('span', { class: 'badge bg-' + tone + '-lt' }, row.status);
  }
  const roleName = r => r.sheet?.name || 'Unresolved character #' + r.roleId;
  const roleLink = r => link('/admin/rap2/' + r.roleId, { class: 'text-link' }, roleName(r));
  const memberName = id => roster.roles.find(r => r.roleId === id)?.sheet?.name;
  const member = id => memberName(id) || 'Unresolved character #' + id;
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
      return { ...r, p, report, active, latest, sampleFresh: active && recent(report?.observed?.utc, 10),
        eventFresh: active && recent(latest?.utc, 10),
        status: !r.sheet ? 'Character unavailable' : !fresh ? (failed || !census?.capturedUtc ? 'Presence unavailable' : 'Stale census') :
          p ? (presence[p.state] || 'Connected') : 'Offline' };
    });
    const summary = (fresh ? rows.filter(r => r.p).length + ' on native roster' :
      failed ? 'Live sources unavailable' : 'Census stale or unavailable') + ' · ' + rows.length + ' enrolled';
    if (status.textContent !== summary) status.textContent = summary;
    const current = rows.find(r => r.roleId === selected);
    // A native sheet can disappear or return, even when the enrolled IDs did not change.
    const viewKind = current ? (current.sheet ? 'detail' : 'unavailable') : 'overview';
    if (content.dataset.kind !== viewKind) { clear(); content.dataset.kind = viewKind; }
    if (!current) {
      if (selected && selected !== 'undefined') {
        section('missing', [selected], () => card('Character unavailable', link('/admin/rap2', {class:'more'}, 'Roster'),
          body('That role is no longer enrolled.')));
        return;
      }
      section('roster', rows.map(r => [r.roleId, r.sheet, r.status, fresh && r.p?.location, r.eventFresh && eventText(r.latest)]),
        () => card('Enrolled players', null, rows.length ? table([
          { label: 'Character', value: r => [roleLink(r), h('span', { class: 'sub' }, r.sheet ? rap2Label(r.sheet.class, r.sheet.classId, 'Class') : 'Unavailable',
            r.sheet && ' · Lv. ' + num(r.sheet.level) + ' / Job ' + num(r.sheet.jobLevel))] },
          { label: 'Presence', value: badge }, { label: 'Actual location', value: r => fresh && r.p ? rap2Placement(r.p.location) : '—' },
          { label: 'Observed activity', wrap: true, value: r => r.eventFresh ? eventText(r.latest) : 'No current observation' }
        ], rows) : body('No roles are enrolled.')));
    } else detail(current, rows, fresh);
    section('census', [census?.capturedUtc, failed], () => h('p', { class: 'rap2-note' }, 'Native census · ', rap2Time(census?.capturedUtc)));
  }

  function detail(r, rows, fresh) {
    const s = r.sheet, report = r.report, seen = report?.observed;
    workspace ??= characterWorkspace();
    workspace.tabbed.hidden = !s;
    section('navigation', rows.map(row => [row.roleId, roleName(row), row.status]), () =>
      card('Characters', link('/admin/rap2', { class: 'more' }, 'All'), [
        h('div', { class: 'card-body d-xl-none' }, h('label', { class: 'visually-hidden', for: 'rap2-character' }, 'Select character'),
          h('select', { class: 'form-select', id: 'rap2-character', 'data-key': 'character-selector',
            onchange: e => navigate('/admin/rap2/' + e.target.value) },
          rows.map(row => h('option', { value: row.roleId, selected: row.roleId === selected }, roleName(row))))),
        h('nav', { class: 'list-group list-group-flush d-none d-xl-flex', 'aria-label': 'Enrolled characters' },
          rows.map(row => link('/admin/rap2/' + row.roleId, {
            class: 'list-group-item list-group-item-action' + (row.roleId === selected ? ' bg-primary-lt' : ''),
            'aria-current': row.roleId === selected ? 'page' : null
          }, h('div', { class: 'fw-semibold' }, roleName(row)), h('div', { class: 'text-secondary small' }, row.status))))
      ]), workspace.roster);
    if (!s) {
      section('character', [null], () => card(roleName(r), badge(r), body('Native character sheet unavailable.')), workspace.header);
      return;
    }
    const party = !seen ? 'Unavailable' : seen.team && seen.team !== '0' ? 'Party ' + seen.team +
      (seen.leader ? ' · Leader ' + (seen.leaderName || member(seen.leader)) : '') + (seen.peer ? ' · Partner ' + (seen.peerName || member(seen.peer)) : '') : 'No observed party';
    function vital(label, value, max) {
      return h('div', { class: 'rap2-vital' }, h('span', { class: 'label' }, label), h('strong', null,
        value == null && max == null ? 'Unavailable' : rap2Number(value) + ' / ' + rap2Number(max)),
        value != null && max > 0 && h('progress', { class: label.toLowerCase(), value, max, 'aria-hidden': 'true' }));
    }
    const activity = r.eventFresh ? eventText(r.latest) : 'No current observation';
    section('character', [roleName(r), s.class, s.level, s.jobLevel, r.status, fresh && r.p, seen, party, activity, r.sampleFresh, report?.intention],
      () => card(h('span', { class: 'rap2-character-name' }, s.name), badge(r), h('div', { class: 'rap2-inspection' },
        h('div', { class: 'card-body' }, h('p', { class: 'rap2-class' }, rap2Label(s.class, s.classId, 'Class'),
          ' · Base Lv. ', num(s.level), ' · Job Lv. ', num(s.jobLevel)),
          facts([['Actual location', fresh && r.p ? rap2Placement(r.p.location) : 'Unavailable'],
            ...(fresh && r.p?.destination ? [['Pending destination', rap2Placement(r.p.destination)]] : []),
            ['Observed activity', activity], ['Runtime intention', report?.intention || 'Unavailable']])),
        h('div', { class: 'rap2-sample' }, h('div', { class:'rap2-sample-head' },
          h('span', { class: 'label' }, seen ? (r.sampleFresh ? 'Current sample' : 'Last observed sample') : 'Sample unavailable'),
          seen && rap2Time(seen.utc)),
          h('div', { class: 'rap2-vitals' }, vital('HP', seen?.hp, seen?.maxHp), vital('SP', seen?.sp, seen?.maxSp)),
          h('p', { class: 'rap2-party' }, h('span', { class: 'label' }, 'Party at sample'), party),
          seen && h('details', { class: 'rap2-sample-detail', 'data-key': 'sample' },
            h('summary', { 'data-key': 'show-sample' }, 'Inspect sample'),
            facts([['Observed map', rap2Label(seen.names?.scene, seen.scene, 'Map')],
              ['Observed class', rap2Label(seen.names?.career, seen.career, 'Class')],
              ['Main hand', rap2Label(seen.names?.mainHand, seen.mainHand, 'Item')]]),
            h('pre', null, JSON.stringify(seen, null, 2)))))), workspace.header);
    const events = report?.events || [];
    section('loadout', [s.equipment, s.skills], () => h('div', { class: 'rap2-pair' },
      card('Learned skills', mono(num(s.skills.length)), loadout(s.skills, k => [rap2Label(k.name, k.id, 'Skill'), 'Rank ' + num(k.level), k.id])),
      card('Equipment', mono(num(s.equipment.length)), loadout(s.equipment, e => [rap2Label(e.name, e.itemId, 'Item'),
        [rap2Label(e.slot, e.grid, 'Slot'), e.strengthen ? '+' + e.strengthen + ' strengthen' : '', e.refine ? '+' + e.refine + ' refine' : ''].filter(Boolean).join(' · '), e.itemId]))), workspace.loadout);
    section('sheet', [s, r.roleId, roster.capturedUtc, seen?.team, seen?.leader, seen?.peer], () => card('Native character sheet',
      link('/characters/' + r.roleId, { class: 'more' }, 'Full sheet'), body(facts([
        ['Sheet read', [s.live ? 'Live session · ' : 'Saved character · ', rap2Time(roster.capturedUtc)]],
        ['Map at read', rap2Label(s.map, s.mapId, 'Map')], ['Base XP', rap2Number(s.exp)], ['Job XP', rap2Number(s.jobExp)],
        ['Stat points', rap2Number(s.statPoints)], ['Attributes', s.stats.map(x => x.name + ' ' + x.value).join(' · ') || 'None reported'],
        ['Identifiers', h('details', { 'data-key':'sheet-ids' }, h('summary', { 'data-key':'show-sheet-ids' }, 'Inspect native IDs'),
          facts([['Character', r.roleId], ['Class', s.classId ?? 'Unavailable'], ['Map', s.mapId ?? 'Unavailable'],
            ...(seen?.team ? [['Observed party', seen.team], ['Leader', seen.leader ?? 'Unavailable'], ['Partner', seen.peer ?? 'Unavailable']] : []),
            ...s.skills.map(k => [k.name, k.id ?? 'Unavailable']),
            ...s.equipment.map(e => [e.name, 'Item ' + (e.itemId ?? 'unavailable') + ' · Slot ' + (e.grid ?? 'unavailable')])]))]
      ]))), workspace.sheet);
    section('activity', [events, filter, events.map(eventText)], () => activityCard(events), workspace.activity);
    section('management', [r.active, report?.state, report?.generation, report?.accepted, report?.pending, report?.updatedUtc, sending], () =>
      card('Runtime controls', null, body(facts([['Attachment', !report ? 'Unavailable' : r.active ? 'Current' :
        report.state === 'detached' ? 'Detached' : 'Unconfirmed or stale'], ['Runtime report', rap2Time(report?.updatedUtc)]]),
        report?.accepted ? 'The runtime acknowledged the stop request.' : report?.pending ? 'Stop requested · awaiting runtime acknowledgement.' :
        r.active && report.generation ? h('button', { type: 'button', 'data-key':'end-run', class: 'btn btn-outline-danger btn-sm mt-2', disabled: sending,
          onclick: async () => {
            if (sending || !window.confirm('End this supervised attachment for ' + s.name + '?')) return;
            sending = true; render();
            try { await api('POST', '/api/admin/rap2/' + r.roleId + '/stop', { generation: report.generation }); toast('Stop requested.'); }
            catch (e) { toast(e.message); } finally { await refresh(); sending = false; if (!lifetime.signal.aborted) render(); }
          } }, 'End supervised run') : 'No delegated control is available for this attachment.')), workspace.management);
  }

  function loadout(items, describe) {
    return items.length ? h('ul', { class:'rap2-loadout list-group list-group-flush' }, items.map(item => {
      const [name, detail, id] = describe(item);
      return h('li', { class: 'list-group-item' }, h('span', {title: id == null ? null : 'ID ' + id}, name), h('small', null, detail));
    })) : body('None recorded on the native sheet.');
  }

  function activityCard(events) {
    const filtered = events.filter(e => filter === 'All' || rap2Category(e.kind) === filter);
    const hits = events.filter(e => e.kind === 'native-hit' || e.kind === 'native-party-hit');
    return card('Recent activity', null, [
      h('div', { class: 'rap2-controls' }, h('p', null, plural(events.length, 'retained event'),
        hits.length > 0 && ' · ' + plural(hits.length, 'hit') + ' · ' + num(hits.reduce((sum, e) => sum + (e.facts.damage || 0), 0)) + ' hit damage'),
        h('div', { class: 'btn-list', role: 'group', 'aria-label': 'Activity filter' }, ['All','Combat','Development','Travel & party'].map(label =>
          h('button', { type: 'button', class: 'btn btn-sm ' + (filter === label ? 'btn-primary' : 'btn-outline-secondary'),
            'data-key': 'filter-' + label, 'aria-pressed': String(filter === label),
            onclick: () => { filter = label; render(); } }, label)))),
      filtered.length ? h('ol', { class:'rap2-feed list-group list-group-flush' }, [...filtered].reverse().map(e => {
        const key = e.utc + '-' + e.kind + '-' + JSON.stringify(e.facts);
        return h('li', { class: 'list-group-item p-0' }, h('details', { 'data-key':key }, h('summary', { 'data-key':'show-' + key },
          rap2Time(e.utc), h('span', null, eventText(e))), h('pre', null, JSON.stringify(e, null, 2))));
      })) : body(events.length ? 'No retained events match this filter.' : 'No retained observations for this attachment.')
    ]);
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
        roster = null; clear(); status.textContent = 'Roster changed · refreshing'; return;
      }
      if (reload) lastSheet = started;
      roster = sheets; reports = observations; census = native; sampleStart = started; failed = false; render();
    } catch (e) {
      if (lifetime.signal.aborted) return;
      failed = true;
      if (e.status === 401 || e.status === 403 || e.status === 503) { roster = null; clear(); }
      if (roster) render(); else status.textContent = e.message;
    } finally { pending = false; }
  }
  const polling = setInterval(refresh, 2500), aging = setInterval(render, 1000);
  stopOnline = () => { clearInterval(polling); clearInterval(aging); lifetime.abort(); };
  refresh();
  return adminLayout('rap2', pageHead({ crumbs: adminCrumbs({ label: 'RAP 2.0 players' }), title: 'RAP 2.0 players',
    subtitle: status, actions: h('button', { type: 'button', class: 'btn secondary sm', onclick: () => { lastSheet = -Infinity; refresh(); } }, icon('refresh'), 'Refresh') }), content);
}

function rap2Event(event, memberName) {
  const f = event.facts || {}, names = event.names || {};
  const named = (field, type) => names[field] ||
    (f[field] == null ? type + ' unavailable' : 'Unresolved ' + type + ' #' + f[field]);
  const entity = field => names[field] || memberName(f[field]) || named(field, 'entity');
  const skill = field => named(field, 'skill');
  switch (event.kind) {
    case 'native-hit':
    case 'native-party-hit':
      return (event.kind === 'native-hit' ? 'Own hit' : 'Party hit' + (f.source ? ' by ' + entity('source') : '')) +
        ' · ' + skill('skillId') + ' dealt ' + rap2Number(f.damage) + ' damage to ' + entity('target') +
        (f.isDead ? ' · target defeated' : '');
    case 'native-party-membership':
      return f.team && f.team !== '0' ? 'Observed party #' + f.team +
        (f.leader && f.leader !== '0' ? ' · Leader ' + entity('leader') : '') +
        (f.peer && f.peer !== '0' ? ' · Partner ' + entity('peer') : '') : 'No observed party';
    case 'native-priest-impact':
    case 'native-ranged-impact':
      return skill('skill') + ' · ' + (f.effects || []).map(e => {
        const who = e.recipientName || memberName(e.recipient) || 'Unresolved entity #' + e.recipient;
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
      return (f.full ? 'Job progression synchronized' : 'Job progression changed') + (f.career ? ' · ' + named('career','job') : '') + ' · Job Lv. ' + rap2Number(f.jobLevel) + ' · ' + rap2Number(f.jobExp) + ' XP';
    case 'native-charge-approach': return 'Approached ' + entity('target') + ' for ' + skill('skill');
    case 'hunt-ended':
      return (f.settled ? 'Hunt settled' : 'Hunt ended without settlement') + ' · ' + entity('id') +
        ' · ' + plural(f.ownHits, 'own hit') + (f.defeated ? ' · defeated' + (f.killer && f.killer !== '0' ? ' by ' + entity('killer') : '') : '');
    case 'tower-combat-end': return 'Tower layer ' + rap2Number(f.layer) + ' · ' +
      (f.result !== 0 ? 'Settlement result ' + f.result : f.climTowerResult ? 'Victory' : 'Loss');
    case 'native-revive': return (f.alive ? 'Alive after revival' : 'Down after revival attempt') + ' · ' + named('scene','map');
    case 'native-defeat':
      return 'Defeated on ' + named('scene','map') + (f.attacker ? ' by ' + named('attacker','monster') : '') +
        ' · ' + skill('skillId') + ' dealt ' + rap2Number(f.damage) + ' damage';
    case 'native-gear-equipped': return 'Equipped ' + named('entry','item') + ' · ' + named('slot','slot');
    case 'native-job-advancement': return 'Advanced from ' + named('from','job') + ' to ' + named('to','job');
    case 'native-quest-delivered': return (f.full ? 'Quest state synchronized' : 'Quest delivery recorded') + ' · ' +
      named('task','quest') + ' · Count ' + rap2Number(f.count);
    case 'native-kafra-travel':
    case 'native-field-portal': return (f.result === 0 ? 'Travel accepted' : 'Travel result ' + f.result) +
      ' · ' + named('scene','map') + ' → ' + named('next','map');
    default: return 'Participant observation';
  }
}
