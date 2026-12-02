(() => {
  if (window !== window.top || document.getElementById('ad-measurement-choices')) return;

  const preferenceKey = 'personabot.x-ad-measurement.v1';
  const preferenceLifetime = 180 * 24 * 60 * 60 * 1000;
  let started = false;

  function getPreference() {
    try {
      const preference = JSON.parse(localStorage.getItem(preferenceKey));
      if (typeof preference?.allowed === 'boolean' && preference.expires > Date.now()) return preference.allowed;
    } catch {
      // Without writable site storage the choice only applies to the current page.
    }
    return null;
  }

  function startPixel() {
    if (started) return;
    started = true;
    // X conversion tracking base code
    !function(e,t,n,s,u,a){e.twq||(s=e.twq=function(){s.exe?s.exe.apply(s,arguments):s.queue.push(arguments);
    },s.version='1.1',s.queue=[],u=t.createElement(n),u.async=!0,u.src='https://static.ads-twitter.com/uwt.js',
    a=t.getElementsByTagName(n)[0],a.parentNode.insertBefore(u,a))}(window,document,'script');
    twq('config','rip06');
    // End X conversion tracking base code
  }

  const style = document.createElement('style');
  style.textContent = `
    #ad-measurement-choices {
      position: fixed;
      z-index: 10000;
      inset: auto max(12px, env(safe-area-inset-right)) max(12px, env(safe-area-inset-bottom)) auto;
      width: min(390px, calc(100% - 24px));
      max-height: calc(100dvh - 24px);
      overflow: auto;
      box-sizing: border-box;
      padding: 16px;
      border: 1px solid #50617e;
      border-radius: 16px;
      background: #0b1020;
      color: #f3f7ff;
      box-shadow: 0 8px 28px #0009;
      font: 14px/1.5 system-ui, sans-serif;
    }
    #ad-measurement-choices[hidden] { display: none; }
    #ad-measurement-choices h2 { margin: 0 0 4px; font-size: 16px; }
    #ad-measurement-choices p { margin: 0 0 12px; }
    #ad-measurement-choices a { color: #a8caff; text-decoration: underline; }
    .ad-measurement-actions { display: flex; gap: 8px; flex-wrap: wrap; }
    .ad-measurement-actions button, .ad-measurement-settings--floating {
      box-sizing: border-box;
      min-height: 44px;
      padding: 8px 12px;
      border: 1px solid #6f819f;
      border-radius: 8px;
      background: #19243a;
      color: #f3f7ff;
      font: inherit;
      cursor: pointer;
    }
    .ad-measurement-actions button { flex: 1 1 140px; }
    .ad-measurement-settings:not(.ad-measurement-settings--floating) {
      padding: 4px;
      border: 0;
      background: transparent;
      color: inherit;
      font: inherit;
      text-decoration: underline;
      cursor: pointer;
    }
    .ad-measurement-settings--floating {
      position: fixed;
      z-index: 9999;
      right: 12px;
      bottom: 12px;
      font: 13px system-ui, sans-serif;
    }
  `;
  document.head.append(style);

  const panel = document.createElement('section');
  panel.id = 'ad-measurement-choices';
  panel.setAttribute('aria-labelledby', 'ad-measurement-title');
  panel.innerHTML = `
    <h2 id="ad-measurement-title">Advertising measurement</h2>
    <p>Allow the X Pixel to measure website visits from our ads on X? X may use cookies and receive information about your visit. <a href="/privacy.html#advertising">Privacy details</a></p>
    <div class="ad-measurement-actions">
      <button type="button" data-choice="reject">Reject</button>
      <button type="button" data-choice="allow">Allow</button>
    </div>
  `;
  document.body.append(panel);

  const settings = document.createElement('button');
  settings.type = 'button';
  settings.className = 'ad-measurement-settings';
  settings.textContent = 'Privacy choices';
  settings.setAttribute('aria-controls', panel.id);
  const footer = document.querySelector('footer');
  if (footer) {
    footer.append(' · ', settings);
  } else {
    settings.classList.add('ad-measurement-settings--floating');
    document.body.append(settings);
  }

  function showChoices(show) {
    panel.hidden = !show;
    settings.setAttribute('aria-expanded', String(show));
  }

  function choose(allowed) {
    try {
      localStorage.setItem(preferenceKey, JSON.stringify({ allowed, expires: Date.now() + preferenceLifetime }));
    } catch {
      // Apply the choice without persistence.
    }
    showChoices(false);
    settings.focus({ preventScroll: true });
    if (allowed) startPixel();
    else if (started) location.reload();
  }

  panel.querySelector('[data-choice="reject"]').addEventListener('click', () => choose(false));
  panel.querySelector('[data-choice="allow"]').addEventListener('click', () => choose(true));
  settings.addEventListener('click', () => {
    showChoices(panel.hidden);
    if (!panel.hidden) panel.querySelector('button').focus();
  });
  window.addEventListener('storage', event => {
    if (event.key !== preferenceKey && event.key !== null) return;
    const preference = getPreference();
    if (started && preference !== true) location.reload();
    else if (preference !== null) {
      showChoices(false);
      if (preference) startPixel();
    }
  });
  window.addEventListener('pageshow', event => {
    if (event.persisted && started && getPreference() !== true) location.reload();
  });

  const preference = getPreference();
  showChoices(preference === null);
  if (preference === true) startPixel();
})();
