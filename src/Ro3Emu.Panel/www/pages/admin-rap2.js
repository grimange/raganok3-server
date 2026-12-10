'use strict';

registerAdminPage({ id: 'rap2', label: 'RAP 2.0 players', icon: 'users', path: '/admin/rap2',
  pattern: /^\/admin\/rap2(?:\/(\d+))?$/, page: rap2Page, role: 'admin' });

function rap2Event(event) {
  const f = event.facts;
  switch (event.kind) {
    case 'native-hit':
    case 'native-party-hit':
      return (event.kind === 'native-hit' ? 'Own hit' : 'Party member hit') + ' · skill ' + f.skillId +
        ' dealt ' + f.damage + ' to ' + f.target + (f.isDead ? ' · target defeated' : '');
    case 'native-party-membership':
      return f.team && f.team !== '0' ? 'Native party ' + f.team + ' · leader ' + f.leader + ' · peer ' + f.peer : 'No native party';
    case 'native-priest-impact':
    case 'native-ranged-impact':
      return 'Skill ' + f.skill + ' · ' + (f.effects || []).map(e => e.type + ' ' + e.amount + ' on ' + e.recipient).join(', ');
    case 'native-progress':
      return (f.full ? 'Base progression synchronized' : 'Base progression changed') + ' · level ' + f.level + ', XP ' + f.exp;
    case 'native-job-progress':
      return (f.full ? 'Job progression synchronized' : 'Job progression changed') + ' · job level ' + f.jobLevel + ', XP ' + f.jobExp;
    case 'native-charge-approach': return 'Approached target ' + f.target + ' for skill ' + f.skill;
    case 'hunt-ended': return (f.settled ? 'Hunt settled' : 'Hunt ended without settlement') + ' · ' + f.ownHits +
      ' own hits on ' + f.id + (f.defeated ? ' · defeated by ' + f.killer : '');
    case 'tower-combat-end': return 'Tower settlement · layer ' + f.layer + ' · result ' + f.climTowerResult;
    case 'native-revive': return 'Revival result ' + f.result + ' · ' + (f.alive ? 'alive' : 'down');
    case 'native-defeat': return 'Defeated on map ' + f.scene + ' · ' + f.damage + ' damage';
    case 'native-gear-equipped': return 'Equipped item ' + f.entry + ' in slot ' + f.slot;
    case 'native-job-advancement': return 'Advanced from career ' + f.from + ' to ' + f.to;
    case 'native-quest-delivered': return (f.full ? 'Quest state synchronized' : 'Quest delivery recorded') + ' · task ' + f.task + ', count ' + f.count;
    case 'native-kafra-travel':
    case 'native-field-portal': return 'Travel result ' + f.result + ' · map ' + f.scene + ' → ' + f.next;
    default: return 'Participant observation';
  }
}

function rap2Page(selected) {
  requireRole('admin');
  const content = h('div'), status = h('span', { role: 'status' }, 'Loading roster…');
  const lifetime = new AbortController();
  let roster, reports, census, sampleStart, lastSheet = -Infinity, pending = false, failed = false, lastView;
  // The browser uses elapsed time plus the server's sample age, independent of the browser wall clock.
  function recent(iso, seconds) {
    if (!iso || !reports) return false;
    const age = Date.parse(reports.now) - Date.parse(iso);
    return age >= 0 && age + performance.now() - sampleStart < seconds * 1000;
  }
  const roleLink = r => link('/admin/rap2/' + r.roleId, { class: 'text-link' }, r.sheet?.name || r.roleId);
  function render() {
    if (!roster) return;
    const censusAge = census?.ageMs;
    const fresh = !failed && Number.isFinite(censusAge) && censusAge >= 0 &&
      censusAge + performance.now() - sampleStart < 5000;
    const rows = roster.roles.map(r => {
      const p = r.sheet && census?.players.find(p => p.name === r.sheet.name && p.account === r.sheet.account);
      const report = reports?.roles.find(s => s.roleId === r.roleId)?.report;
      const active = fresh && p?.state === 'inWorld' && report?.state === 'attached' && recent(report.updatedUtc, 10);
      const events = report?.events || [], latest = events.at(-1);
      return { ...r, p, report, active, latest, sampleFresh: active && recent(report?.observed?.utc, 10),
        eventFresh: active && recent(latest?.utc, 10),
        status: !r.sheet ? 'Character unavailable' : !fresh ? (failed || !census?.capturedUtc ? 'Presence unavailable' : 'Stale census') :
          p ? (presence[p.state] || 'Connected') : 'Offline' };
    });
    const current = rows.find(r => r.roleId === selected);
    const signature = JSON.stringify([roster.capturedUtc, census?.capturedUtc, reports?.now, fresh, failed,
      rows.map(r => [r.active, r.sampleFresh, r.eventFresh])]);
    if (signature === lastView) return;
    lastView = signature;
    status.textContent = (fresh ? rows.filter(r => r.p).length + ' on native roster' :
      failed ? 'Live sources unavailable' : 'Census stale or unavailable') + ' · ' + rows.length + ' enrolled' +
      (census?.capturedUtc ? ' · census ' + stampText(census.capturedUtc) : '');
    const overview = card('Enrolled players', null, rows.length ? table([
      { label: 'Character', value: roleLink }, { label: 'Class', value: r => r.sheet?.class || 'Unavailable' },
      { label: 'Base / job level', value: r => r.sheet ? r.sheet.level + ' / ' + r.sheet.jobLevel : '—' },
      { label: 'Native presence', value: r => r.status },
      { label: 'Actual location', value: r => fresh && r.p ? placement(r.p.location) : '—' },
      { label: 'Latest observed activity', value: r => r.eventFresh ? rap2Event(r.latest) : 'No current observation' }
    ], rows) : body('No roles are enrolled.'));
    content.replaceChildren(overview);
    if (current) content.append(...detail(current, fresh));
    else if (selected && selected !== 'undefined') content.append(body('That role is no longer enrolled.'));
  }
  function detail(r, fresh) {
    const s = r.sheet, report = r.report, seen = report?.observed;
    const chosen = h('div', null, h('h2', { class: 'section-title' }, s?.name || r.roleId));
    if (!s) return [chosen, body('Native character sheet unavailable.')];
    const member = id => roster.roles.find(x => x.roleId === id)?.sheet?.name || id;
    const ratio = (v, max) => v == null && max == null ? 'Unavailable' : (v ?? '?') + ' / ' + (max ?? '?');
    const sheet = card('Native character sheet', link('/characters/' + r.roleId, { class: 'more' }, 'Full sheet'), body(facts([
      ['Identity', s.name + ' · ' + r.roleId], ['Class', s.class], ['Base level / XP', s.level + ' / ' + s.exp],
      ['Job level / XP', s.jobLevel + ' / ' + s.jobExp], ['Available stat points', s.statPoints],
      ['Attributes', s.stats.map(x => x.name + ' ' + x.value).join(' · ') || 'None reported'],
      ['Native presence', r.status], ['Actual location', fresh && r.p ? placement(r.p.location) : 'Unavailable'],
      ['Pending destination', fresh && r.p?.destination ? placement(r.p.destination) : '—'],
      ['Sheet map at read', s.map || 'Unavailable'], ['Sheet read', [s.live ? 'Live session · ' : 'Saved character · ', stamp(roster.capturedUtc)]]
    ])));
    const equipment = card('Equipment and learned skills', null, body(facts([
      ['Equipped', s.equipment.map(e => e.slot + ' · ' + e.name + (e.strengthen ? ' +' + e.strengthen + ' strengthen' : '') +
        (e.refine ? ' +' + e.refine + ' refine' : '')).join(', ') || 'None'],
      ['Learned skills', s.skills.map(k => k.name + ' · rank ' + k.level).join(', ') || 'None']
    ])));
    const observation = card('Participant observations', null, body(facts([
      ['Attachment', report ? (r.active ? 'Current' : report.state === 'detached' ? 'Detached' : 'Unconfirmed or stale') : 'Unavailable'],
      ['Runtime report', report ? stamp(report.updatedUtc) : 'Unavailable'],
      ['Native sample', seen ? [r.sampleFresh ? 'Current · ' : 'Last observed · ', stamp(seen.utc)] : 'Unavailable'],
      ['HP', ratio(seen?.hp, seen?.maxHp)], ['SP', ratio(seen?.sp, seen?.maxSp)],
      ['Party at sample', !seen ? 'Unavailable' : seen.team ? 'Party ' + seen.team +
        (seen.leader ? ' · leader ' + member(seen.leader) : '') + (seen.peer ? ' · peer ' + member(seen.peer) : '') : 'No observed party'],
      ['Observed activity', r.eventFresh ? rap2Event(r.latest) : 'No current observation'],
      ['Runtime intention', report?.intention || 'Unavailable']
    ])));
    const history = card('Recent native events', null, report?.events?.length ? table([
      { label: 'Observed at', value: e => stamp(e.utc) }, { label: 'Outcome', value: rap2Event }
    ], [...report.events].reverse()) : body('No retained observations for this attachment.'));
    const management = card('Runtime management', null, body(
      report?.accepted ? 'The runtime acknowledged the stop request.' : report?.pending ? 'Stop requested · awaiting runtime acknowledgement.' :
      r.active && report.generation ? h('button', { type: 'button', class: 'btn secondary sm',
        onclick: async event => {
          if (!window.confirm('End this supervised attachment for ' + s.name + '?')) return;
          event.currentTarget.disabled = true;
          try { await api('POST', '/api/admin/rap2/' + r.roleId + '/stop', { generation: report.generation }); toast('Stop requested.'); }
          catch (e) { toast(e.message); } finally { refresh(); }
        } }, 'End supervised run') : 'No delegated control is available for this attachment.'));
    return [chosen, sheet, observation, history, equipment, management];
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
      if (sheets.roles.map(r => r.roleId).join() !== observations.roles.map(r => r.roleId).join()) {
        roster = null; content.replaceChildren(); status.textContent = 'Roster changed · refreshing'; return;
      }
      if (reload) lastSheet = started;
      roster = sheets; reports = observations; census = native; sampleStart = started; failed = false; render();
    } catch (e) {
      if (lifetime.signal.aborted) return;
      failed = true;
      if (e.status === 401 || e.status === 403 || e.status === 503) { roster = null; content.replaceChildren(); }
      if (roster) render(); else status.textContent = e.message;
    } finally { pending = false; }
  }
  const polling = setInterval(refresh, 2500), aging = setInterval(render, 1000);
  stopOnline = () => { clearInterval(polling); clearInterval(aging); lifetime.abort(); };
  refresh();
  return adminLayout('rap2', pageHead({ crumbs: adminCrumbs({ label: 'RAP 2.0 players' }), title: 'RAP 2.0 players',
    subtitle: status, actions: h('button', { type: 'button', class: 'btn secondary sm', onclick: () => { lastSheet = -Infinity; refresh(); } }, 'Refresh') }), content);
}
