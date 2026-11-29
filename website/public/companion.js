// The jetpack companion: the Accountant mascot (as in bot.html) with the app's jetpack, flying beside the visitor's
// cursor. When the cursor comes near anything with a data-bot-say attribute, he turns, points at it and says what it
// is in a speech bubble in the brand's style. He is drawn in a small transparent canvas that moves with him, so the
// page underneath is never covered or blocked (pointer-events: none throughout).
//
// Touch screens: a tap is where he flies to. Reduced motion: he stays docked in the corner and only points and talks.
// Hidden tab: nothing is drawn.
import * as THREE from 'three';
import { RoundedBoxGeometry } from 'three/addons/geometries/RoundedBoxGeometry.js';

const reduceMotion = matchMedia('(prefers-reduced-motion: reduce)').matches;
// ?botdebug in the address: log what he does, and expose his state as window.pbCompanion.
const debug = new URLSearchParams(location.search).has('botdebug');
const log = (...args) => { if (debug) console.log('[companion]', ...args); };

// ---------- The stage: a small canvas that travels with the bot, and his speech bubble
const css = document.createElement('style');
css.textContent = `
  .pb-companion { position: fixed; left: 0; top: 0; z-index: 60; pointer-events: none; will-change: transform; }
  .pb-companion canvas { display: block; width: 100%; height: 100%; }
  .pb-bubble { position: fixed; left: 0; top: 0; z-index: 61; pointer-events: none; max-width: 260px;
    padding: 9px 14px; border-radius: 16px; border: 2px solid transparent; color: #F3F7FF;
    font: 600 14px/1.4 Inter, "Segoe UI", system-ui, sans-serif; box-shadow: 0 6px 18px rgba(0,0,0,.35);
    background: linear-gradient(#18213F, #0B1020) padding-box, linear-gradient(90deg, #2DD4BF, #4F8CFF, #A78BFA) border-box;
    opacity: 0; transform: translate3d(0,0,0) scale(.92); transition: opacity .18s ease, scale .18s ease; will-change: transform; }
  .pb-bubble.on { opacity: 1; scale: 1; }
  .pb-bubble .later { color: transparent; }
  .pb-bubble svg { position: absolute; width: 22px; height: 14px; overflow: visible; }
  .pb-pointed { outline: 2px solid rgba(45, 212, 191, .85); outline-offset: 4px; border-radius: inherit;
    box-shadow: 0 0 26px rgba(45, 212, 191, .28); transition: outline-color .2s, box-shadow .2s; }
`;
document.head.appendChild(css);

const holder = document.createElement('div');
holder.className = 'pb-companion';
holder.setAttribute('aria-hidden', 'true');
document.body.appendChild(holder);
const bubble = document.createElement('div');
bubble.className = 'pb-bubble';
bubble.setAttribute('aria-hidden', 'true');
document.body.appendChild(bubble);
const tailSvg = '<svg viewBox="0 0 22 14"><defs><linearGradient id="pbTail" x1="0" x2="1"><stop offset="0" stop-color="#2DD4BF"/><stop offset=".5" stop-color="#4F8CFF"/><stop offset="1" stop-color="#A78BFA"/></linearGradient></defs><path d="M1 0 L11 13 L21 0" fill="#0B1020" stroke="url(#pbTail)" stroke-width="2" stroke-linejoin="round"/></svg>';

const renderer = new THREE.WebGLRenderer({ antialias: true, alpha: true, powerPreference: 'low-power' });
renderer.setPixelRatio(Math.min(devicePixelRatio || 1, 2));
renderer.setClearColor(0x000000, 0);
renderer.toneMapping = THREE.ACESFilmicToneMapping;
renderer.toneMappingExposure = 1.1;
holder.appendChild(renderer.domElement);

const scene = new THREE.Scene();
// The camera looks at the bot's middle; he turns, leans and banks about it.
const CENTRE = 1.3, VIEW_DISTANCE = 7, FOV = 30;
const camera = new THREE.PerspectiveCamera(FOV, 1, 0.1, 50);
camera.position.set(0, 0, VIEW_DISTANCE);
camera.lookAt(0, 0, 0);
const VISIBLE_UNITS = 2 * VIEW_DISTANCE * Math.tan(THREE.MathUtils.degToRad(FOV / 2));
scene.add(new THREE.HemisphereLight(0xbcc8ff, 0x1a1030, 0.9));
const key = new THREE.DirectionalLight(0xffffff, 1.15); key.position.set(-4, 6, 6); scene.add(key);
const rim = new THREE.DirectionalLight(0x9b7bfa, 1.2); rim.position.set(3, 3, -5); scene.add(rim);

// ---------- The Accountant (bot.html's numbers) with the app's jetpack (PersonaBot.UI/Mascot/MascotModel.cs)
const TEAL = 0x14B8A6, TEAL_HEAD = 0x1FC2B0, TEAL_DARK = 0x0E8C7E, TEAL_LEG = 0x0B6B61, LIGHT = 0xB6F4EC;
const SUIT = 0x0F2E2B, SHIRT = 0xE6FFFB;
const plastic = (color) => new THREE.MeshPhysicalMaterial({ color, roughness: 0.38, clearcoat: 0.7, clearcoatRoughness: 0.25 });
const glow = (color, intensity) => new THREE.MeshStandardMaterial({ color, emissive: color, emissiveIntensity: intensity });
const puff = (() => {
  const c = document.createElement('canvas'); c.width = c.height = 64;
  const g = c.getContext('2d');
  const grad = g.createRadialGradient(32, 32, 0, 32, 32, 32);
  grad.addColorStop(0, 'rgba(255,255,255,1)'); grad.addColorStop(0.35, 'rgba(255,255,255,0.45)'); grad.addColorStop(1, 'rgba(255,255,255,0)');
  g.fillStyle = grad; g.fillRect(0, 0, 64, 64);
  const t = new THREE.CanvasTexture(c); t.colorSpace = THREE.SRGBColorSpace; return t;
})();
const halo = (color, size, opacity) => {
  const s = new THREE.Sprite(new THREE.SpriteMaterial({ map: puff, color, transparent: true, opacity, blending: THREE.AdditiveBlending, depthWrite: false }));
  s.scale.setScalar(size); return s;
};

// pivot: the point he turns about (his middle); bot: the model, feet at its origin.
const pivot = new THREE.Group(); scene.add(pivot);
const bot = new THREE.Group(); bot.position.y = -CENTRE; pivot.add(bot);
const legs = [];
for (const side of [-1, 1]) {
  const hip = new THREE.Group(); hip.position.set(side * 0.2, 0.42, 0); bot.add(hip);
  const leg = new THREE.Mesh(new THREE.CapsuleGeometry(0.11, 0.18, 6, 12), plastic(TEAL_LEG)); leg.position.y = -0.18; hip.add(leg);
  const foot = new THREE.Mesh(new RoundedBoxGeometry(0.3, 0.14, 0.38, 4, 0.07), plastic(SUIT)); foot.position.set(0, -0.35, 0.06); hip.add(foot);
  legs.push(hip);
}
const body = new THREE.Group(); body.position.y = 0.42; bot.add(body);
const torso = new THREE.Mesh(new RoundedBoxGeometry(0.86, 0.74, 0.62, 6, 0.24), plastic(TEAL)); torso.position.y = 0.37; body.add(torso);
const waistcoat = new THREE.Mesh(new RoundedBoxGeometry(0.66, 0.6, 0.05, 4, 0.12), plastic(SUIT)); waistcoat.position.set(0, 0.34, 0.3); body.add(waistcoat);
const shirtShape = new THREE.Shape(); shirtShape.moveTo(-0.15, 0); shirtShape.lineTo(0.15, 0); shirtShape.lineTo(0, -0.3); shirtShape.closePath();
const shirt = new THREE.Mesh(new THREE.ShapeGeometry(shirtShape), new THREE.MeshStandardMaterial({ color: SHIRT, roughness: 0.6 })); shirt.position.set(0, 0.64, 0.33); body.add(shirt);
const bowtie = new THREE.Group(); bowtie.position.set(0, 0.6, 0.345); body.add(bowtie);
for (const side of [-1, 1]) {
  const wing = new THREE.Mesh(new THREE.ConeGeometry(0.075, 0.13, 3), plastic(SUIT)); wing.rotation.z = side * Math.PI / 2; wing.position.x = side * 0.065; bowtie.add(wing);
}
bowtie.add(new THREE.Mesh(new THREE.SphereGeometry(0.035, 12, 12), plastic(SUIT)));
for (const y of [0.32, 0.18]) { const b = new THREE.Mesh(new THREE.SphereGeometry(0.03, 12, 12), glow(LIGHT, 0.5)); b.position.set(0, y, 0.335); body.add(b); }
const calculator = new THREE.Group(); calculator.position.set(0.2, 0.47, 0.33); calculator.rotation.z = -0.12; body.add(calculator);
calculator.add(new THREE.Mesh(new RoundedBoxGeometry(0.13, 0.17, 0.03, 2, 0.015), new THREE.MeshStandardMaterial({ color: SHIRT, roughness: 0.5 })));
const calcScreen = new THREE.Mesh(new THREE.PlaneGeometry(0.09, 0.04), new THREE.MeshBasicMaterial({ color: SUIT })); calcScreen.position.set(0, 0.045, 0.016); calculator.add(calcScreen);

// The jetpack: two tanks on a back plate, nozzles below, flames that grow with thrust.
const pack = new THREE.Group(); pack.position.set(0, 0.36, -0.36); body.add(pack);
pack.add(new THREE.Mesh(new RoundedBoxGeometry(0.56, 0.5, 0.1, 3, 0.05), plastic(SUIT)));
const tankMat = new THREE.MeshPhysicalMaterial({ color: 0xC9D4E2, roughness: 0.25, clearcoat: 0.9, clearcoatRoughness: 0.15, metalness: 0.3 });
const flames = [];
for (const side of [-1, 1]) {
  const tankHolder = new THREE.Group(); tankHolder.position.set(side * 0.15, 0, -0.1); pack.add(tankHolder);
  tankHolder.add(new THREE.Mesh(new THREE.CapsuleGeometry(0.1, 0.3, 5, 14), tankMat));
  const band = new THREE.Mesh(new THREE.TorusGeometry(0.102, 0.018, 8, 20), glow(0x2DD4BF, 0.6)); band.rotation.x = Math.PI / 2; band.position.y = 0.08; tankHolder.add(band);
  const nozzle = new THREE.Mesh(new THREE.CylinderGeometry(0.06, 0.09, 0.1, 12), plastic(0x3A4458)); nozzle.position.y = -0.29; tankHolder.add(nozzle);
  const flame = new THREE.Group(); flame.position.y = -0.34; tankHolder.add(flame);
  const outer = new THREE.Mesh(new THREE.ConeGeometry(0.08, 0.5, 12), new THREE.MeshBasicMaterial({ color: 0xFF8A3D, transparent: true, opacity: 0.9, depthWrite: false }));
  outer.rotation.x = Math.PI; outer.position.y = -0.25; flame.add(outer);
  const inner = new THREE.Mesh(new THREE.ConeGeometry(0.045, 0.3, 10), new THREE.MeshBasicMaterial({ color: 0xFFF1B8 }));
  inner.rotation.x = Math.PI; inner.position.y = -0.15; flame.add(inner);
  const fire = halo(0xFF8A3D, 0.9, 0.6); fire.position.y = -0.3; flame.add(fire);
  flames.push(flame);
}

const neck = new THREE.Group(); neck.position.y = 0.78; body.add(neck);
const head = new THREE.Group(); head.position.y = 0.5; neck.add(head);
head.add(new THREE.Mesh(new RoundedBoxGeometry(1.26, 1.04, 0.92, 8, 0.3), plastic(TEAL_HEAD)));
const face = new THREE.Mesh(new RoundedBoxGeometry(0.98, 0.7, 0.06, 6, 0.18), new THREE.MeshStandardMaterial({ color: 0x0B1020, roughness: 0.35 })); face.position.z = 0.45; head.add(face);
for (const side of [-1, 1]) {
  const ear = new THREE.Mesh(new THREE.CapsuleGeometry(0.1, 0.16, 6, 12), plastic(TEAL_DARK)); ear.rotation.z = Math.PI / 2; ear.position.set(side * 0.66, 0, 0); head.add(ear);
  const cheek = new THREE.Mesh(new THREE.CircleGeometry(0.07, 24), new THREE.MeshBasicMaterial({ color: 0xFF7FB0, transparent: true, opacity: 0.6 })); cheek.position.set(side * 0.32, -0.15, 0.485); head.add(cheek);
}
const antenna = new THREE.Group(); antenna.position.y = 0.52; head.add(antenna);
const stalk = new THREE.Mesh(new THREE.CylinderGeometry(0.03, 0.03, 0.3, 12), plastic(TEAL_DARK)); stalk.position.y = 0.14; antenna.add(stalk);
const antennaBall = new THREE.Mesh(new THREE.SphereGeometry(0.09, 24, 24), glow(LIGHT, 1.1)); antennaBall.position.y = 0.33; antenna.add(antennaBall);
const antennaGlow = halo(0xB6F4EC, 0.55, 0.45); antennaGlow.position.y = 0.33; antenna.add(antennaGlow);
const eyeMat = glow(LIGHT, 1.15);
const eyes = [], happy = [];
for (const side of [-1, 1]) {
  const eye = new THREE.Mesh(new THREE.CapsuleGeometry(0.06, 0.1, 6, 12), eyeMat); eye.position.set(side * 0.2, 0.05, 0.49); head.add(eye); eyes.push(eye);
  const arc = new THREE.Mesh(new THREE.TorusGeometry(0.08, 0.025, 8, 24, Math.PI), eyeMat); arc.position.set(side * 0.2, 0.03, 0.49); head.add(arc); happy.push(arc);
}
const smile = new THREE.Mesh(new THREE.TorusGeometry(0.09, 0.022, 8, 24, Math.PI), eyeMat); smile.rotation.z = Math.PI; smile.position.set(0, -0.16, 0.49); head.add(smile);
const mouthO = new THREE.Mesh(new THREE.TorusGeometry(0.055, 0.022, 8, 24), eyeMat); mouthO.position.set(0, -0.17, 0.49); head.add(mouthO);
const monocleMat = new THREE.MeshStandardMaterial({ color: 0xF3F7FF, roughness: 0.3, metalness: 0.4 });
const monocle = new THREE.Mesh(new THREE.TorusGeometry(0.115, 0.018, 10, 32), monocleMat); monocle.position.set(0.2, 0.04, 0.5); head.add(monocle);
const chain = new THREE.Mesh(new THREE.CylinderGeometry(0.008, 0.008, 0.26, 6), monocleMat); chain.position.set(0.33, -0.1, 0.5); chain.rotation.z = 0.35; head.add(chain);

const ARM_LENGTH = 0.46;
function makeArm(side) {
  const shoulder = new THREE.Group(); shoulder.position.set(side * 0.5, 0.58, 0.05); body.add(shoulder);
  const upper = new THREE.Mesh(new THREE.CapsuleGeometry(0.075, ARM_LENGTH - 0.15, 6, 12), plastic(TEAL_DARK)); upper.position.y = -ARM_LENGTH / 2 + 0.04; shoulder.add(upper);
  const hand = new THREE.Mesh(new THREE.SphereGeometry(0.12, 24, 24), plastic(LIGHT)); hand.position.y = -ARM_LENGTH; shoulder.add(hand);
  return shoulder;
}
const armL = makeArm(-1), armR = makeArm(1);
const DOWN = new THREE.Vector3(0, -1, 0);

// ---------- Size and where things are on screen
let size = 160;            // the canvas, in CSS pixels
let pxPerUnit = size / VISIBLE_UNITS;
function layout() {
  // Smaller on a phone, where he'd otherwise sit over the text.
  size = Math.round(innerWidth < 520 ? Math.max(100, Math.min(125, innerWidth * 0.3)) : Math.max(150, Math.min(230, innerWidth * 0.16)));
  pxPerUnit = size / VISIBLE_UNITS;
  holder.style.width = holder.style.height = size + 'px';
  renderer.setSize(size, size, false);
  log('layout', size);
}
addEventListener('resize', layout);
layout();

// ---------- What he's doing
const pointer = { x: innerWidth * 0.75, y: innerHeight * 0.4, seen: false, movedAt: -10, away: true, touch: false };
const state = {
  x: innerWidth + 120, y: innerHeight * 0.55,       // flies in from the right
  vx: 0, vy: 0, lastVx: 0, lastVy: 0,
  yaw: 0.3, bank: 0, pitch: 0, thrust: 1, side: -1, time: 0,
  target: null, targetSince: 0, faceUntil: 0, face: 'open',
  said: '', saidAt: 0, waved: false
};
const MAX_SPEED = 1500, MAX_ACCEL = 4200;
const dock = () => ({ x: innerWidth - size * 0.6, y: innerHeight - size * 0.75 });
if (reduceMotion) Object.assign(state, dock());

function onPointer(e) {
  pointer.x = e.clientX; pointer.y = e.clientY;
  pointer.movedAt = state.time; pointer.away = false; pointer.touch = e.pointerType !== 'mouse';
  if (!pointer.seen) { pointer.seen = true; log('first pointer', e.pointerType); }
}
let pendingTap = null;
const TAP_SLOP = 14;
const isTapPosition = e => pendingTap?.id === e.pointerId &&
  Math.hypot(e.clientX - pendingTap.x, e.clientY - pendingTap.y) <= TAP_SLOP;
addEventListener('pointerdown', e => {
  if (e.pointerType === 'mouse') { onPointer(e); return; }
  pendingTap = e.isPrimary ? { id: e.pointerId, x: e.clientX, y: e.clientY } : null;
}, { passive: true });
addEventListener('pointermove', e => {
  if (e.pointerType === 'mouse') { onPointer(e); return; }
  if (pendingTap?.id === e.pointerId && !isTapPosition(e)) pendingTap = null;
}, { passive: true });
addEventListener('pointerup', e => {
  if (pendingTap?.id !== e.pointerId) return;
  if (isTapPosition(e)) onPointer(e);
  pendingTap = null;
}, { passive: true });
addEventListener('pointercancel', e => {
  if (pendingTap?.id === e.pointerId) pendingTap = null;
}, { passive: true });
addEventListener('scroll', () => {
  pendingTap = null;
  if (pointer.touch) pointer.away = true;
}, { passive: true });
document.documentElement.addEventListener('pointerleave', e => {
  // Touch pointers leave after an ordinary release. Keep that tap on screen long enough to comment.
  if (e.pointerType === 'mouse' && !pointer.touch) pointer.away = true;
});
document.addEventListener('visibilitychange', () => { if (!document.hidden) last = performance.now(); });

// ---------- The thing he talks about: the nearest data-bot-say element within reach of the cursor
const REACH = 70, LET_GO = 110;
let candidates = [], scannedAt = -1;
function rectDistance(r, x, y) {
  const dx = Math.max(r.left - x, 0, x - r.right), dy = Math.max(r.top - y, 0, y - r.bottom);
  return Math.hypot(dx, dy);
}
function findTarget() {
  if (pointer.away || !pointer.seen) return null;
  if (state.time - scannedAt > 0.25) { candidates = [...document.querySelectorAll('[data-bot-say]')]; scannedAt = state.time; }
  // Directly over one wins (the innermost); else the nearest within reach. The current one is kept a little longer.
  const over = document.elementFromPoint(pointer.x, pointer.y)?.closest('[data-bot-say]');
  if (over) return over;
  if (state.target && state.target.isConnected && rectDistance(state.target.getBoundingClientRect(), pointer.x, pointer.y) < LET_GO) return state.target;
  let best = null, bestDistance = REACH;
  for (const el of candidates) {
    const r = el.getBoundingClientRect();
    if (r.width === 0 || r.bottom < 0 || r.top > innerHeight) continue;
    const d = rectDistance(r, pointer.x, pointer.y);
    if (d < bestDistance) { best = el; bestDistance = d; }
  }
  return best;
}
function setTarget(el, message) {
  if (el === state.target && message === state.said) return;
  state.target?.classList.remove('pb-pointed');
  state.target = el;
  state.targetSince = state.time;
  el?.classList.add('pb-pointed');
  say(message);
  if (!message) return;
  showFace('happy', 0.7);
  log('pointing at', message);
}

// ---------- Speech bubble
function say(text) {
  if (text === state.said) return;
  state.said = text; state.saidAt = state.time;
  if (!text) { bubble.classList.remove('on'); return; }
  bubble.textContent = '';
  const shown = document.createElement('span'), later = document.createElement('span');
  later.className = 'later'; later.textContent = text;
  bubble.append(shown, later);
  bubble.insertAdjacentHTML('beforeend', tailSvg);
  bubble.classList.add('on');
}
function placeBubble() {
  if (!state.said) return;
  // Typed out as he talks; the whole text is laid out from the start, so the bubble doesn't grow.
  const [shown, later] = bubble.children;
  const count = reduceMotion ? state.said.length : Math.min(state.said.length, Math.floor((state.time - state.saidAt) * 55));
  if (shown.textContent.length !== count) { shown.textContent = state.said.slice(0, count); later.textContent = state.said.slice(count); }
  const w = bubble.offsetWidth, h = bubble.offsetHeight;
  const headTop = state.y - 1.45 * pxPerUnit, feet = state.y + CENTRE * pxPerUnit;
  const above = headTop - h - 16 > 6;
  const top = Math.max(6, Math.min(innerHeight - h - 6, above ? headTop - h - 16 : feet + 14));
  const left = Math.max(8, Math.min(innerWidth - w - 8, state.x - w * 0.35));
  bubble.style.transform = `translate3d(${left}px, ${top}px, 0)`;
  const tail = bubble.querySelector('svg');
  const tx = Math.max(16, Math.min(w - 38, state.x - left - 11));
  tail.style.left = tx + 'px';
  tail.style.top = above ? (h - 2) + 'px' : '-14px';
  tail.style.transform = above ? '' : 'rotate(180deg)';
}

// ---------- Faces and arms
function showFace(face, seconds) { state.face = face; state.faceUntil = state.time + seconds; }
function pointArm(arm, screenTarget) {
  if (!screenTarget) { arm.quaternion.identity(); arm.rotation.set(0.1, 0, arm === armL ? -0.15 : 0.15); return; }
  // From the shoulder on screen to the target, with a little reach towards the viewer; into the body's own frame.
  const shoulderX = state.x + (arm === armR ? 1 : -1) * 0.5 * pxPerUnit * Math.cos(state.yaw);
  const shoulderY = state.y + (CENTRE - 1.0) * pxPerUnit;
  const dx = screenTarget.x - shoulderX, dy = screenTarget.y - shoulderY;
  const world = new THREE.Vector3(dx, -dy, Math.max(20, Math.hypot(dx, dy) * 0.25)).normalize();
  const local = world.applyQuaternion(pivot.quaternion.clone().multiply(body.quaternion).invert());
  arm.quaternion.setFromUnitVectors(DOWN, local);
}
function nearestPoint(el) {
  const r = el.getBoundingClientRect();
  const centre = { x: r.left + r.width / 2, y: r.top + r.height / 2 };
  // Point at the middle of something small. For something big, at its nearest part, unless he's over it already
  // (the nearest part would be himself): then at its middle.
  if (r.width < 260 && r.height < 160) return centre;
  const near = { x: Math.max(r.left + 20, Math.min(r.right - 20, state.x)), y: Math.max(r.top + 20, Math.min(r.bottom - 20, state.y)) };
  return Math.hypot(near.x - state.x, near.y - state.y) < size * 0.6 ? centre : near;
}

// ---------- Each frame
function step(dt) {
  state.time += dt;
  const t = state.time;
  // A tap isn't a cursor that stays: after saying his piece he goes back to his corner, off the text.
  if (pointer.touch && !pointer.away && t - pointer.movedAt > 3.5) { pointer.away = true; log('touch: back to the corner'); }
  // While something on the page asks for quiet (data-bot-quiet: the film has it while it plays), he says
  // nothing and waits off the right-hand edge, so he is never in front of it. He flies back afterwards.
  const quiet = !!document.querySelector('[data-bot-quiet]');
  const tapActive = pointer.touch && !pointer.away && !quiet;
  const target = quiet ? null : findTarget();
  const message = target?.getAttribute('data-bot-say') ??
    (tapActive ? 'Tap a card or heading and I’ll tell you what it does.' : '');
  setTarget(target, message);
  const idle = t - pointer.movedAt > 4;

  // Where to be: beside the cursor, on the side with more room (with a little hysteresis); docked when it's gone.
  let goal;
  if (quiet) goal = { x: innerWidth + size, y: innerHeight * 0.55 };
  else if (reduceMotion) goal = dock();
  else if (!pointer.seen || pointer.away) goal = dock();
  else {
    if (pointer.x > innerWidth * 0.62) state.side = -1;
    else if (pointer.x < innerWidth * 0.38) state.side = 1;
    goal = { x: pointer.x + state.side * size * 0.62, y: pointer.y + size * 0.05 };
    if (idle) goal.y += Math.sin(t * 0.9) * size * 0.08;
  }
  const margin = size * 0.45;
  if (!quiet) goal.x = Math.max(margin, Math.min(innerWidth - margin, goal.x));
  goal.y = Math.max(margin + 1.0 * pxPerUnit, Math.min(innerHeight - margin, goal.y));

  // Fly there: steer, arrive gently.
  if (!reduceMotion) {
    const ox = goal.x - state.x, oy = goal.y - state.y, distance = Math.hypot(ox, oy);
    const speed = Math.min(MAX_SPEED, distance * 5);
    const wantX = distance < 0.5 ? 0 : ox / distance * speed, wantY = distance < 0.5 ? 0 : oy / distance * speed;
    let cx = wantX - state.vx, cy = wantY - state.vy;
    const limit = MAX_ACCEL * dt, change = Math.hypot(cx, cy);
    if (change > limit) { cx *= limit / change; cy *= limit / change; }
    state.vx += cx; state.vy += cy;
    state.x += state.vx * dt; state.y += state.vy * dt;
  } else {
    state.x = goal.x; state.y = goal.y; state.vx = state.vy = 0;
  }
  const ax = dt > 0 ? (state.vx - state.lastVx) / dt : 0, ay = dt > 0 ? (state.vy - state.lastVy) / dt : 0;
  state.lastVx = state.vx; state.lastVy = state.vy;
  const speed = Math.hypot(state.vx, state.vy);

  // Turning, leaning, banking, bobbing, flames.
  const ease = (rate) => 1 - Math.exp(-dt * rate);
  const pointAt = tapActive ? pointer : state.target ? nearestPoint(state.target) : null;
  let yawGoal = 0.6 * -state.side;
  if (pointAt) yawGoal = Math.sign(pointAt.x - state.x) * 0.55;
  else if (Math.abs(state.vx) > 180) yawGoal = Math.sign(state.vx) * Math.min(1.1, Math.abs(state.vx) / 700);
  else if (idle) yawGoal = 0.6 * -state.side + Math.sin(t * 0.7) * 0.25;
  state.yaw += (yawGoal - state.yaw) * ease(7);
  state.bank += ((-Math.max(-1, Math.min(1, state.vx / MAX_SPEED)) * 0.4 - Math.max(-1, Math.min(1, ax / MAX_ACCEL)) * 0.1) - state.bank) * ease(8);
  state.pitch += (Math.min(1, speed / MAX_SPEED) * 0.28 - state.pitch) * ease(6);
  const bob = reduceMotion ? 0 : Math.sin(t * 2.4) * size * 0.025 * Math.max(0, 1 - speed / 300);
  const thrust = Math.max(0.6, Math.min(2, 1 + -ay / 2600 + speed / MAX_SPEED * 0.5));
  state.thrust += (thrust - state.thrust) * ease(10);

  pivot.rotation.set(state.pitch, state.yaw, state.bank, 'ZYX');
  const length = 0.7 + 0.5 * state.thrust;
  flames.forEach((f, i) => f.scale.set(1 + 0.08 * Math.sin(t * (47 - i * 4)), length * (1 + 0.16 * Math.sin(t * (31 + i * 6) + i)), 1 + 0.08 * Math.sin(t * (41 - i * 2))));
  const trail = Math.min(1, speed / MAX_SPEED) * 0.6;
  legs[0].rotation.set(-0.25 - trail + Math.sin(t * 3.1) * 0.12, 0, 0.06);
  legs[1].rotation.set(-0.15 - trail + Math.sin(t * 3.1 + 1.4) * 0.12, 0, -0.06);
  antenna.rotation.z = Math.sin(t * 3) * 0.06 - state.bank * 0.4;
  antennaBall.material.emissiveIntensity = 1.0 + Math.sin(t * 4) * 0.35;

  // Arms: the one nearer the target points at it; idle, a wave now and then.
  if (pointAt) {
    const right = pointAt.x >= state.x;
    pointArm(right ? armR : armL, pointAt); pointArm(right ? armL : armR, null);
  } else if (idle && (t % 9) < 1.6) {
    pointArm(armL, null);
    armR.quaternion.setFromEuler(new THREE.Euler(0, 0, 2.5 + Math.sin(t * 12) * 0.35));
    if (!state.waved) { showFace('happy', 1.6); state.waved = true; }
  } else {
    pointArm(armL, null); pointArm(armR, null);
    if (!idle) state.waved = false;
  }

  // Face: blinks, happy when he finds something, talking while the words appear.
  const face = t < state.faceUntil ? state.face : 'open';
  const blink = (t % 3.3) < 0.11;
  const talking = state.said && (t - state.saidAt) * 55 < state.said.length && Math.sin(t * 18) > 0;
  for (let i = 0; i < 2; i++) { eyes[i].visible = face === 'open'; eyes[i].scale.y = blink ? 0.15 : 1; happy[i].visible = face === 'happy'; }
  smile.visible = !talking; mouthO.visible = !!talking;

  holder.style.transform = `translate3d(${(state.x - size / 2).toFixed(1)}px, ${(state.y + bob - size / 2).toFixed(1)}px, 0)`;
  placeBubble();
}

let last = performance.now();
function frame(now) {
  requestAnimationFrame(frame);
  if (document.hidden) return;
  const dt = Math.min(0.05, (now - last) / 1000);
  last = now;
  step(dt);
  renderer.render(scene, camera);
}
// For testing in a hidden or background tab (where the browser stops animating): advance(seconds) runs the
// animation by hand, a 60th of a second at a time, and draws the result.
if (debug) window.pbCompanion = { state, pointer, advance(seconds) { for (let t = 0; t < seconds; t += 1 / 60) step(1 / 60); renderer.render(scene, camera); } };
requestAnimationFrame(frame);
log('started', { reduceMotion, size });
