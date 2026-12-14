'use strict';

const $ = selector => document.querySelector(selector);
const dialog = $('dialog');
const stages = ['registered', 'summarized', 'integrated', 'linted'];
const filters = { stage: '', category: '', status: '', issues: 'open' };
let data, reviews, selection, detail, loading = false, queued = false;
let view = 'overview';

function el(tag, cls, ...children) {
  const node = document.createElement(tag);
  if (cls) node.className = cls;
  node.append(...children.filter(child => child != null));
  return node;
}

function icon(name) {
  const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
  const use = document.createElementNS(svg.namespaceURI, 'use');
  svg.setAttribute('aria-hidden', 'true');
  use.setAttribute('href', '#' + name);
  svg.append(use);
  return svg;
}

function button(key, cls, action, ...children) {
  const node = el('button', cls, ...children);
  node.dataset.key = key;
  node.onclick = action;
  return node;
}

const label = text => text[0].toUpperCase() + text.slice(1).replaceAll('-', ' ');
const badge = stage => el('span', 'badge ' + stage, label(stage));
const empty = text => el('p', 'empty', text);
const date = value => value ? new Date(value).toLocaleString(undefined, {
  dateStyle: 'medium', timeStyle: 'short'
}) : 'Unknown';
const added = value => new Date(value + 'T00:00:00').toLocaleDateString(undefined, { dateStyle: 'medium' });
const heading = (title, count) => el('h2', '', title, el('span', 'count', count));
const unfinished = row => row.status === 'active' && row.stage !== 'linted';
const recent = (a, b) => b.added.localeCompare(a.added) || b.id.localeCompare(a.id);
const openIssues = () => data.issues.filter(i => i.status === 'open');

function go(target, stage = '') {
  if (target === 'sources') Object.assign(filters, { stage, category: '', status: stage ? 'active' : '' });
  if (target === 'issues') filters.issues = 'open';
  location.hash = target;
}

function pipeline() {
  const active = data.sources.filter(s => s.status === 'active').length;
  const steps = el('div', 'steps');
  for (const stage of stages) {
    steps.append(button(stage, 'step ' + stage, () => go('sources', stage),
      el('span', 'symbol', icon(stage)), el('span', '', label(stage), el('strong', '', data.counts[stage]))));
  }
  const panel = el('section', 'pipeline',
    el('div', 'section-head', el('h2', '', 'Ingestion pipeline'),
      el('span', 'muted', active + (active === 1 ? ' active source' : ' active sources'))), steps);
  if (data.counts.unknown)
    panel.append(button('unknown', 'link', () => go('sources', 'unknown'),
      'Unknown stage (' + data.counts.unknown + ')', icon('next')));
  return panel;
}

function queue(target, title, symbol, rows, preview) {
  const panel = el('section', 'queue', button(target, 'queue-head', () => go(target),
    icon(symbol), heading(title, rows.length), icon('next')));
  for (const row of rows.slice(0, 3))
    panel.append(button(row.id, 'preview', () => inspect(target, row.id), ...preview(row)));
  if (!rows.length) panel.append(empty(target === 'issues' ? 'No open issues' : 'No pending reviews'));
  return panel;
}

function overview() {
  const pending = data.sources.filter(unfinished);
  const rows = pending.length ? pending.sort((a, b) => recent(b, a)) : data.sources.toSorted(recent).slice(0, 6);
  const sources = el('section', 'sheet',
    el('div', 'section-head', heading(pending.length ? 'Unfinished sources' : 'Recently added', rows.length),
      button('all', 'link', () => go('sources'), 'All sources', icon('next'))),
    sourceTable(rows, true));
  const aside = el('aside', '',
    queue('issues', 'Open issues', 'issue', openIssues().sort((a,b) => b.occurrences - a.occurrences),
      i => [el('b', '', label(i.kind)), el('span', 'muted', i.subject)]),
    queue('reviews', 'Pending reviews', 'review', data.reviews,
      r => [el('b', '', r.title), el('span', 'muted', label(r.kind))]));
  return [pipeline(), el('div', 'overview', sources, aside)];
}

function table(columns, rows, message) {
  if (!rows.length) return empty(message);
  for (const tr of rows) {
    columns.forEach((column, i) => {
      if (['Occurrences', 'Last seen', 'Added'].includes(column)) tr.cells[i].dataset.column = column;
    });
  }
  return el('table', '', el('thead', '', el('tr', '', ...columns.map(c => el('th', '', c)))),
    el('tbody', '', ...rows));
}

function row(kind, id, title, ...cells) {
  const first = button(id, 'row-title', () => inspect(kind, id), title);
  return el('tr', '', el('td', '', first), ...cells.map(c => el('td', '', c)), el('td', '', icon('next')));
}

function sourceTable(rows, compact = false) {
  const columns = compact ? ['Source', 'Stage', 'Added', ''] : ['Source', 'Category', 'Status', 'Stage', 'Added', ''];
  return table(columns, rows.map(s => {
    const title = compact ? el('span', '', s.title, el('small', '', s.category)) : s.title;
    const extra = compact ? [] : [s.category, label(s.status)];
    const stage = compact && s.status === 'retracted' ? 'retracted' : s.stage;
    return row('sources', s.id, title, ...extra, badge(stage), added(s.added));
  }), data.sources.length ? 'No sources match these filters.' : 'No sources registered yet.');
}

function filter(key, title, values, all = true) {
  const select = el('select', '');
  select.dataset.key = key;
  select.setAttribute('aria-label', title);
  if (all) select.add(new Option('All ' + title.toLowerCase(), ''));
  for (const value of values) select.add(new Option(key === 'category' ? value : label(value), value));
  select.value = filters[key];
  select.onchange = () => { filters[key] = select.value; render(); };
  return select;
}

function sources() {
  const categories = [...new Set(data.sources.map(s => s.category))].sort();
  if (!categories.includes(filters.category)) filters.category = '';
  const rows = data.sources.filter(s => ['category', 'stage', 'status'].every(k => !filters[k] || filters[k] === s[k]))
    .sort((a, b) => Number(unfinished(b)) - Number(unfinished(a)) || recent(a, b));
  return el('section', 'sheet', el('div', 'section-head', heading('Sources', rows.length),
    el('div', 'filters', filter('stage', 'Stages', [...stages, 'unknown']),
      filter('category', 'Categories', categories), filter('status', 'Statuses', ['active', 'retracted']))),
    sourceTable(rows));
}

function issues() {
  const rows = data.issues.filter(i => i.status === filters.issues).sort((a, b) => b.lastSeen.localeCompare(a.lastSeen));
  return el('section', 'sheet', el('div', 'section-head', heading('Issues', rows.length),
    filter('issues', 'Issue status', ['open', 'resolved'], false)),
    table(['Kind', 'Subject', 'Occurrences', 'Last seen', ''], rows.map(i =>
      row('issues', i.id, label(i.kind), i.subject, i.occurrences, date(i.lastSeen))), 'No ' + filters.issues + ' issues.'));
}

function reviewType(r) {
  return r.kind === 'page' ? (r.isUpdate ? 'Page update' : 'New page') : label(r.kind);
}

function reviewList() {
  return el('section', 'sheet', el('div', 'section-head', heading('Pending reviews', reviews.length)),
    table(['Title', 'Type', ''], reviews.map(r => row('reviews', r.id, r.title, reviewType(r))), 'No pending reviews.'));
}

function facts(entries) {
  return el('dl', '', ...entries.flatMap(([key, value]) => [el('dt', '', key), el('dd', '', value)]));
}

function group(title, items) {
  return el('section', 'group', el('h3', '', title),
    ...(items.length ? items : [el('p', 'muted', 'None recorded')]));
}

function sourceInfo(s) {
  const d = detail;
  const sections = [badge(d.stage), facts([['Category', s.category], ['Status', label(s.status)],
    ['Added', added(s.added)], ['Registered', date(d.registeredAt)],
    ['Integrated', d.remainingStates.includes('integrated') ? 'Not yet' : date(d.integratedAt)]])];
  if (s.status === 'retracted') sections.push(el('p', '', 'This source has been retracted.'));
  else if (d.stage === 'unknown') sections.push(el('p', '', 'No ingest ledger entry found.'));
  else if (d.remainingStates.length) {
    const steps = {
      summarized: d.pages.some(p => p.type === 'summary')
        ? 'A summary already cites this source. The ledger still shows Registered.'
        : 'A summary page needs to cite this source.',
      integrated: 'Update the relevant entity and concept pages and keep the index current.',
      linted: d.stage === 'integrated' && !d.integratedAt
        ? 'A recorded lint run is required. The integration time is unknown.'
        : 'A lint run must be recorded at or after integration.'
    };
    sections.push(group('Next requirement', [el('p', '', steps[d.remainingStates[0]])]));
    if (!d.issues.length) sections.push(el('p', 'muted', 'No reason recorded for the wait.'));
    sections.push(el('details', '', el('summary', '', 'Remaining steps from the CLI'),
      ...d.remainingStates.map((state, index) => el('p', '', el('b', '', label(state)), ' — ', d.expectedArtifacts[index]))));
  }
  const pages = summary => d.pages.filter(p => (p.type === 'summary') === summary)
    .map(p => el('p', '', p.title, el('small', '', p.slug + ' / ' + label(p.status))));
  return [...sections, group('Related open issues', d.issues.map(i =>
      el('p', '', el('b', '', i.subject), ' — ', i.detail))),
    group('Citing summaries', pages(true)), group('Other citing pages', pages(false)),
    group('Touched during integration', d.touched.map(id => el('p', '', d.pages.find(p => p.id === id)?.title,
      el('small', '', id)))), group('Source ID', [el('code', '', s.id)])];
}

function renderDetail() {
  if (!selection) return;
  const { kind, id } = selection;
  const item = (kind === 'reviews' ? reviews : data[kind])?.find(r => r.id === id);
  const title = el('h2', '', item ? (item.title ?? label(item.kind)) : 'Item unavailable');
  title.id = 'detail-title';
  const panel = $('#detail');
  const expanded = !!panel.querySelector('details[open]');
  const focused = document.activeElement === panel.querySelector('summary');
  panel.replaceChildren(title);
  if (!item) panel.append(empty('This item is no longer listed.'));
  else if (kind === 'sources') {
    panel.append(...sourceInfo(item));
    if (expanded) panel.querySelector('details')?.setAttribute('open', '');
    if (focused) panel.querySelector('summary')?.focus({ preventScroll: true });
  }
  else if (kind === 'issues') {
    panel.append(el('p', '', item.detail), facts([['Subject', item.subject], ['Status', label(item.status)],
      ['Occurrences', item.occurrences], ['First seen', date(item.firstSeen)], ['Last seen', date(item.lastSeen)]]));
    if (item.resolveNote) panel.append(group('Resolution', [el('p', '', item.resolveNote)]));
  } else {
    panel.append(el('p', 'muted', reviewType(item)), el('code', '', item.id));
    if (item.reason) panel.append(el('p', '', item.reason));
    if (item.text) panel.append(el('pre', '', item.text));
    if (item.diff != null) panel.append(el('pre', 'diff', ...item.diff.split('\n').map(line =>
      el('span', line.startsWith('+') ? 'plus' : line.startsWith('-') ? 'minus' : '', line + '\n'))));
  }
}

function render() {
  const focused = document.activeElement.dataset.key;
  const content = $('#content');
  document.title = data.name + ' / ' + label(view);
  $('#title').textContent = data.name;
  const pages = { sources, issues, reviews: reviewList };
  content.replaceChildren(...(view === 'overview' ? overview() : [pages[view]()]));
  if (focused && !dialog.open) content.querySelector('[data-key="' + CSS.escape(focused) + '"]')?.focus({ preventScroll: true });
  renderDetail();
}

async function get(path) {
  const response = await fetch('/api/' + path, { signal: AbortSignal.timeout(15000) });
  const result = await response.json();
  if (!response.ok) throw new Error(result.detail || 'Could not load the vault.');
  return result;
}

function inspect(kind, id) {
  selection = { kind, id, opener: document.activeElement.dataset.key };
  const title = el('h2', '', 'Loading details…');
  title.id = 'detail-title';
  title.className = 'loading';
  $('#detail').replaceChildren(title);
  dialog.showModal();
  dialog.scrollTop = 0;
  refresh();
}

// Publish a complete set together. A selection made during a request queues
// one new pass and invalidates the old detail, even if it finishes first.
async function refresh() {
  if (loading) { queued = true; return; }
  loading = true;
  $('#refresh').disabled = true;
  const selected = selection;
  const page = view;
  try {
    const snapshot = await get('status');
    const queue = page === 'reviews' || selected?.kind === 'reviews' ? await get('reviews') : null;
    const source = selected?.kind === 'sources' && snapshot.sources.some(s => s.id === selected.id)
      ? await get('sources/' + selected.id) : null;
    if (selected !== selection || page !== view) return;
    data = snapshot;
    reviews = queue;
    detail = source;
    render();
    $('#warning').hidden = true;
    $('#updated').textContent = 'Updated ' + new Date().toLocaleTimeString();
  } catch (error) {
    if (selected !== selection || page !== view) return;
    const message = (data ? 'Showing previous data. ' : 'Unable to load the vault. ') + error.message;
    $('#warning').replaceChildren(message, button('retry', 'link', refresh, 'Retry'));
    $('#warning').hidden = false;
    if (!data) $('#updated').textContent = 'Unavailable';
    if (dialog.open) {
      $('#detail .failure')?.remove();
      if ($('#detail-title').classList.contains('loading')) $('#detail-title').textContent = 'Details unavailable';
      $('#detail').prepend(el('div', 'failure', message, button('retry-detail', 'link', refresh, 'Retry')));
    }
  } finally {
    loading = false;
    $('#refresh').disabled = false;
    if (queued) { queued = false; refresh(); }
  }
}

function navigate() {
  dialog.close();
  selection = null;
  view = ['sources', 'issues', 'reviews'].includes(location.hash.slice(1)) ? location.hash.slice(1) : 'overview';
  for (const link of document.querySelectorAll('nav a')) {
    if (link.hash === '#' + view) link.setAttribute('aria-current', 'page');
    else link.removeAttribute('aria-current');
  }
  if (data && (view !== 'reviews' || reviews)) render();
  else $('#content').replaceChildren();
  refresh();
}

dialog.onclose = () => {
  const key = selection?.opener;
  selection = null;
  if (key) $('#content').querySelector('[data-key="' + CSS.escape(key) + '"]')?.focus({ preventScroll: true });
  if (loading) queued = true;
};
dialog.onclick = event => {
  if (event.target === dialog && event.clientX < dialog.getBoundingClientRect().left) dialog.close();
};
$('#refresh').onclick = refresh;
window.onhashchange = navigate;
document.addEventListener('visibilitychange', () => { if (!document.hidden) refresh(); });
setInterval(() => { if (!document.hidden && !loading) refresh(); }, 30000);
navigate();
