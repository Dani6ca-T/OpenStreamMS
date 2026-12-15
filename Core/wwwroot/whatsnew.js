'use strict';
// ── Novedades de la versión ──────────────────────────────────────────────────
// Ventana por pasos que presenta lo nuevo de una versión mayor. Se abre sola una vez por
// versión (WHATS_NEW_VERSION) al entrar en el panel, y luego desde la píldora «2.4» de la barra
// y desde «Más». Mismo lenguaje visual que la guía (guide.js): clases guide-* y ga-*.
// Depende de app.js (t, esc, uiIcon, show, hide, byId, openSettingsModal) y guide.js (guidePoint).

const WHATS_NEW_VERSION = '2.4';
const WHATS_NEW_KEY = 'openstreamms.whatsNewSeen';
const WN_STEPS = ['intro', 'pads', 'network', 'more'];
let wnStep = 0;

function whatsNewSeen() {
  try { return localStorage.getItem(WHATS_NEW_KEY) === WHATS_NEW_VERSION; } catch { return true; }
}

function markWhatsNewSeen() {
  try { localStorage.setItem(WHATS_NEW_KEY, WHATS_NEW_VERSION); } catch { /* sin almacenamiento: se verá otra vez */ }
  byId('wn-badge')?.classList.remove('wn-badge-new');
}

// «No volver a mostrar hasta que haya novedades»: se guarda en el servicio, así vale para cualquier
// navegador o equipo; con otra WHATS_NEW_VERSION vuelve a abrirse sola una vez.
async function dismissWhatsNew() {
  closeWhatsNew();
  const res = await api('PUT', '/api/settings/whatsnew', { version: WHATS_NEW_VERSION });
  if (res && !res.ok) toast(await I18n.responseError(res) || t('toast.connectionError'), true);
}

async function whatsNewDismissedOnServer() {
  try {
    const res = await fetch('/api/settings', { credentials: 'same-origin', cache: 'no-store' });
    if (!res.ok) return false;
    return (await res.json()).whatsNewDismissed === WHATS_NEW_VERSION;
  } catch { return false; }
}

function openWhatsNew(step = 0) {
  wnStep = Math.max(0, Math.min(WN_STEPS.length - 1, step));
  document.querySelectorAll('.nav-pop').forEach(p => p.classList.add('hidden'));
  show('whatsnew-modal');
  renderWhatsNew(0);
}

function closeWhatsNew() {
  hide('whatsnew-modal');
  markWhatsNewSeen();
}

function wnGo(step) {
  if (step < 0 || step >= WN_STEPS.length || step === wnStep) return;
  const dir = step > wnStep ? 1 : -1;
  wnStep = step;
  renderWhatsNew(dir);
}

// Cierra y lleva a la función: la novedad se prueba al momento.
function wnTry(action) {
  closeWhatsNew();
  if (action === 'network') openSettingsModal('network');
}

function renderWhatsNew(dir) {
  const id = WN_STEPS[wnStep];
  const body = byId('whatsnew-body');
  body.innerHTML = `<div class="guide-step wn-step wn-step-${id} ${dir > 0 ? 'guide-in-next' : dir < 0 ? 'guide-in-prev' : 'guide-in'}">${WN_RENDER[id]()}</div>`;
  byId('whatsnew-dots').innerHTML = WN_STEPS.map((s, i) =>
    `<button type="button" class="guide-dot${i === wnStep ? ' active' : ''}${i < wnStep ? ' done' : ''}"
       onclick="wnGo(${i})" aria-label="${esc(t('wn.' + s + '.nav'))}" title="${esc(t('wn.' + s + '.nav'))}"></button>`).join('');
  byId('whatsnew-progress').style.setProperty('--p', `${(wnStep / (WN_STEPS.length - 1)) * 100}%`);
  byId('whatsnew-back').disabled = wnStep === 0;
  const last = wnStep === WN_STEPS.length - 1;
  byId('whatsnew-next').textContent = t(last ? 'wn.finish' : 'guide.next');
  byId('whatsnew-next').onclick = last ? closeWhatsNew : () => wnGo(wnStep + 1);
  byId('whatsnew-step-label').textContent = t('guide.stepOf', { n: wnStep + 1, total: WN_STEPS.length });
}

const wnPoints = (prefix, icons) => `<ul class="guide-points wn-points">${icons.map((icon, i) =>
  guidePoint(icon, t(`${prefix}.p${i + 1}t`), t(`${prefix}.p${i + 1}`), i)).join('')}</ul>`;

const wnCta = (action, label, ghost) =>
  `<div class="wn-cta"><button type="button" class="btn ${ghost ? 'btn-ghost' : 'btn-primary'} wn-cta-btn" onclick="wnTry('${action}')">${esc(label)}<span aria-hidden="true">→</span></button></div>`;

const WN_RENDER = {
  intro: () => `
    <div class="wn-hero">
      ${WN_ART.intro}
      <div class="wn-hero-num" aria-hidden="true">2.4</div>
    </div>
    <h2 class="guide-title wn-title">${esc(t('wn.intro.title'))}</h2>
    <p class="guide-lead">${esc(t('wn.intro.lead'))}</p>
    <div class="wn-teasers">
      <button type="button" class="guide-choice wn-teaser" style="--i:0" onclick="wnGo(1)">
        ${uiIcon('gamepad')}<b>${esc(t('wn.pads.nav'))}</b><span>${esc(t('wn.intro.pads'))}</span></button>
      <button type="button" class="guide-choice wn-teaser" style="--i:1" onclick="wnGo(2)">
        ${uiIcon('web')}<b>${esc(t('wn.network.nav'))}</b><span>${esc(t('wn.intro.network'))}</span></button>
      <button type="button" class="guide-choice wn-teaser" style="--i:2" onclick="wnGo(3)">
        ${uiIcon('screen')}<b>${esc(t('wn.more.nav'))}</b><span>${esc(t('wn.intro.more'))}</span></button>
    </div>`,

  pads: () => `
    <div class="guide-hero wn-art-wrap">${WN_ART.pads}</div>
    <span class="wn-kicker">${esc(t('wn.kicker.star'))}</span>
    <h2 class="guide-title wn-title">${esc(t('wn.pads.title'))}</h2>
    <p class="guide-lead">${esc(t('wn.pads.lead'))}</p>
    ${wnPoints('wn.pads', ['link', 'gamepad', 'users', 'restart'])}
    <p class="guide-tip">${uiIcon('gamepad')}<span>${esc(t('wn.pads.note'))}</span></p>`,

  network: () => `
    <div class="guide-hero wn-art-wrap">${WN_ART.network}</div>
    <h2 class="guide-title wn-title">${esc(t('wn.network.title'))}</h2>
    <p class="guide-lead">${esc(t('wn.network.lead'))}</p>
    ${wnPoints('wn.network', ['pc', 'users', 'web'])}
    ${wnCta('network', t('wn.network.cta'))}`,

  more: () => `
    <h2 class="guide-title wn-title">${esc(t('wn.more.title'))}</h2>
    <p class="guide-lead">${esc(t('wn.more.lead'))}</p>
    <div class="wn-grid">
      ${[['screen', 'display'], ['download', 'ext'], ['gear', 'general']].map(([icon, k], i) => `
        <div class="guide-action wn-mini" style="--i:${i}">${uiIcon(icon)}<b>${esc(t(`wn.more.${k}T`))}</b><span>${esc(t(`wn.more.${k}`))}</span></div>`).join('')}
      <a class="guide-action wn-mini wn-discord" style="--i:3" href="https://discord.gg/uAu9WWqzw" target="_blank" rel="noopener">
        <svg class="ui-icon" viewBox="0 0 24 24" aria-hidden="true"><path fill="currentColor" stroke="none" d="M20.3 4.4A19.6 19.6 0 0 0 15.4 3l-.6 1.3a18.2 18.2 0 0 0-5.6 0L8.6 3a19.5 19.5 0 0 0-4.9 1.5C.6 9.1-.3 13.7.1 18.2a19.7 19.7 0 0 0 6 3l1.3-2.1c-.7-.3-1.4-.6-2-1l.5-.4a14 14 0 0 0 12.2 0l.5.4c-.6.4-1.3.7-2 1l1.3 2.1a19.6 19.6 0 0 0 6-3c.5-5.2-.9-9.8-3.6-13.8zM8.1 15.4c-1.2 0-2.2-1.1-2.2-2.4s1-2.4 2.2-2.4 2.2 1.1 2.2 2.4-1 2.4-2.2 2.4zm7.8 0c-1.2 0-2.2-1.1-2.2-2.4s1-2.4 2.2-2.4 2.2 1.1 2.2 2.4-1 2.4-2.2 2.4z"/></svg>
        <b>${esc(t('wn.more.discordT'))}</b><span>${esc(t('wn.more.discord'))}</span></a>
    </div>`,
};

// Ilustraciones: SVG en línea con los colores del tema y las animaciones ga-* de la guía.
const WN_ART = {
  intro: `<svg class="wn-hero-art" viewBox="0 0 320 170" aria-hidden="true">
      <circle class="ga-ring wn-ring" cx="160" cy="85" r="44"/><circle class="ga-ring wn-ring ga-d1" cx="160" cy="85" r="44"/><circle class="ga-ring wn-ring ga-d2" cx="160" cy="85" r="44"/>
      <circle class="wn-orbit" cx="160" cy="85" r="70"/>
      <g class="wn-orbiter"><circle cx="230" cy="85" r="5"/></g>
      <path class="wn-spark" d="M58 40l3 8 8 3-8 3-3 8-3-8-8-3 8-3z"/>
      <path class="wn-spark wn-s2" d="M262 32l2 6 6 2-6 2-2 6-2-6-6-2 6-2z"/>
      <path class="wn-spark wn-s3" d="M270 128l2.5 7 7 2.5-7 2.5-2.5 7-2.5-7-7-2.5 7-2.5z"/>
      <path class="wn-spark wn-s4" d="M44 120l2 5 5 2-5 2-2 5-2-5-5-2 5-2z"/>
    </svg>`,

  // Un mando Bluetooth que va a una sola de las tres sesiones; las otras no lo ven.
  pads: `<svg class="guide-art wn-art" viewBox="0 0 300 160" aria-hidden="true">
      <circle class="ga-ring" style="transform-origin:70px 80px" cx="70" cy="80" r="18"/>
      <circle class="ga-ring ga-d1" style="transform-origin:70px 80px" cx="70" cy="80" r="18"/>
      <path class="wn-pad" d="M50 64h40a10 10 0 0 1 10 12l-5 20a6 6 0 0 1-11 1l-5-10h-18l-5 10a6 6 0 0 1-11-1l-5-20a10 10 0 0 1 10-12z"/>
      <path class="ga-line" d="M56 76h8M60 72v8"/>
      <circle class="ga-fill" cx="82" cy="73" r="2.2"/><circle class="ga-fill" cx="88" cy="79" r="2.2"/>
      <path class="ga-flow" d="M106 80 C150 80 160 80 196 80"/>
      <rect class="ga-win" x="200" y="14" width="84" height="40" rx="4"/>
      <rect class="ga-dev wn-tv" x="200" y="60" width="84" height="40" rx="4"/>
      <rect class="wn-tile wn-t2" x="206" y="66" width="72" height="28" rx="3"/>
      <rect class="ga-win ga-d2" x="200" y="106" width="84" height="40" rx="4"/>
    </svg>`,

  // El panel en el PC y en el móvil, conectados por la red de casa.
  network: `<svg class="guide-art wn-art" viewBox="0 0 300 160" aria-hidden="true">
      <rect class="ga-dev wn-tv" x="16" y="18" width="150" height="96" rx="8"/>
      <path class="ga-line" d="M71 136h40M91 114v22"/>
      <rect class="wn-tile wn-t1" x="26" y="28" width="60" height="34" rx="3"/>
      <rect class="wn-tile wn-t2" x="92" y="28" width="64" height="34" rx="3"/>
      <rect class="wn-tile wn-t3" x="26" y="68" width="130" height="36" rx="3"/>
      <path class="ga-flow" d="M170 66 C196 54 210 62 232 70"/>
      <circle class="ga-ring" style="transform-origin:254px 82px" cx="254" cy="82" r="20"/>
      <rect class="ga-dev wn-tv" x="232" y="36" width="44" height="92" rx="8"/>
      <path class="ga-line" d="M248 120h12"/>
      <rect class="wn-tile wn-t1" x="238" y="46" width="32" height="18" rx="2"/>
      <rect class="wn-tile wn-t3" x="238" y="68" width="32" height="40" rx="2"/>
    </svg>`,
};

document.addEventListener('keydown', e => {
  if (byId('whatsnew-modal')?.classList.contains('hidden') !== false) return;
  if (e.target.closest('input, select, textarea')) return;
  if (e.key === 'ArrowRight') wnGo(wnStep + 1);
  if (e.key === 'ArrowLeft')  wnGo(wnStep - 1);
});

window.addEventListener('langchange', () => {
  if (!byId('whatsnew-modal').classList.contains('hidden')) renderWhatsNew(0);
});

// Al entrar: la primera vez con esta versión se abre sola (salvo si se pidió la guía por enlace).
// /#whatsnew la abre siempre.
document.addEventListener('DOMContentLoaded', async () => {
  if (!await I18n.ready) return;
  if (location.hash === '#whatsnew') { openWhatsNew(); return; }
  let seen = whatsNewSeen();
  if (!seen && await whatsNewDismissedOnServer()) { markWhatsNewSeen(); seen = true; }
  if (!seen) byId('wn-badge')?.classList.add('wn-badge-new');
  if (seen || /^#guide/.test(location.hash)) return;
  setTimeout(() => {
    if (document.querySelector('.modal-backdrop:not(.hidden)')) return;   // otra ventana abierta: ya se verá desde la píldora
    openWhatsNew();
  }, 700);
});
