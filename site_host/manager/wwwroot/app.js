'use strict';
// Everything here is relative: Home Assistant serves this page under a path of its own.
// Names, log lines and database contents come from the hosted sites, so they are only ever added as
// text and never as HTML.

let data = { sites: [], databases: [], cloudflare: {}, postgres: {}, starting: true };
let current = null; // the page being shown: { el, update() }

// ---- small tools ----

const $ = (selector, el = document) => el.querySelector(selector);

function h(tag, props = {}, ...kids) {
  const el = document.createElement(tag);
  for (const [k, v] of Object.entries(props || {})) {
    if (v === undefined || v === null || v === false) continue;
    if (k.startsWith('on')) el.addEventListener(k.slice(2), v);
    else if (k === 'class') el.className = v;
    else if (k in el && k !== 'list' && k !== 'form') el[k] = v;
    else el.setAttribute(k, v === true ? '' : v);
  }
  el.append(...kids.flat(Infinity).filter((x) => x !== null && x !== undefined && x !== false));
  return el;
}

/** Text with what to type in it between backticks. */
const note = (text) => h('p', { class: 'note' }, text.split('`').map((x, i) => i % 2 ? h('code', {}, x) : x.trim()));

const when = (iso) => iso ? new Date(iso).toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'short' }) : '';
const size = (b) => b >= 1e9 ? (b / 1e9).toFixed(1) + ' GB' : b >= 1e6 ? Math.round(b / 1e6) + ' MB' : b >= 1e3 ? Math.round(b / 1e3) + ' kB' : (b || 0) + ' bytes';
const many = (n, one, more) => `${n.toLocaleString()} ${n === 1 ? one : more}`;
function since(iso) {
  const m = Math.floor((Date.now() - new Date(iso)) / 60000);
  return m < 1 ? 'since just now' : m < 60 ? `for ${m} min` : m < 2880 ? `for ${Math.floor(m / 60)} h` : `for ${Math.floor(m / 1440)} days`;
}

const states = {
  empty: 'Nothing uploaded yet', starting: 'Starting', updating: 'Switching version', running: 'Running', stopped: 'Stopped',
  crashed: 'Stopped by itself, starting again', failed: 'Keeps stopping, left off',
};
const led = (state) => h('span', { class: 'led ' + state, title: states[state] });
const kindName = (r) => !r ? '' : r.kind === 'dotnet' ? 'ASP.NET app' : 'website';
const addressText = (a) => a.host === '*' ? (a.path ? `port 8080${a.path}` : 'port 8080') : a.host + a.path;
const addressLink = (a, text) => a.host === '*'
  ? h('span', {}, text || (a.path ? `port 8080${a.path}` : 'Any other name on port 8080'))
  : h('a', { href: 'https://' + a.host + a.path + (a.path ? '/' : ''), target: '_blank', rel: 'noopener noreferrer' }, text || a.host + a.path);

async function call(path, body) {
  const r = await fetch('api/' + path, {
    method: 'POST', headers: { 'Content-Type': 'application/json', 'X-Site-Host': 'panel' }, body: JSON.stringify(body ?? {}),
  });
  const answer = await r.json().catch(() => null);
  if (!r.ok) throw Object.assign(new Error(answer?.error || `This did not work (${r.status}).`), { code: answer?.code });
  return answer;
}
async function read(path) {
  const r = await fetch('api/' + path, { cache: 'no-store' });
  const answer = await r.json().catch(() => null);
  if (!r.ok) throw new Error(answer?.error || `This did not work (${r.status}).`);
  return answer;
}

let noticeTimer;
function say(text, { wrong = false, action } = {}) {
  clearTimeout(noticeTimer);
  const box = $('#notice');
  box.className = wrong ? 'wrong' : '';
  box.replaceChildren(h('span', {}, text),
    action ? h('button', { onclick: () => { box.hidden = true; action.run(); } }, action.name) : '',
    h('button', { class: 'plain', onclick: () => { box.hidden = true; } }, 'Close'));
  box.hidden = false;
  if (!wrong) noticeTimer = setTimeout(() => { box.hidden = true; }, action ? 12000 : 5000);
}

/** Runs something for a button, which waits meanwhile. True when it worked. */
async function busy(button, name, run, done) {
  const text = button?.textContent;
  if (button) { button.disabled = true; if (name) button.textContent = name; }
  try {
    await run();
    if (done) say(done);
    return true;
  } catch (e) { say(e.message, { wrong: true }); return false; }
  finally {
    if (button) { button.disabled = false; button.textContent = text; }
    await refresh();
  }
}

/** Asks before something happens. With type, that word has to be typed first. */
function ask({ title, text, yes, type }) {
  return new Promise((resolve) => {
    const box = $('#ask');
    const word = type ? h('input', { type: 'text', autocomplete: 'off', oninput: () => { go.disabled = word.value.trim() !== type; } }) : null;
    const go = h('button', { class: 'main', disabled: !!type, value: 'yes' }, yes);
    box.replaceChildren(h('form', { method: 'dialog' }, h('h2', {}, title), h('p', {}, text),
      type ? h('label', { class: 'line' }, h('span', { class: 'wide' }, 'Type ', h('b', {}, type), ' to confirm'), word) : null,
      h('div', { class: 'line' }, h('button', { value: 'no', formNoValidate: true }, 'Cancel'), go)));
    box.onclose = () => resolve(box.returnValue === 'yes' && (!type || word.value.trim() === type));
    box.returnValue = 'no';
    // Enter in the field presses the first button of a form, which here is Cancel.
    if (word) word.onkeydown = (e) => { if (e.key === 'Enter') { e.preventDefault(); if (!go.disabled) box.close('yes'); } };
    box.showModal();
    (word || go).focus();
  });
}

/** A part of a page that is drawn again only when its own data changed and nobody is typing in it. */
function part(get, draw, el = h('div')) {
  let last;
  return {
    el,
    update() {
      const value = get();
      const now = JSON.stringify(value);
      if (value === undefined || now === last) return;
      const at = document.activeElement;
      if (last !== undefined && el.contains(at) && at.matches('input, textarea, select')) return;
      last = now;
      el.replaceChildren(...[draw(value)].flat(Infinity).filter(Boolean));
    },
    again() { last = undefined; },
  };
}

/** A name that turns into a field where it stands. */
function nameField(get, save) {
  return part(get, (name) => {
    const button = h('button', { class: 'name', title: 'Rename', onclick: () => {
      const input = h('input', { type: 'text', class: 'name', value: name, ariaLabel: 'New name' });
      let over = false;
      const back = () => { if (!over) { over = true; input.replaceWith(button); } };
      input.onblur = back;
      input.onkeydown = async (e) => {
        if (e.key === 'Escape') back();
        if (e.key !== 'Enter') return;
        const value = input.value.trim();
        if (value === name || await save(value) !== false) back();
      };
      button.replaceWith(input); input.focus(); input.select();
    } }, name);
    return button;
  }, h('h1'));
}

function logBox(path) {
  const pre = h('pre', { class: 'log', tabIndex: 0, ariaLabel: 'Log' });
  let last = 0, loading = false, lines = 0;
  return {
    el: h('div', { class: 'logbox' }, pre),
    async update() {
      if (loading) return;
      loading = true;
      try {
        const answer = await read(`${path}?after=${last}`);
        if (answer.last < last) { pre.textContent = ''; lines = 0; } // started again
        if (answer.lines.length) {
          const atEnd = pre.scrollTop + pre.clientHeight >= pre.scrollHeight - 30;
          if (lines === 0) pre.textContent = '';
          pre.append(answer.lines.join('\n') + '\n');
          lines += answer.lines.length;
          if (atEnd) pre.scrollTop = pre.scrollHeight;
        } else if (lines === 0) pre.textContent = 'Nothing logged yet.';
        last = answer.last;
      } catch { /* comes with the next round */ }
      loading = false;
    },
  };
}

const section = (title, ...parts) => h('section', {}, h('h2', {}, title), parts.length === 1 && parts[0].tagName === 'DIV' ? parts[0] : h('div', {}, ...parts));
const backLink = () => h('a', { class: 'back', href: '#list' }, 'All sites');

// ---- the list on the left ----

const rail = part(() => ({ at: location.hash, sites: data.sites.map((s) => [s.id, s.name, s.state, s.addresses[0] && addressText(s.addresses[0]), s.addresses.length]),
  dbs: data.databases.map((d) => [d.id, d.name, d.size]), free: data.free && size(data.free), starting: data.starting, tunnel: data.cloudflare?.state }), (v) => {
  const here = (hash, exact) => (exact ? v.at === hash || (!v.at && hash === '#home') : v.at === hash || v.at.startsWith(hash + '/')) ? 'page' : null;
  return [
    h('a', { class: 'flat home', href: '#home', 'aria-current': here('#home', true) }, 'Overview'),
    h('header', {}, h('span', {}, 'Sites'), h('button', { class: 'plain', onclick: () => { location.hash = '#new-site'; } }, 'Add site')),
    v.sites.map(([id, name, state, address, count]) => h('a', { href: '#site/' + id, 'aria-current': here('#site/' + id) },
      led(state), h('span', { class: 'clip' }, name), h('span'), h('small', { class: 'clip' }, address ? address + (count > 1 ? ` and ${count - 1} more` : '') : 'No address'))),
    v.sites.length ? null : h('p', { class: 'none' }, v.starting ? 'Starting' : 'None yet'),
    h('header', {}, h('span', {}, 'Databases'), h('button', { class: 'plain', onclick: () => { location.hash = '#new-db'; } }, 'Add database')),
    v.dbs.map(([id, name, bytes]) => h('a', { class: 'flat', href: '#db/' + id, 'aria-current': here('#db/' + id) }, h('span', { class: 'clip' }, name), h('span', { class: 'dim' }, bytes ? size(bytes) : ''))),
    v.dbs.length || v.starting ? null : h('p', { class: 'none' }, 'None yet'),
    h('footer', {}, h('p', { class: 'none' }, v.free ? `${v.free} free` : '')),
  ];
}, $('#rail'));

// ---- start page: the map of addresses ----

function homePage() {
  const map = part(() => ({ sites: data.sites.map((s) => ({ id: s.id, name: s.name, state: s.state, addresses: s.addresses.map(({ host, path, isPublic }) => ({ host, path, isPublic })) })), starting: data.starting }), ({ sites, starting }) => {
    const spots = sites.flatMap((s) => s.addresses.map((a) => ({ ...a, site: s })));
    if (!spots.length) {
      return starting ? h('p', { class: 'blank dim' }, 'Starting') : h('div', { class: 'blank' },
        h('p', {}, sites.length ? 'None of your sites has an address yet.' : 'Host a website or an ASP.NET app here: give it a name and an address, then upload a zip.'),
        h('button', { class: 'main', onclick: () => { location.hash = '#new-site'; } }, 'Add site'));
    }
    const depth = (x) => x === '*' ? 99 : x.split('.').length;
    const hosts = [...new Set(spots.map((x) => x.host))].sort((a, b) => depth(a) - depth(b) || a.localeCompare(b));
    const row = (spot, name, branch) => h('div', { class: 'spot' + (branch ? ' branch' : '') },
      h('span', { class: 'clip' }, name),
      spot ? h('a', { class: 'who', href: '#site/' + spot.site.id }, led(spot.site.state), spot.site.name) : h('span', { class: 'dim' }, 'No site'),
      h('span', { class: 'dim' }, !spot ? '' : spot.host === '*' ? 'home network' : spot.isPublic ? 'public' : 'not published'));
    return hosts.map((host) => {
      const top = spots.find((x) => x.host === host && !x.path);
      const folders = spots.filter((x) => x.host === host && x.path).sort((a, b) => a.path.localeCompare(b.path));
      return h('div', { class: 'host' },
        row(top, top ? addressLink(top) : host === '*' ? 'Any other name on port 8080' : host),
        folders.length ? h('div', {}, folders.map((x) => row(x, addressLink(x, x.path), true))) : null);
    });
  }, h('div', { class: 'map' }));

  const cloudflare = part(() => data.cloudflare, (c) => {
    const go = (path, name) => (e) => busy(e.target, name, () => call('cloudflare/' + path));
    if (c.state === 'unavailable') return h('p', { class: 'why' }, 'cloudflared is not part of this installation.');
    if (c.state === 'not_connected') return [
      h('p', { class: 'why' }, 'Connect a domain you have at Cloudflare to make sites public. No ports are opened on your router.'),
      h('button', { class: 'main', onclick: go('login', 'Connecting') }, 'Connect to Cloudflare')];
    if (c.state === 'awaiting_login') return [
      h('p', { class: 'why' }, 'Sign in at Cloudflare and choose the domain. This page continues by itself.'),
      h('div', { class: 'line' }, h('a', { class: 'button', href: /^https:\/\/dash\.cloudflare\.com\//.test(c.loginUrl) ? c.loginUrl : '#home', target: '_blank', rel: 'noopener noreferrer' }, 'Open Cloudflare'),
        h('button', { class: 'plain', onclick: go('disconnect') }, 'Cancel'))];
    return h('div', { class: 'line' },
      h('span', {}, c.state === 'running' ? `Connected through ${c.tunnelName}` : c.state === 'connected' ? 'Connected. A tunnel is made with the first address you publish.' : 'The tunnel is not running. See the log.'),
      h('button', { class: 'plain push', onclick: async (e) => {
        if (await ask({ title: 'Disconnect from Cloudflare?', text: `This deletes the tunnel. ${c.hostnames.length ? c.hostnames.join(', ') + ' can no longer be reached from outside.' : ''}`, yes: 'Disconnect', type: c.hostnames.length ? 'disconnect' : null }))
          busy(e.target, 'Disconnecting', () => call('cloudflare/disconnect'));
      } }, 'Disconnect'));
  });
  const device = part(() => [data.free && size(data.free), data.size && size(data.size), data.postgres, data.problem], ([free, all, pg, problem]) => [
    problem ? h('p', { class: 'bad' }, problem) : null,
    h('p', {}, free ? `${free} free of ${all}` : ''),
    h('p', { class: pg?.state === 'failed' ? 'bad' : '' }, pg?.version ? `PostgreSQL ${pg.version} ${{ running: 'is running', starting: 'is starting', failed: 'could not start. See the log.' }[pg.state] || pg.state}` : '')]);
  const log = logBox('log');
  return {
    title: 'Overview',
    el: h('div', {}, h('div', { class: 'head' }, backLink(), h('h1', {}, 'Overview')),
      h('div', { class: 'site' }, h('div', { class: 'sheet' }, map.el, section('Cloudflare', cloudflare.el), section('This device', device.el)), log.el)),
    update() { [map, cloudflare, device, log].forEach((x) => x.update()); },
  };
}

// ---- choosing an address ----

const slug = (text) => text.toLowerCase().normalize('NFKD').replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '').replaceAll('-', '').slice(0, 40);

function addressPicker({ siteId, name = '' }) {
  const hosts = [...new Set(data.sites.flatMap((s) => s.addresses.map((a) => a.host)))];
  const named = hosts.filter((x) => x !== '*');
  const domains = named.filter((x) => !named.some((y) => x !== y && x.endsWith('.' + y)));
  const folderHosts = [...named.sort((a, b) => a.split('.').length - b.split('.').length || a.localeCompare(b)), '*'];
  let touched = false, timer, checked = {};

  const radio = (value, on) => h('input', { type: 'radio', name: 'way', value, checked: on, onchange: check });
  const own = radio('own', true), folder = radio('folder', false);
  const sub = h('input', { type: 'text', value: slug(name), placeholder: 'luckywheel', ariaLabel: 'First part of the address', autocapitalize: 'none', spellcheck: false });
  const domain = h('select', { ariaLabel: 'Domain' }, domains.map((d) => h('option', { value: d }, '.' + d)), h('option', { value: '' }, 'Another domain'));
  const full = h('input', { type: 'text', placeholder: 'shop.example.com', ariaLabel: 'Full address', autocapitalize: 'none', spellcheck: false });
  const host = h('select', { ariaLabel: 'Site to put the folder on' }, folderHosts.map((x) => h('option', { value: x }, x === '*' ? 'port 8080' : x)));
  const path = h('input', { type: 'text', value: slug(name), placeholder: 'luckywheel', ariaLabel: 'Folder', autocapitalize: 'none', spellcheck: false });
  const verdict = h('div', { class: 'wide' });
  const sharing = h('p', { class: 'why' });

  const other = () => { full.hidden = domain.value !== ''; sub.hidden = domain.value === ''; };
  for (const x of [sub, path]) x.oninput = () => { touched = true; (x === sub ? own : folder).checked = true; check(); };
  full.oninput = () => { own.checked = true; check(); };
  domain.onchange = () => { own.checked = true; other(); check(); };
  host.onchange = () => { folder.checked = true; check(); };
  other();

  const value = () => own.checked
    ? { host: domain.value ? sub.value.trim() + '.' + domain.value : full.value.trim(), path: '' }
    : { host: host.value, path: path.value.trim() };
  const complete = () => !!(own.checked ? (domain.value ? sub : full) : path).value.trim();

  function explain(neighbour) {
    const where = host.value === '*' ? 'the sites on port 8080' : host.value;
    sharing.textContent = `Pages here can read everything ${where} keeps in a visitor's browser, ${neighbour ? `sign-ins to ${neighbour} included` : 'sign-ins included'}. Choose this only for sites you trust as much as ${neighbour || where}.`;
  }
  function check() {
    clearTimeout(timer);
    explain(data.sites.find((s) => s.addresses.some((a) => a.host === host.value && !a.path))?.name);
    if (!complete()) { verdict.replaceChildren(); return; }
    timer = setTimeout(async () => {
      const v = value();
      try { checked = await read('address?' + new URLSearchParams({ host: v.host, path: v.path, ...(siteId ? { site: siteId } : {}) })); } catch { return; }
      if (JSON.stringify(value()) !== JSON.stringify(v)) return;
      verdict.replaceChildren(...[checked.error ? h('p', { class: 'bad' }, checked.error) : null,
        ...[checked.clash, checked.note, checked.misfit].filter(Boolean).map(note)].filter(Boolean));
    }, 250);
  }
  check();

  return {
    el: h('div', { class: 'wide' }, h('div', { class: 'ways' },
      h('div', { class: 'way' }, h('label', {}, own, 'An address of its own'),
        h('div', { class: 'parts' }, sub, full, domain),
        h('p', { class: 'why' }, 'Kept apart: it cannot read anything of your other sites. ' + (['connected', 'running'].includes(data.cloudflare?.state) ? 'The DNS record is made for you.' : 'It becomes public once you connect Cloudflare.'))),
      h('div', { class: 'way' }, h('label', {}, folder, 'A folder on a site you have'),
        h('div', { class: 'parts' }, host, '/', path), sharing)), verdict),
    complete, value,
    suggest(text) { if (!touched) { sub.value = path.value = slug(text); check(); } },
  };
}

/** Sends an address and asks when the host has doubts about it. */
async function sendAddress(send) {
  const extra = {};
  for (;;) {
    try { return await send(extra); }
    catch (e) {
      if (e.code === 'clash' && !extra.force) {
        if (!await ask({ title: 'This folder is in use', text: e.message, yes: 'Use it anyway' })) return null;
        extra.force = true;
      } else if (e.code === 'dns-exists' && !extra.overwriteDns) {
        if (!await ask({ title: 'This name exists already', text: e.message, yes: 'Replace the record' })) return null;
        extra.overwriteDns = true;
      } else throw e;
    }
  }
}

// ---- a new site ----

function newSitePage() {
  const name = h('input', { type: 'text', placeholder: 'Lucky wheel', maxLength: 60, ariaLabel: 'Name', oninput: () => picker.suggest(name.value) });
  const picker = addressPicker({});
  const db = h('select', { ariaLabel: 'Database' }, h('option', { value: '' }, 'No database'), h('option', { value: 'new' }, 'A new database'),
    data.databases.map((d) => h('option', { value: d.id }, d.name)));
  const file = h('input', { type: 'file', accept: '.zip,.html,.htm' });
  const add = h('button', { class: 'main', onclick: async () => {
    if (!name.value.trim()) { say('Give the site a name first.', { wrong: true }); name.focus(); return; }
    if (!picker.complete()) { say('Fill in the address first.', { wrong: true }); return; }
    let made;
    await busy(add, 'Adding', async () => { made = await sendAddress((extra) => call('sites', { name: name.value, ...picker.value(), database: db.value || null, ...extra })); });
    if (!made) return;
    location.hash = '#site/' + made.id;
    if (file.files[0]) upload(made.id, file.files[0]);
  } }, 'Add site');
  setTimeout(() => name.focus());
  return {
    title: 'Add site',
    el: h('div', {}, h('div', { class: 'head' }, backLink(), h('h1', {}, 'Add site')), h('div', { class: 'sheet' },
      section('Name', h('div', { class: 'line' }, name)),
      section('Address', picker.el),
      section('Database', h('div', {}, h('div', { class: 'line' }, db), h('p', { class: 'why' }, 'Only an ASP.NET app can use one. It finds it as the connection string Default.'))),
      section('File', h('div', {}, h('div', { class: 'line' }, file), whatToUpload())),
      section('', h('div', {}, add)))),
    update() {},
  };
}

const whatToUpload = () => h('p', { class: 'why' }, 'A zip of a finished website (the folder with index.html, often called dist) or of an ASP.NET app or API (the output of dotnet publish). A single .html file works too. 200 MB at most.');

// ---- a site ----

const uploads = {}; // by site: { name, share }

function upload(id, file, otherKind = false) {
  if (uploads[id]) return;
  uploads[id] = { name: file.name, share: 0 };
  const body = new FormData();
  body.append('file', file);
  const xhr = new XMLHttpRequest();
  xhr.open('POST', `api/sites/${id}/upload${otherKind ? '?otherKind=true' : ''}`);
  xhr.setRequestHeader('X-Site-Host', 'panel');
  xhr.upload.onprogress = (e) => { if (e.lengthComputable) { uploads[id].share = e.loaded / e.total; current.update(); } };
  xhr.onloadend = async () => {
    delete uploads[id];
    let answer = null;
    try { answer = JSON.parse(xhr.responseText); } catch { /* no text */ }
    await refresh();
    if (xhr.status === 204) say(`${file.name} is live.`);
    else if (answer?.code === 'other-kind') {
      if (await ask({ title: 'A different kind of site', text: answer.error, yes: 'Yes, replace it' })) upload(id, file, true);
    } else say(answer?.error || `The upload failed (${xhr.status || 'no connection'}).`, { wrong: true });
  };
  xhr.send(body);
  current.update();
}

function sitePage(id) {
  const site = () => data.sites.find((s) => s.id === id);
  if (!site()) return missing('This site no longer exists.');
  const act = (what, name, done) => (e) => busy(e.target, name, () => call(`sites/${id}/${what}`), done);
  const chooser = h('input', { type: 'file', accept: '.zip,.html,.htm', hidden: true, onchange: () => { if (chooser.files[0]) upload(id, chooser.files[0]); chooser.value = ''; } });

  const title = nameField(() => site()?.name, (name) => busy(null, '', () => call(`sites/${id}/rename`, { name })));
  const state = part(() => site() && [site().state, site().startedAt && site().state === 'running' && site().current?.kind === 'dotnet' ? since(site().startedAt) : '', Math.round(site().memory / 1e6)], ([s, time, memory]) =>
    [led(s), h('span', { class: ['failed', 'crashed'].includes(s) ? 'bad' : '' }, [states[s], time].filter(Boolean).join(' ') + (memory ? `, ${memory} MB memory` : ''))], h('span', { class: 'state' }));
  const buttons = part(() => site() && [site().state, !!site().current, site().current?.kind], ([s, has, kind]) => !has ? [] : [
    ['stopped', 'failed'].includes(s) ? h('button', { class: 'main', onclick: act('start', 'Starting') }, 'Start') : null,
    kind === 'dotnet' && !['stopped', 'failed'].includes(s) ? h('button', { onclick: act('restart', 'Restarting') }, 'Restart') : null,
    s !== 'stopped' ? h('button', { onclick: act('stop', 'Stopping') }, 'Stop') : null], h('div', { class: 'line' }));

  let adding = false;
  const addresses = part(() => site() && { list: site().addresses, adding, cf: data.cloudflare?.state }, ({ list, cf }) => {
    const connected = ['connected', 'running'].includes(cf);
    const shared = list.filter((a) => a.sharesWith);
    return [
      list.map((a) => [h('div', { class: 'line' }, addressLink(a),
        h('span', { class: 'dim' }, a.host === '*' ? 'on your home network' : a.isPublic ? 'public' : 'not published'),
        a.host !== '*' && !a.isPublic && connected ? h('button', { onclick: (e) => busy(e.target, 'Publishing', () => sendAddress((extra) => call('cloudflare/publish', { host: a.host, ...extra }))) }, 'Publish') : null,
        h('button', { class: 'plain push', onclick: async (e) => {
          if (await ask({ title: `Take ${addressText(a)} away?`, text: `Visitors no longer find ${site().name} there.${a.isPublic ? ' The DNS record stays at Cloudflare until you remove it.' : ''}`, yes: 'Remove address' }))
            busy(e.target, 'Removing', () => call(`sites/${id}/addresses/remove`, { host: a.host, path: a.path }));
        } }, 'Remove')), a.notes.map(note)]),
      shared.length ? h('p', { class: 'why' }, `Because it is a folder on ${shared[0].host}, this site can read what ${shared[0].sharesWith} keeps in a visitor's browser, sign-ins included. An address of its own keeps the two apart.`) : null,
      adding ? addForm() : h('button', { onclick: () => { adding = true; addresses.update(); } }, 'Add address'),
    ];
  });
  function addForm() {
    const picker = addressPicker({ siteId: id, name: site().name });
    const close = () => { adding = false; document.activeElement?.blur(); addresses.update(); };
    const add = h('button', { class: 'main', onclick: async () => {
      if (!picker.complete()) return say('Fill in the address first.', { wrong: true });
      let made;
      await busy(add, 'Adding', async () => { made = await sendAddress(async (extra) => { await call(`sites/${id}/addresses`, { ...picker.value(), ...extra }); return true; }); });
      if (made) close();
    } }, 'Add address');
    return h('div', { class: 'wide' }, picker.el, h('div', { class: 'line' }, add, h('button', { class: 'plain', onclick: close }, 'Cancel')));
  }

  const version = part(() => site() && { now: site().current, before: site().previous, up: uploads[id] }, ({ now, before, up }) => {
    if (up) return [h('p', {}, up.share < 1 ? `Uploading ${up.name}` : `Checking and starting ${up.name}`), h('progress', { max: 1, value: up.share < 1 ? up.share : null })];
    const choose = h('button', { class: now ? '' : 'main', onclick: () => chooser.click() }, now ? 'Upload new version' : 'Choose file');
    const again = before ? h('button', { onclick: async (e) => {
      if (await ask({ title: 'Go back to the version before?', text: `${before.fileName}, uploaded ${when(before.uploadedAt)}.${now?.kind === 'dotnet' ? '\nThe database stays as it is now.' : ''}`, yes: 'Go back' }))
        busy(e.target, 'Going back', () => call(`sites/${id}/rollback`), 'The version before is back.');
    } }, 'Go back to the version before') : null;
    if (!now) return h('div', { class: 'drop' }, h('div', { class: 'line' }, choose, h('span', { class: 'dim' }, 'or drop it here'), again), whatToUpload());
    return [h('p', {}, `${now.fileName}, ${when(now.uploadedAt)}`, h('span', { class: 'dim' }, ` (${now.builder && now.kind === 'static' ? now.builder + ' ' : ''}${kindName(now)})`)),
      h('div', { class: 'line' }, choose, again)];
  });

  let links = null; // unsaved choice of databases
  const databases = part(() => site() && { links: links || site().databases, dirty: !!links, all: data.databases.map((d) => [d.id, d.name]), kind: site().current?.kind }, ({ links: now, dirty, all, kind }) => {
    const change = (next) => { links = next; document.activeElement?.blur(); databases.update(); };
    return [
      kind === 'static' && now.length ? h('p', { class: 'why' }, 'This website is plain files, which cannot use a database.') : null,
      now.map((l, i) => h('div', { class: 'line' },
        i === 0 && l.name === 'Default' ? h('span', { class: 'dim' }, 'Connection string Default') : h('input', { type: 'text', class: 'short', value: l.name, ariaLabel: 'Name of the connection string', placeholder: 'Name', onchange: (e) => change(now.map((x, j) => j === i ? { ...x, name: e.target.value.trim() } : x)) }),
        h('select', { ariaLabel: 'Database', onchange: (e) => change(now.map((x, j) => j === i ? { ...x, id: e.target.value } : x)) },
          all.map(([dbId, name]) => h('option', { value: dbId, selected: dbId === l.id }, name))),
        h('a', { href: '#db/' + l.id }, 'Open'),
        h('button', { class: 'plain push', onclick: () => change(now.filter((_, j) => j !== i)) }, 'Unlink'))),
      h('div', { class: 'line' },
        all.length && kind !== 'static' ? h('button', { onclick: () => change([...now, { name: now.length ? '' : 'Default', id: all[0][0] }]) }, now.length ? 'Link another database' : 'Link a database') : null,
        !all.length && kind !== 'static' ? h('a', { href: '#new-db' }, 'Add a database first') : null,
        dirty ? h('button', { class: 'main', onclick: async (e) => {
          if (await busy(e.target, 'Saving', () => call(`sites/${id}/databases`, now.map((l) => ({ name: l.name, databaseId: l.id }))), 'Databases saved.')) { links = null; databases.update(); }
        } }, 'Save and restart') : null,
        dirty ? h('button', { class: 'plain', onclick: () => change(null) }, 'Cancel') : null),
    ];
  });

  const text = h('textarea', { rows: 2, spellcheck: false, placeholder: 'Jwt__Key=…', ariaLabel: 'Settings to add or replace', autocapitalize: 'none' });
  const names = part(() => site()?.settings, (keys) => keys.length === 0 ? h('p', { class: 'dim' }, 'None') : keys.map((k) => h('div', { class: 'line' }, h('code', {}, k), h('span', { class: 'dim' }, 'set'),
    h('button', { class: 'plain push', onclick: async (e) => {
      if (await ask({ title: `Remove ${k}?`, text: 'Its value cannot be shown again. The app is restarted without it.', yes: 'Remove setting' })) busy(e.target, 'Removing', () => call(`sites/${id}/settings`, { remove: k }));
    } }, 'Remove'))), h('div', { class: 'wide' }));
  const settings = h('div', {}, names.el, text, h('div', { class: 'line' }, h('button', { onclick: async (e) => {
    if (!text.value.trim()) return text.focus();
    if (await busy(e.target, 'Saving', () => call(`sites/${id}/settings`, { text: text.value }), 'Settings saved.')) text.value = '';
  } }, 'Save settings'), h('span', { class: 'why' }, 'NAME=value, one per line. Values are never shown again.')));

  const unknown = part(() => site() && [site().fallback, site().showsPage], ([fallback, shows]) => [
    h('select', { ariaLabel: 'Addresses without a file', onchange: (e) => { e.target.blur(); busy(null, '', () => call(`sites/${id}/fallback`, { name: e.target.value }), 'Saved.'); } },
      [['auto', `Decide by itself (now: ${fallback !== 'auto' ? 'from the files' : shows ? 'the start page' : 'not found'})`], ['page', 'Show the start page, for apps with their own routes'], ['missing', 'Say that the page is not found']]
        .map(([v, t]) => h('option', { value: v, selected: v === fallback }, t)))]);

  const remove = h('div', {}, h('button', { class: 'plain', onclick: async (e) => {
    const s = site();
    const dbs = s.databases.map((l) => data.databases.find((d) => d.id === l.id)?.name).filter(Boolean);
    if (await ask({ title: `Remove ${s.name}?`, type: s.name, yes: 'Remove site',
      text: `This deletes its files, both versions, everything it saved in its own folder and its settings. It cannot be undone.${dbs.length ? `\n\nThe database ${dbs.join(' and ')} is kept.` : ''}` })
      && await busy(e.target, 'Removing', () => call(`sites/${id}/remove`, { name: s.name }), `${s.name} is removed.`)) location.hash = '#home';
  } }, 'Remove this site'));

  // Plain files use no database or settings, and a program decides itself about unknown pages.
  const forDatabases = section('Databases', databases.el), forSettings = section('Settings', settings), forUnknown = section('Unknown pages', unknown.el);
  const fitting = { update() {
    const s = site(), files = s?.current?.kind === 'static';
    if (!s) return;
    forDatabases.hidden = files && !s.databases.length && !links;
    forSettings.hidden = files && !s.settings.length;
    forUnknown.hidden = !files;
  } };

  const log = logBox(`sites/${id}/log`);
  const el = h('div', {}, h('div', { class: 'head' }, backLink(), title.el, state.el, buttons.el), chooser,
    h('div', { class: 'site' }, h('div', { class: 'sheet' },
      section('Version', version.el), section('Addresses', addresses.el), forDatabases, forSettings, forUnknown, section('', remove)), log.el));
  el.ondragover = (e) => { if ([...e.dataTransfer.types].includes('Files')) { e.preventDefault(); el.classList.add('over'); } };
  el.ondragleave = (e) => { if (!el.contains(e.relatedTarget)) el.classList.remove('over'); };
  el.ondrop = (e) => { e.preventDefault(); el.classList.remove('over'); if (e.dataTransfer.files[0]) upload(id, e.dataTransfer.files[0]); };
  return { title: site().name, el, update() { [fitting, title, state, buttons, version, addresses, databases, names, unknown, log].forEach((x) => x.update()); } };
}

const missing = (text) => ({ title: 'Site Host', el: h('div', { class: 'blank' }, backLink(), h('p', {}, text)), update() {} });

// ---- a new database ----

function newDatabasePage() {
  const name = h('input', { type: 'text', placeholder: 'luckywheel', maxLength: 40, ariaLabel: 'Name', autocapitalize: 'none', spellcheck: false });
  const add = h('button', { class: 'main', onclick: async () => {
    let made;
    if (await busy(add, 'Adding', async () => { made = await call('databases', { name: name.value }); })) location.hash = '#db/' + made.id;
  } }, 'Add database');
  name.onkeydown = (e) => { if (e.key === 'Enter') add.click(); };
  setTimeout(() => name.focus());
  return {
    title: 'Add database',
    el: h('div', {}, h('div', { class: 'head' }, backLink(), h('h1', {}, 'Add database')), h('div', { class: 'sheet' },
      section('Name', h('div', {}, h('div', { class: 'line' }, name, add),
        h('p', { class: 'why' }, 'It gets a login of its own, which can open this database and no other. Link it to a site on the page of that site.'))))),
    update() {},
  };
}

// ---- a database ----

function databasePage(id, schema, tableName) {
  const db = () => data.databases.find((d) => d.id === id);
  if (!db()) return missing('This database no longer exists.');
  const users = () => db().usedBy.map((u) => data.sites.find((s) => s.id === u)).filter(Boolean);
  const title = nameField(() => db()?.name, async (name) => {
    const list = users();
    if (list.length && !await ask({ title: `Rename to ${name}?`, text: `${list.map((s) => s.name).join(' and ')} will be restarted with the new name.`, yes: 'Rename' })) return false;
    return busy(null, '', () => call(`databases/${id}/rename`, { name }), 'Renamed.');
  });
  const state = part(() => db() && [db().size, users().map((s) => [s.id, s.name])], ([bytes, list]) => [bytes ? size(bytes) + ', ' : '',
    list.length ? 'used by ' : 'not used by any site', list.map(([sid, n], i) => [i ? ' and ' : '', h('a', { href: '#site/' + sid }, n)])], h('span', { class: 'dim' }));

  const replace = async (button, name, run) => {
    const list = users().map((s) => s.name);
    if (await ask({ title: `Replace everything in ${db().name}?`, type: db().name, yes: 'Replace',
      text: `All tables and rows are replaced by ${name}. What is there now is kept as a copy on this device (the last three are).${list.length ? `\n\n${list.join(' and ')} ${list.length === 1 ? 'stops' : 'stop'} for a moment.` : ''}` })
      && await busy(button, 'Loading', run, 'The database was replaced.')) { browser.reload(); }
  };
  const file = h('input', { type: 'file', accept: '.sql,text/plain,application/sql', hidden: true, onchange: () => {
    const chosen = file.files[0];
    if (chosen) replace(load, chosen.name, async () => {
      const body = new FormData(); body.append('file', chosen);
      const r = await fetch(`api/databases/${id}/import`, { method: 'POST', headers: { 'X-Site-Host': 'panel' }, body });
      if (!r.ok) throw new Error((await r.json().catch(() => null))?.error || `The upload failed (${r.status}).`);
    });
    file.value = '';
  } });
  const load = h('button', { onclick: () => file.click() }, 'Import');
  const save = h('button', { onclick: () => busy(save, 'Exporting', async () => {
    const r = await fetch(`api/databases/${id}/export`);
    if (!r.ok) throw new Error((await r.json().catch(() => null))?.error || 'The export failed.');
    download(await r.blob(), /filename="?([^";]+)/.exec(r.headers.get('Content-Disposition') || '')?.[1] || db().name + '.sql');
  }) }, 'Export');
  const drop = h('button', { class: 'plain', onclick: async () => {
    if (users().length) return say(`${users().map((s) => s.name).join(' and ')} still ${users().length === 1 ? 'uses' : 'use'} this database. Unlink it on the page of ${users().length === 1 ? 'that site' : 'those sites'} first.`, { wrong: true });
    const name = db().name;
    if (await ask({ title: `Delete ${name}?`, type: name, yes: 'Delete database', text: 'All its tables, rows and kept copies are deleted. This cannot be undone. Export it first if you may need it later.' })
      && await busy(drop, 'Deleting', () => call(`databases/${id}/remove`, { name }), `${name} is deleted.`)) location.hash = '#home';
  } }, 'Delete');

  const copies = part(() => db()?.copies, (list) => list.length === 0 ? [] : h('div', { class: 'tools copies' }, h('span', { class: 'dim' }, 'Kept from before an import:'),
    list.map((c) => h('span', { class: 'line' }, `${when(c.at)} (${size(c.size)})`,
      h('a', { href: `api/databases/${id}/copies/${encodeURIComponent(c.name)}`, download: c.name }, 'Download'),
      h('button', { class: 'plain', onclick: (e) => replace(e.target, `the copy of ${when(c.at)}`, () => call(`databases/${id}/copies/restore`, { name: c.name })) }, 'Put back')))));

  const browser = tableBrowser(id, schema, tableName);
  return {
    title: db().name,
    el: h('div', { class: 'full' }, h('div', { class: 'head' }, backLink(), title.el, state.el, h('div', { class: 'line' }, save, load, drop)), file, copies.el, browser.el),
    update() { [title, state, copies].forEach((x) => x.update()); },
  };
}

function download(blob, name) {
  const link = h('a', { href: URL.createObjectURL(blob), download: name });
  document.body.append(link); link.click(); link.remove();
  setTimeout(() => URL.revokeObjectURL(link.href), 60000);
}

function tableBrowser(id, schema, name) {
  const list = h('div', { class: 'tables' }), content = h('div', { class: 'content' }), pick = h('select', { class: 'tablepick', ariaLabel: 'Table', onchange: () => { location.hash = pick.value; } });
  const el = h('div', { class: 'data' }, list, content);
  const link = (t) => `#db/${id}/${encodeURIComponent(t.schema)}/${encodeURIComponent(t.name)}`;
  const label = (t) => (t.schema === 'public' ? '' : t.schema + '.') + t.name;
  const view = { page: 0, size: 50, sort: null, descending: false, filterColumn: '', filterHow: 'has', filterValue: '' };
  let result = null, chosen = new Set(), columnsFor = null;

  const where = { schema, table: name };
  const run = async (path, body) => call(`databases/${id}/${path}`, { ...where, ...body });

  async function start() {
    try {
      const tables = await read(`databases/${id}/tables`);
      if (!tables.length) { el.replaceChildren(h('div', { class: 'blank' }, h('p', {}, 'There are no tables yet. A site that uses this database makes them, or you import a file.'))); return; }
      if (!name) { history.replaceState(null, '', link(tables[0])); show(); return; }
      el.replaceChildren(list, content);
      list.replaceChildren(...tables.map((t) => h('a', { href: link(t), 'aria-current': t.schema === schema && t.name === name ? 'page' : null, title: t.view ? 'View' : size(t.size) },
        h('span', { class: 'clip' }, label(t)), h('span', {}, t.view ? 'view' : t.counted ? t.rows.toLocaleString() : ''))));
      pick.replaceChildren(...tables.map((t) => h('option', { value: link(t), selected: t.schema === schema && t.name === name }, label(t))));
      await fetchRows();
    } catch (e) { el.replaceChildren(h('div', { class: 'blank' }, h('p', { class: 'bad' }, e.message), h('button', { onclick: start }, 'Try again'))); }
  }

  const column = h('select', { ariaLabel: 'Column to search', onchange: () => { view.filterColumn = column.value; hows(); if (value.value || value.hidden) search(); } });
  const how = h('select', { ariaLabel: 'How to compare', onchange: () => { view.filterHow = how.value; value.hidden = ['empty', 'filled'].includes(how.value); if (value.hidden || value.value) search(); } });
  const value = h('input', { type: 'search', placeholder: 'Search', ariaLabel: 'Search for', onkeydown: (e) => { if (e.key === 'Enter') search(); }, onsearch: () => search() });
  function hows() {
    const options = [['has', 'contains'], ['is', 'is'], ['starts', 'starts with'], ...(view.filterColumn ? [['more', 'is more than'], ['less', 'is less than'], ['empty', 'is null'], ['filled', 'is not null']] : [])];
    if (!options.some(([v]) => v === view.filterHow)) view.filterHow = 'has';
    how.replaceChildren(...options.map(([v, t]) => h('option', { value: v, selected: v === view.filterHow }, t)));
    value.hidden = ['empty', 'filled'].includes(view.filterHow);
  }
  function search() { if (view.filterValue === value.value && !value.hidden && result && view.searched === JSON.stringify([view.filterColumn, view.filterHow, value.value])) return; view.searched = JSON.stringify([view.filterColumn, view.filterHow, value.value]); view.filterValue = value.value; view.page = 0; fetchRows(); }

  const position = h('span', { class: 'dim push' });
  const back = h('button', { onclick: () => { view.page--; fetchRows(); } }, 'Previous'), next = h('button', { onclick: () => { view.page++; fetchRows(); } }, 'Next');
  const addRow = h('button', { onclick: () => newRow() }, 'Add row');
  const deleteRows = h('button', { hidden: true, onclick: async () => {
    const rows = [...chosen];
    if (await ask({ title: `Delete ${many(rows.length, 'row', 'rows')}?`, text: `${rows.length === 1 ? 'It is' : 'They are'} removed from ${name} for good. This cannot be undone.`, yes: 'Delete ' + many(rows.length, 'row', 'rows') })
      && await busy(deleteRows, 'Deleting', () => run('rows/delete', { keys: rows.map((r) => r.key) }), `${many(rows.length, 'row', 'rows')} deleted.`)) fetchRows();
  } }, 'Delete');
  const grid = h('div', { class: 'grid', tabIndex: -1 });
  const about = h('p', { class: 'tools dim', hidden: true });
  content.append(h('div', { class: 'tools' }, pick, column, how, value, addRow, deleteRows, position, back, next), about, grid);

  let asked = 0;
  async function fetchRows() {
    const mine = ++asked;
    grid.setAttribute('aria-busy', 'true');
    try {
      const answer = await run('rows', view);
      if (mine !== asked) return;
      result = answer;
      if (columnsFor !== name) {
        columnsFor = name;
        column.replaceChildren(h('option', { value: '' }, 'Any column'), ...answer.columns.map((c) => h('option', { value: c.name }, c.name)));
        hows();
      }
      draw();
    } catch (e) { if (mine === asked) say(e.message, { wrong: true }); }
    finally { grid.removeAttribute('aria-busy'); }
  }

  const isNumber = (c) => /^(smallint|integer|bigint|numeric|real|double|money|oid)/.test(c.type);
  function draw() {
    chosen = new Set(); marked();
    const { rows, columns, total, page, size: per, editable, estimate } = result;
    const first = page * per + 1, last = page * per + rows.length;
    position.textContent = rows.length === 0 ? 'No rows' : `${first.toLocaleString()} to ${last.toLocaleString()} of ${total === null ? 'about ' + estimate.toLocaleString() : total.toLocaleString()}`;
    back.disabled = page === 0; next.disabled = total === null ? rows.length < per : last >= total;
    addRow.hidden = result.view;
    about.hidden = editable;
    about.textContent = result.view ? 'This is a view, so it can only be looked at.' : editable ? '' : 'This table has no primary key, so its rows cannot be told apart and changed here.';
    const all = h('input', { type: 'checkbox', ariaLabel: 'Choose all rows', onchange: () => { for (const box of grid.querySelectorAll('tbody input[type=checkbox]')) if (box.checked !== all.checked) box.click(); } });
    grid.replaceChildren(h('table', {},
      h('thead', {}, h('tr', {}, editable ? h('th', { class: 'sel' }, all) : null, columns.map((c) => h('th', { 'aria-sort': view.sort === c.name ? (view.descending ? 'descending' : 'ascending') : null },
        h('button', { title: 'Sort', onclick: () => { view.descending = view.sort === c.name && !view.descending; view.sort = c.name; view.page = 0; fetchRows(); } }, c.name, view.sort === c.name ? (view.descending ? ' ▾' : ' ▴') : ''),
        h('small', {}, c.type + (c.key ? ', key' : '')))))),
      h('tbody', {}, rows.map(drawRow))));
    grid.scrollTop = 0;
  }
  function marked() { deleteRows.hidden = chosen.size === 0; deleteRows.textContent = 'Delete ' + many(chosen.size, 'row', 'rows'); }
  function drawRow(row) {
    const tr = h('tr');
    if (result.editable) tr.append(h('td', { class: 'sel' }, h('input', { type: 'checkbox', ariaLabel: 'Choose row', onchange: (e) => { chosen[e.target.checked ? 'add' : 'delete'](row); tr.classList.toggle('chosen', e.target.checked); marked(); } })));
    result.columns.forEach((c, i) => tr.append(drawCell(row, c, i)));
    return tr;
  }
  function drawCell(row, c, i) {
    const text = row.cells[i], can = result.editable && !c.locked && !c.identity;
    const td = h('td', { class: (can ? 'can ' : '') + (isNumber(c) ? 'num' : ''), title: text !== null && text.length > 40 ? text : '' },
      h('span', { class: 'clip' + (text === null ? ' dim' : '') }, text === null ? 'null' : text === '' ? ' ' : text.replace(/\s*\n\s*/g, ' ') + (row.cut.includes(i) ? '…' : '')));
    if (can) { td.tabIndex = 0; td.onclick = () => edit(td, row, c, i); td.onkeydown = (e) => { if (e.key === 'Enter' && e.target === td) { e.preventDefault(); edit(td, row, c, i); } }; }
    return td;
  }

  async function edit(td, row, c, i) {
    if (td.classList.contains('editing')) return;
    grid.querySelector('td.editing')?.cancel();
    let old = row.cells[i];
    if (row.cut.includes(i)) {
      try { old = (await run('cell', { key: row.key, column: c.name })).value; } catch (e) { return say(e.message, { wrong: true }); }
    }
    const choices = c.choices || (c.type === 'boolean' ? ['true', 'false'] : null);
    const field = choices ? h('select', {}, choices.map((x) => h('option', { value: x, selected: x === old }, x)))
      : h('textarea', { value: old ?? '', rows: Math.min(8, Math.max(1, Math.ceil((old || '').length / 45), (old || '').split('\n').length)), spellcheck: false });
    field.ariaLabel = `New value for ${c.name}`;
    const close = () => td.replaceWith(drawCell(row, c, i));
    td.cancel = close;
    const store = async (value) => {
      if (value === old) return close();
      try {
        const answer = await run('cell/update', { key: row.key, column: c.name, value, old });
        apply(td.closest('tr'), row, answer.row);
        say(`Changed ${c.name}.`, { action: { name: 'Undo', run: async () => {
          try { fresh(await run('cell/update', { key: answer.row.key, column: c.name, value: old, old: answer.row.cut.includes(i) ? value : answer.row.cells[i] }), row); say('Changed back.'); }
          catch (e) { say(e.message, { wrong: true }); }
        } } });
      } catch (e) { say(e.message, { wrong: true }); field.focus(); }
    };
    const fresh = (answer) => { const at = result.rows.indexOf(row); if (at >= 0) apply(grid.querySelectorAll('tbody tr:not(.new)')[at], row, answer.row); };
    field.onkeydown = (e) => {
      e.stopPropagation();
      if (e.key === 'Escape') close();
      if (e.key === 'Enter' && !e.shiftKey) { e.preventDefault(); store(field.value); }
    };
    td.className = 'editing'; td.onclick = null; td.removeAttribute('tabindex');
    td.replaceChildren(field, h('div', { class: 'line' }, h('button', { class: 'main', onclick: () => store(field.value) }, 'Save'),
      c.nullable ? h('button', { onclick: () => store(null) }, 'Set null') : null, h('button', { class: 'plain', onclick: (e) => { e.stopPropagation(); close(); } }, 'Cancel')));
    field.focus(); field.select?.();
  }
  function apply(tr, row, changed) { Object.assign(row, changed); chosen.delete(row); marked(); tr?.replaceWith(drawRow(row)); }

  function newRow() {
    const body = grid.querySelector('tbody');
    if (body.querySelector('tr.new')) return body.querySelector('tr.new input, tr.new select')?.focus();
    const fields = result.columns.map((c) => {
      if (c.locked || c.identity) return null;
      const hint = !c.default ? (c.nullable ? 'null' : 'required') : c.default.startsWith('nextval(') ? 'next number' : /^'(.*)'::[^']*$/.exec(c.default)?.[1] ?? c.default;
      const choices = c.choices || (c.type === 'boolean' ? ['true', 'false'] : null);
      return choices ? h('select', { ariaLabel: c.name }, h('option', { value: '' }, hint), choices.map((x) => h('option', { value: x }, x)))
        : h('input', { type: 'text', placeholder: hint, ariaLabel: c.name, spellcheck: false });
    });
    const add = h('button', { class: 'main', onclick: async () => {
      // A field that was left empty is not sent, so the database fills in its default.
      const values = Object.fromEntries(result.columns.map((c, i) => [c.name, fields[i]?.value]).filter(([, v]) => v));
      try { await run('rows/add', { values }); say('Row added.'); fetchRows(); } catch (e) { say(e.message, { wrong: true }); }
    } }, 'Add');
    const cancel = h('button', { class: 'plain', onclick: () => tr.remove() }, 'Cancel');
    const actions = h('div', { class: 'line' }, add, cancel);
    const tr = h('tr', { class: 'new', onkeydown: (e) => { if (e.key === 'Enter' && e.target.matches('input')) add.click(); if (e.key === 'Escape') tr.remove(); } },
      result.editable ? h('td', { class: 'sel' }, actions) : null,
      result.columns.map((c, i) => h('td', {}, !result.editable && i === 0 ? actions : null, fields[i] || h('span', { class: 'dim' }, 'filled in'))));
    body.prepend(tr);
    grid.scrollTo(0, 0);
    (fields.find((f, i) => f && !result.columns[i].default) || fields.find(Boolean))?.focus();
  }

  start();
  return { el, reload: () => { columnsFor = null; start(); } };
}

// ---- moving between pages ----

function show() {
  const [kind = '', ...rest] = location.hash.slice(1).split('/').map(decodeURIComponent);
  document.body.dataset.page = kind === '' || kind === 'list' ? 'list' : 'page';
  current = kind === 'site' ? sitePage(rest[0]) : kind === 'db' ? databasePage(...rest) : kind === 'new-site' ? newSitePage() : kind === 'new-db' ? newDatabasePage() : homePage();
  $('#page').replaceChildren(current.el);
  $('#page').scrollTop = 0;
  document.title = current.title + ' - Site Host';
  rail.update(); current.update();
}

async function refresh() {
  try { data = await read('overview'); } catch { return; } // the next round shows it
  rail.update(); current?.update();
}

addEventListener('hashchange', show);
refresh().then(show);
setInterval(() => { if (!document.hidden) refresh(); }, 2500);
