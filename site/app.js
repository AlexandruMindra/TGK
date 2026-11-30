// TGK site: the visitor's platform first, the latest release and the changelogs live from GitHub, and the state of
// this sync server (same origin, /api/info). No third-party code; everything degrades to the static page.
'use strict';

const REPO = 'AlexandruMindra/TGK';
const RAW = `https://raw.githubusercontent.com/${REPO}/main/`;
const BLOB = `https://github.com/${REPO}/blob/main/`;
const LOGS = {
  app: { file: 'CHANGELOG.md', unreleased: 'In the nightly build' },
  server: { file: 'docs/SERVER-CHANGELOG.md', unreleased: 'Not released yet' },
};
const FIRST_VERSIONS = 3; // shown before "Show older versions" (Unreleased does not count)

// ---------- platform ----------

function detectOs() {
  const p = (navigator.userAgentData && navigator.userAgentData.platform) || navigator.platform || '';
  const ua = navigator.userAgent || '';
  if (/win/i.test(p) || /Windows/.test(ua)) return 'windows';
  if (/mac/i.test(p) || /Mac OS X/.test(ua)) return /iPhone|iPad/.test(ua) ? null : 'mac';
  if (/linux/i.test(p) && !/Android/.test(ua)) return 'linux';
  return null;
}

function highlightPlatform() {
  const os = detectOs();
  const card = os && document.querySelector(`.dl[data-os="${os}"]`);
  if (!card) return;
  card.classList.add('mine');
  card.parentElement.prepend(card);
  const primary = card.querySelector('.btn-primary');
  const hero = document.getElementById('hero-download');
  hero.href = primary.href;
  document.getElementById('hero-download-label').textContent =
    `Download for ${card.querySelector('h3').textContent}`;
}

// ---------- latest release ----------

async function latestRelease() {
  try {
    const r = await fetch(`https://api.github.com/repos/${REPO}/releases/latest`, { headers: { Accept: 'application/vnd.github+json' } });
    if (!r.ok) return;
    const release = await r.json();
    if (typeof release.tag_name !== 'string') return;
    const version = release.tag_name.replace(/^v/, '');
    const date = release.published_at ? formatDate(release.published_at.slice(0, 10)) : '';
    document.getElementById('hero-version').textContent = `Version ${version}${date ? ` · ${date}` : ''} · Windows · Linux · macOS`;
    const line = document.getElementById('release-line');
    line.textContent = '';
    line.append(`TGK ${version}${date ? `, released ${date}` : ''}. TGK updates itself, checksum-verified. `);
    const notes = document.createElement('a');
    notes.href = `https://github.com/${REPO}/releases/tag/${encodeURIComponent(release.tag_name)}`;
    notes.rel = 'noopener';
    notes.textContent = 'Release notes';
    line.append(notes);
  } catch {
    // Offline or rate-limited: the static text stays.
  }
}

// ---------- this sync server ----------

async function serverStatus() {
  const box = document.getElementById('server-status');
  try {
    const r = await fetch('/api/info', { cache: 'no-store' });
    if (!r.ok) throw new Error(String(r.status));
    const info = await r.json();
    if (info.name !== 'tgk-server') return;
    document.getElementById('server-host').textContent = location.host;
    document.getElementById('server-detail').textContent =
      `online · tgk-server ${info.version}${info.registrationOpen ? ' · open registration' : ' · by invitation'}`;
    box.hidden = false;
  } catch {
    if (location.protocol !== 'https:') return; // a local preview has no server
    document.getElementById('server-host').textContent = location.host;
    document.getElementById('server-detail').textContent = 'not answering right now';
    box.classList.add('down');
    box.hidden = false;
  }
}

// ---------- changelog ----------

const cache = new Map();
let current = 'app';
let expanded = false;

async function loadLog(which) {
  if (!cache.has(which)) {
    const r = await fetch(RAW + LOGS[which].file, { cache: 'no-cache' });
    if (!r.ok) throw new Error(`HTTP ${r.status}`);
    cache.set(which, parseChangelog(await r.text(), LOGS[which].file));
  }
  return cache.get(which);
}

/** Splits a Keep-a-Changelog file into versions: { name, date, body: string[] }, newest first. */
function parseChangelog(text, file) {
  const lines = text.replace(/\r\n?/g, '\n').split('\n');
  const refs = new Map();
  for (const l of lines) {
    const m = /^\[([^\]]+)\]:\s*(\S+)/.exec(l);
    if (m) refs.set(m[1], m[2]);
  }
  const versions = [];
  let v = null;
  for (const l of lines) {
    const h = /^##\s+\[([^\]]+)\](?:\s*-\s*(\d{4}-\d{2}-\d{2}))?/.exec(l);
    if (h) {
      v = { name: h[1], date: h[2] || null, body: [], link: refs.get(h[1]) || null, file };
      versions.push(v);
      continue;
    }
    if (v && !/^\[[^\]]+\]:\s/.test(l)) v.body.push(l);
  }
  return versions.filter(x => x.body.some(l => l.trim() !== ''));
}

function escapeHtml(s) {
  return s.replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
}

/** A link target that is safe to put in href: https only; paths relative to the changelog become GitHub links. */
function safeHref(target, file) {
  if (/^https:\/\//i.test(target)) return target;
  if (/^[a-z][a-z0-9+.-]*:/i.test(target) || target.startsWith('//')) return null; // javascript:, data:, http:, …
  const base = file.includes('/') ? file.slice(0, file.lastIndexOf('/') + 1) : '';
  const parts = (base + target).split('/');
  const out = [];
  for (const p of parts) {
    if (p === '..') out.pop();
    else if (p !== '.' && p !== '') out.push(p);
  }
  return BLOB + out.map(encodeURIComponent).join('/').replace(/%23/g, '#');
}

/** Inline Markdown: `code`, **bold** (which may contain code), [text](target). Everything else is text. */
function inline(text, file) {
  // Code spans become placeholders first, so bold and links may wrap them and nothing inside them is formatted.
  const codes = [];
  let html = escapeHtml(text.replace(/`([^`]*)`/g, (_, code) => `\u0000${codes.push(code) - 1}\u0000`));
  html = html.replace(/\*\*(.+?)\*\*/g, '<strong>$1</strong>');
  html = html.replace(/\[([^\]]+)\]\(([^)\s]+)\)/g, (_, label, target) => {
    const href = safeHref(target.replace(/&amp;/g, '&'), file);
    return href ? `<a href="${escapeHtml(href)}" rel="noopener">${label}</a>` : label;
  });
  return html.replace(/\u0000(\d+)\u0000/g, (_, i) => `<code>${escapeHtml(codes[Number(i)])}</code>`);
}

/** A version's body: ### headings, "- " items (with indented continuation lines and nested items), paragraphs. */
function renderBody(body, file) {
  const out = [];
  let para = [];
  let list = null; // { items: [{ text, sub: [] }] }
  const flushPara = () => { if (para.length) out.push(`<p>${inline(para.join(' '), file)}</p>`); para = []; };
  const flushList = () => {
    if (!list) return;
    out.push('<ul>' + list.items.map(it => `<li>${inline(it.text, file)}${it.sub.length ? '<ul>' + it.sub.map(s => `<li>${inline(s, file)}</li>`).join('') + '</ul>' : ''}</li>`).join('') + '</ul>');
    list = null;
  };
  for (const raw of body) {
    const line = raw.replace(/\s+$/, '');
    let m;
    if (line.trim() === '') { flushPara(); continue; }
    if ((m = /^###\s+(.*)/.exec(line))) { flushPara(); flushList(); out.push(`<h4>${inline(m[1], file)}</h4>`); continue; }
    if ((m = /^- (.*)/.exec(line))) { flushPara(); (list ??= { items: [] }).items.push({ text: m[1], sub: [] }); continue; }
    if (list && (m = /^\s{2,}- (.*)/.exec(line))) { list.items.at(-1).sub.push(m[1]); continue; }
    if (list && /^\s+\S/.test(line)) {
      const it = list.items.at(-1);
      if (it.sub.length) it.sub[it.sub.length - 1] += ' ' + line.trim();
      else it.text += ' ' + line.trim();
      continue;
    }
    flushList();
    para.push(line.trim());
  }
  flushPara();
  flushList();
  return out.join('');
}

function formatDate(iso) {
  const d = new Date(`${iso}T00:00:00Z`);
  return isNaN(d) ? iso : d.toLocaleDateString('en-GB', { day: 'numeric', month: 'long', year: 'numeric', timeZone: 'UTC' });
}

function renderVersion(v, which) {
  const unreleased = v.name.toLowerCase() === 'unreleased';
  const title = unreleased ? 'Unreleased' : (which === 'server' ? `tgk-server ${v.name}` : `TGK ${v.name}`);
  const article = document.createElement('article');
  article.className = 'release';
  const href = !unreleased && v.link && /^https:\/\//.test(v.link) ? v.link : null;
  article.innerHTML =
    `<div class="release-head"><h3>${href ? `<a href="${escapeHtml(href)}" rel="noopener">${escapeHtml(title)}</a>` : escapeHtml(title)}</h3>` +
    (unreleased ? `<span class="tag">${escapeHtml(LOGS[which].unreleased)}</span>` : v.date ? `<time datetime="${v.date}">${formatDate(v.date)}</time>` : '') +
    `</div>${renderBody(v.body, v.file)}`;
  return article;
}

async function showLog(which) {
  current = which;
  const log = document.getElementById('log');
  const more = document.getElementById('log-more');
  document.getElementById('log-source').href = BLOB + LOGS[which].file;
  for (const tab of document.querySelectorAll('.tab'))
    tab.setAttribute('aria-selected', String(tab.dataset.log === which));
  let versions;
  try {
    versions = await loadLog(which);
  } catch {
    if (current !== which) return;
    log.innerHTML = '<p class="log-status">The changelog could not be loaded from GitHub right now.</p>';
    more.hidden = true;
    return;
  }
  if (current !== which) return;
  const released = versions.filter(v => v.name.toLowerCase() !== 'unreleased');
  const unreleased = versions.filter(v => v.name.toLowerCase() === 'unreleased');
  const shown = [...unreleased, ...(expanded ? released : released.slice(0, FIRST_VERSIONS))];
  log.replaceChildren(...shown.map(v => renderVersion(v, which)));
  more.hidden = expanded || released.length <= FIRST_VERSIONS;
}

function setUpChangelog() {
  for (const tab of document.querySelectorAll('.tab')) {
    tab.addEventListener('click', () => { expanded = false; showLog(tab.dataset.log); });
    tab.addEventListener('keydown', e => {
      if (e.key !== 'ArrowRight' && e.key !== 'ArrowLeft') return;
      const tabs = [...document.querySelectorAll('.tab')];
      const next = tabs[(tabs.indexOf(tab) + (e.key === 'ArrowRight' ? 1 : tabs.length - 1)) % tabs.length];
      next.focus();
      next.click();
    });
  }
  document.getElementById('log-more').addEventListener('click', () => { expanded = true; showLog(current); });
  // Load when the section comes near, not on every page view.
  const section = document.getElementById('changelog');
  if ('IntersectionObserver' in window) {
    const seen = new IntersectionObserver(entries => {
      if (entries.some(e => e.isIntersecting)) { seen.disconnect(); showLog('app'); }
    }, { rootMargin: '600px' });
    seen.observe(section);
  } else {
    showLog('app');
  }
}

highlightPlatform();
latestRelease();
serverStatus();
setUpChangelog();
