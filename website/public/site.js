// Shared by every page of personabot.uk: the phone menu and the sparkles in the sky.

// The phone menu closes once a link in it is chosen.
document.querySelectorAll('.topbar .drop a').forEach(a => a.addEventListener('click', () => a.closest('details').open = false));

// Twinkling sparkles over the purple mist. About one per 4,500 px of screen (at most 320), drifting
// slowly upward; larger ones get a soft four-point glint. Pauses while the tab is hidden; with
// reduced motion it draws one still frame.
(() => {
  const canvas = document.getElementById('sparkles');
  const ctx = canvas && canvas.getContext('2d');
  if (!ctx) return;
  const still = matchMedia('(prefers-reduced-motion: reduce)').matches;
  const colours = ['233, 213, 255', '216, 180, 254', '196, 181, 253', '255, 255, 255', '249, 168, 212'];
  let sparks = [], width = 0, height = 0, last = 0;
  function resize() {
    const dpr = Math.min(window.devicePixelRatio || 1, 2);
    width = innerWidth; height = innerHeight;
    canvas.width = Math.round(width * dpr); canvas.height = Math.round(height * dpr);
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    const count = Math.min(320, Math.round(width * height / 4500));
    sparks = Array.from({ length: count }, () => ({
      x: Math.random() * width, y: Math.random() * height, r: 0.6 + Math.random() * Math.random() * 2.4,
      phase: Math.random() * Math.PI * 2, rate: 0.6 + Math.random() * 1.8, rise: 2 + Math.random() * 6,
      colour: colours[Math.floor(Math.random() * colours.length)]
    }));
  }
  function draw(time) {
    const t = time / 1000, dt = Math.min(0.05, t - last); last = t;
    ctx.clearRect(0, 0, width, height);
    for (const s of sparks) {
      if (!still) { s.y -= s.rise * dt; if (s.y < -4) { s.y = height + 4; s.x = Math.random() * width; } }
      const a = 0.25 + 0.75 * Math.pow(0.5 + 0.5 * Math.sin(t * s.rate + s.phase), 3);
      if (s.r > 1.0) {
        ctx.fillStyle = `rgba(${s.colour}, ${a * 0.18})`;
        ctx.beginPath(); ctx.arc(s.x, s.y, s.r * 3.2, 0, Math.PI * 2); ctx.fill();
      }
      ctx.fillStyle = `rgba(${s.colour}, ${a})`;
      ctx.beginPath(); ctx.arc(s.x, s.y, s.r, 0, Math.PI * 2); ctx.fill();
      if (s.r > 1.1 && a > 0.6) {
        const len = s.r * 6 * a;
        ctx.strokeStyle = `rgba(${s.colour}, ${a * 0.55})`; ctx.lineWidth = 0.7;
        ctx.beginPath(); ctx.moveTo(s.x - len, s.y); ctx.lineTo(s.x + len, s.y); ctx.moveTo(s.x, s.y - len); ctx.lineTo(s.x, s.y + len); ctx.stroke();
      }
    }
  }
  function frame(time) {
    if (!document.hidden) draw(time);
    requestAnimationFrame(frame);
  }
  addEventListener('resize', () => { resize(); if (still) draw(0); });
  resize();
  if (still) draw(0); else requestAnimationFrame(frame);
})();
