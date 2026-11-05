using System;
using System.IO;
using System.Reflection;
using System.Threading;
using Automaton.Core.Services;

namespace Automaton.Desktop.Services.WebUi;

/// <summary>
/// Serves the WebChat Shell to real browsers.
/// </summary>
/// <remarks>
/// <para>
/// The Shell (<c>Automaton.UI/WebChat/index.html</c>, embedded here as
/// <c>WebChatShell.html</c>) is already a complete browser chat client, and it
/// needs no modification to run outside a WebView: its host bridge falls back to
/// <c>window.automatonSend</c> / <c>window.automatonStop</c> /
/// <c>window.automatonReset</c> whenever <c>window.chrome.webview</c> is absent,
/// and its copy button falls back to <c>navigator.clipboard</c>. This class just
/// supplies those three functions, backed by a WebSocket.
/// </para>
/// <para>
/// Two scripts are injected. The first, ahead of the Shell's own script, sets
/// <c>__AUTOMATON_HOSTED__</c> so the Shell renders live content instead of
/// starting its demo reel. The second, after it, opens the socket - and restores
/// the composer, which the Shell hides under the hosted flag because the desktop
/// window supplies a native one. In a browser there is no native composer, so
/// the Shell's own is the input.
/// </para>
/// </remarks>
public static class WebUiShell
{
    private const string ResourceName = "WebChatShell.html";

    private static string? _cached;
    private static readonly Lock CacheLock = new();

    /// <summary>
    /// The Shell HTML with the browser bootstrap injected, or <see langword="null"/>
    /// if the embedded resource is missing (a broken build, not a runtime condition).
    /// Cached after the first successful read.
    /// </summary>
    public static string? TryGetHtml()
    {
        lock (CacheLock)
        {
            if (_cached is not null)
            {
                return _cached;
            }

            using var stream = typeof(WebUiShell).Assembly.GetManifestResourceStream(ResourceName);
            if (stream is null)
            {
                AutomatonDebug.LogError($"WebUiShell: embedded resource '{ResourceName}' not found");
                return null;
            }

            using var reader = new StreamReader(stream);
            var html = reader.ReadToEnd();

            _cached = Inject(html);
            return _cached;
        }
    }

    private static string Inject(string html)
    {
        // Ahead of everything: mark the page hosted so the Shell's load handler
        // skips the demo reel and waits for pushed events, and settle the theme
        // before the first paint. Applying the stored theme from a later script
        // would show a flash of the wrong one on every load.
        const string hostedFlag = """
<script>
window.__AUTOMATON_HOSTED__ = true;
window.__AUTOMATON_WEBUI__ = true;
(function () {
  try {
    var t = localStorage.getItem("automaton.theme");
    // Absent means follow the device, which is the default and needs no attribute.
    if (t === "light" || t === "dark") {
      document.documentElement.setAttribute("data-theme", t);
    }
  } catch (e) {
    // Private windows and blocked site data throw on access; the device
    // preference still applies, so there is nothing to recover.
  }
})();
</script>
""";

        // The Shell ships the plain viewport meta. Left alone, opening the
        // on-screen keyboard shrinks only the visual viewport: dvh keeps
        // reporting the keyboard-less height, so the layout stays tall and the
        // keyboard covers its bottom, leaving a band of page below the composer.
        // resizes-content makes the keyboard shrink the layout viewport too, so
        // dvh follows it down. Rewritten here rather than in index.html, which
        // the in-app WebView shares and where no keyboard ever appears.
        html = html.Replace(
            """<meta name="viewport" content="width=device-width, initial-scale=1">""",
            """<meta name="viewport" content="width=device-width, initial-scale=1, interactive-widget=resizes-content">""",
            StringComparison.OrdinalIgnoreCase);

        // The tab icon, and the mark in the Shell's own header. Both are here
        // rather than in index.html because that file is shared with the in-app
        // WebView embed, which sits in a desktop window that already carries the
        // application icon and has no tab to name.
        const string branding = WebUiBranding.FaviconLink + WebUiBranding.HeaderMarkStyle;

        // First "</head>", not any: the Shell's script builds artifact documents
        // out of string literals that contain "</head>" and "</body>" too. The
        // real head close is the first; the real body close is the last.
        int headEnd = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        html = headEnd >= 0
            ? html.Insert(headEnd, hostedFlag + branding)
            : hostedFlag + branding + html;

        // After the Shell's script, so window.automaton.applyEvent already exists.
        int bodyEnd = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        return bodyEnd >= 0
            ? html.Insert(bodyEnd, BootstrapScript)
            : html + BootstrapScript;
    }

    /// <summary>
    /// The WebSocket client. Kept deliberately small: the Shell owns all
    /// rendering, so this only moves JSON in both directions and survives the
    /// socket dropping.
    /// </summary>
    private const string BootstrapScript = """
<style>
  /* ---------------------------------------------------------------------
     Light theme.

     The Shell was written dark-only: its palette lives in :root variables,
     but a dozen rules also carry literal dark colours, and a few of those are
     white overlays that invert badly on a pale ground. So this restates the
     variables AND those specific rules, rather than assuming the variables
     are the whole palette.

     Kept here rather than in index.html because that file is shared with the
     in-app WebView embed, which sits inside the desktop window and follows
     the desktop's own theming.

     Three states: no data-theme attribute follows the device, and an explicit
     data-theme of light or dark overrides it in both directions.
     --------------------------------------------------------------------- */

  :root { color-scheme: dark; }

  @media (prefers-color-scheme: light) {
    :root:not([data-theme="dark"]) { color-scheme: light; }
  }
  :root[data-theme="light"] { color-scheme: light; }

  /* The palette itself, applied to the device preference and the explicit
     choice alike. Duplicated rather than nested because a media query cannot
     be made to lose to an attribute selector otherwise. */
  @media (prefers-color-scheme: light) {
    :root:not([data-theme="dark"]) {
      --bg: #ffffff;
      --bg-elev: #f6f6f9;
      --bg-elev-2: #ececf1;
      --line: #e0e0e8;
      --text: #1a1a22;
      --text-dim: #55555f;
      --text-faint: #6e6e7e;
      --accent: #6338f0;
      --accent-soft: rgba(99, 56, 240, 0.12);
      --user-bubble: #f1eefe;
      --user-border: #ded7fb;
      --code-bg: #f4f4f8;
      --code-text: #24243a;
      --warn: #9a5b00;
      --ok: #1a7f37;
      --err: #c0271e;
    }
  }
  :root[data-theme="light"] {
    --bg: #ffffff;
    --bg-elev: #f6f6f9;
    --bg-elev-2: #ececf1;
    --line: #e0e0e8;
    --text: #1a1a22;
    --text-dim: #55555f;
    --text-faint: #6e6e7e;
    --accent: #6338f0;
    --accent-soft: rgba(99, 56, 240, 0.12);
    --user-bubble: #f1eefe;
    --user-border: #ded7fb;
    --code-bg: #f4f4f8;
    --code-text: #24243a;
    --warn: #9a5b00;
    --ok: #1a7f37;
    --err: #c0271e;
  }

  /* The rules the Shell hardcodes. Without these the page is light but keeps
     dark scrollbars, an invisible spinner ring and a near-black Stop button. */
  @media (prefers-color-scheme: light) {
    :root:not([data-theme="dark"]) ::-webkit-scrollbar-thumb { background: #d2d2dc; }
    :root:not([data-theme="dark"]) ::-webkit-scrollbar-thumb:hover { background: #b9b9c8; }
    :root:not([data-theme="dark"]) .btn:hover { border-color: #d3d3de; }
    :root:not([data-theme="dark"]) .spinner { border-color: rgba(0, 0, 0, 0.14); border-top-color: var(--accent); }
    :root:not([data-theme="dark"]) .composer-inner:focus-within { border-color: #c7c7d6; }
    :root:not([data-theme="dark"]) .composer .send:disabled { background: #dedee7; }
    :root:not([data-theme="dark"]) .composer .stop { background: #fdeaea; color: #a3231b; border-color: #f3c7c4; }
    :root:not([data-theme="dark"]) .composer .stop:hover { background: #fbd8d6; }
    /* Bold text is hardcoded #fff, which is invisible on a pale ground. */
    :root:not([data-theme="dark"]) .md strong { color: var(--text); }
  }
  :root[data-theme="light"] ::-webkit-scrollbar-thumb { background: #d2d2dc; }
  :root[data-theme="light"] ::-webkit-scrollbar-thumb:hover { background: #b9b9c8; }
  :root[data-theme="light"] .btn:hover { border-color: #d3d3de; }
  :root[data-theme="light"] .spinner { border-color: rgba(0, 0, 0, 0.14); border-top-color: var(--accent); }
  :root[data-theme="light"] .composer-inner:focus-within { border-color: #c7c7d6; }
  :root[data-theme="light"] .composer .send:disabled { background: #dedee7; }
  :root[data-theme="light"] .composer .stop { background: #fdeaea; color: #a3231b; border-color: #f3c7c4; }
  :root[data-theme="light"] .composer .stop:hover { background: #fbd8d6; }
  :root[data-theme="light"] .md strong { color: var(--text); }

  /* Activity bar: what the master is doing, pinned under the transcript.
     Only visible while a turn is running. */
  .webui-activity {
    flex: 0 0 auto;
    display: flex; align-items: center; gap: 10px;
    padding: 7px 20px;
    border-top: 1px solid var(--line);
    background: var(--bg-elev);
    font-size: 12.5px; color: var(--text-dim);
    min-height: 34px;
  }
  .webui-activity[hidden] { display: none !important; }

  /* The same pulse the tree marks a working chat with, so the two read as one
     signal rather than two unrelated animations. */
  .webui-activity .pulse {
    flex: 0 0 7px; width: 7px; height: 7px; border-radius: 50%;
    background: var(--accent);
    animation: webui-pulse 1.1s ease-in-out infinite;
  }
  .webui-activity .elapsed {
    font-variant-numeric: tabular-nums;
    color: var(--text-faint);
  }
  .webui-activity .what { color: var(--text); }
  .webui-activity .sep { color: var(--text-faint); }
  .webui-activity .tool {
    margin-left: auto;
    max-width: 52%;
    overflow: hidden; text-overflow: ellipsis; white-space: nowrap;
    font-family: var(--mono); font-size: 11.5px;
    color: var(--text-faint);
  }

  /* Staged attachments, shown above the composer the way the desktop shows
     them: chips you can remove before sending. */
  .webui-attach-bar {
    flex: 0 0 auto;
    display: flex; flex-wrap: wrap; gap: 6px;
    padding: 8px 20px;
    border-top: 1px solid var(--line);
    background: var(--bg-elev);
  }
  .webui-attach-bar[hidden] { display: none !important; }
  .webui-chip {
    display: inline-flex; align-items: center; gap: 7px;
    max-width: 260px;
    padding: 4px 6px 4px 9px;
    border: 1px solid var(--line); border-radius: 999px;
    background: var(--bg-elev-2);
    font-size: 12px; color: var(--text-dim);
  }
  .webui-chip.bad { border-color: var(--err); color: var(--err); }
  .webui-chip .nm { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .webui-chip .sz { color: var(--text-faint); font-size: 11px; flex: 0 0 auto; }
  .webui-chip .x {
    flex: 0 0 auto; cursor: pointer; border: 0; background: transparent;
    color: var(--text-faint); font: inherit; font-size: 14px; line-height: 1;
    padding: 0 2px; border-radius: 50%;
  }
  .webui-chip .x:hover { color: var(--text); }

  .webui-clip {
    flex: 0 0 auto;
    background: transparent; border: 0; cursor: pointer;
    color: var(--text-faint); font-size: 17px; line-height: 1;
    padding: 6px 8px; border-radius: 8px;
  }
  .webui-clip:hover { color: var(--text); background: var(--bg-elev-2); }

  /* Whole-window drop target, so a file can be dropped anywhere over the chat. */
  .webui-drop {
    position: fixed; inset: 0; z-index: 70;
    display: flex; align-items: center; justify-content: center;
    background: rgba(0,0,0,.45);
    border: 2px dashed var(--accent);
    color: #fff; font-size: 15px; font-weight: 550;
    pointer-events: none;
  }
  .webui-drop[hidden] { display: none !important; }

  /* Right-click menu on a tree node. */
  .webui-menu {
    position: fixed; z-index: 80; min-width: 172px;
    background: var(--bg-elev); border: 1px solid var(--line);
    border-radius: 9px; padding: 4px;
    box-shadow: 0 8px 28px rgba(0,0,0,.35);
    font-size: 13px;
  }
  .webui-menu[hidden] { display: none !important; }
  .webui-menu .head {
    padding: 6px 10px 7px; margin-bottom: 3px;
    border-bottom: 1px solid var(--line);
    color: var(--text-faint); font-size: 11.5px;
    overflow: hidden; text-overflow: ellipsis; white-space: nowrap;
  }
  .webui-menu button {
    display: block; width: 100%; text-align: left;
    background: transparent; border: 0; border-radius: 6px;
    padding: 7px 10px; font: inherit; color: var(--text-dim); cursor: pointer;
  }
  .webui-menu button:hover:enabled { background: var(--bg-elev-2); color: var(--text); }
  .webui-menu button:disabled { opacity: .38; cursor: default; }
  .webui-menu button.danger:hover:enabled { background: var(--err); color: #fff; }

  .webui-dialog input {
    width: 100%; box-sizing: border-box;
    background: var(--bg); color: var(--text);
    border: 1px solid var(--line); border-radius: 8px;
    padding: 9px 11px; font: inherit; font-size: 14px;
  }
  .webui-dialog input:focus { outline: 0; border-color: var(--accent); }

  /* At desk width the three tools sit inline and the overflow button is absent. */
  .webui-tools { display: flex; gap: 6px; align-items: center; }
  .webui-overflow {
    display: none;
    background: transparent; border: 1px solid var(--line); cursor: pointer;
    color: var(--text-dim); border-radius: 8px;
    padding: 5px 9px; font: inherit; font-size: 13px; line-height: 1.2;
  }
  .webui-overflow:hover { color: var(--text); }

  /* Permission prompt. Deliberately not styled like the routine confirms: this
     one is the app asking to do something on the operator's behalf, and it
     should not be dismissable by a stray tap outside it. */
  .webui-perm .webui-dialog { max-width: 460px; border-color: var(--warn); }

  /* Question prompt. Same "you must answer this" weight as the permission
     prompt - it is holding the turn open - but the accent colour rather than
     the warning one, because being asked something is not a hazard. */
  .webui-question .webui-dialog { max-width: 460px; border-color: var(--accent); }
  .webui-question h2 { color: var(--accent); }
  .webui-question .opts { display: flex; flex-direction: column; gap: 8px; margin: 12px 0 4px; }
  .webui-question .opt {
    display: flex; gap: 10px; align-items: flex-start;
    padding: 10px 12px; border: 1px solid var(--line); border-radius: 9px;
    background: var(--bg-elev-2); color: var(--text);
    font: inherit; font-size: 13.5px; text-align: left; cursor: pointer; width: 100%;
  }
  .webui-question .opt:hover { border-color: var(--accent); }
  .webui-question .opt.picked { border-color: var(--accent); background: var(--accent-soft); }
  .webui-question .opt .desc { display: block; color: var(--text-faint); font-size: 12.5px; margin-top: 3px; }
  .webui-question .typed { width: 100%; margin-top: 6px; }
  .webui-perm h2 { color: var(--warn); }
  .webui-perm .detail {
    margin: 10px 0 2px;
    max-height: 220px; overflow: auto;
    padding: 10px 12px;
    background: var(--code-bg); color: var(--code-text);
    border: 1px solid var(--line); border-radius: 8px;
    font-family: var(--mono); font-size: 12px;
    white-space: pre-wrap; word-break: break-word;
  }
  .webui-perm .row button.allow { background: var(--ok); border-color: var(--ok); color: #fff; }

  .webui-theme, .webui-effort {
    background: var(--bg-elev-2);
    color: var(--text-dim);
    border: 1px solid var(--line);
    border-radius: 8px;
    padding: 5px 9px;
    font: inherit; font-size: 13px; line-height: 1.2;
    cursor: pointer;
  }
  .webui-theme:hover, .webui-effort:hover { color: var(--text); }
  .webui-effort[hidden] { display: none !important; }

  /* The Shell is a single chat column; a browser also needs somewhere to pick
     WHICH chat. Injected here rather than in index.html so the in-app embed,
     which sits beside the desktop's own tree, is untouched. */
  .webui-shell {
    display: flex;
    /* vh is the viewport with the browser chrome hidden, so on a phone the
       layout is shorter than what is actually on screen and leaves a band of
       empty page below the composer. dvh tracks the chrome as it comes and
       goes; vh stays as the fallback for browsers without it. */
    height: 100vh;
    max-height: 100vh;
    height: 100dvh;
    max-height: 100dvh;
    /* Set from visualViewport where that is available, which covers browsers
       without interactive-widget support. Falls through to dvh otherwise. */
    height: var(--webui-vh, 100dvh);
    max-height: var(--webui-vh, 100dvh);
  }
  .webui-shell .app { flex: 1 1 auto; min-width: 0; height: 100%; }

  .webui-side {
    flex: 0 0 272px;
    display: flex; flex-direction: column;
    border-right: 1px solid var(--line);
    background: var(--bg-elev);
    overflow: hidden;
  }
  .webui-side-head {
    flex: 0 0 auto;
    display: flex; align-items: center; justify-content: space-between;
    gap: 8px; padding: 12px 14px;
    border-bottom: 1px solid var(--line);
    font-size: 12px; letter-spacing: .04em; text-transform: uppercase;
    color: var(--text-faint);
  }
  .webui-tree { flex: 1 1 auto; overflow-y: auto; padding: 8px 6px 16px; }

  /* Only meaningful while the tree is a drawer, so hidden at desk width where
     the tree is simply part of the page. */
  .webui-side-close {
    display: none;
    background: transparent; border: 0; cursor: pointer;
    color: var(--text-faint); font-size: 18px; line-height: 1;
    padding: 0 2px; border-radius: 6px;
  }
  .webui-side-close:hover { color: var(--text); }

  /* Sits under the drawer and over the page, so a tap outside closes it. */
  .webui-scrim {
    position: fixed; inset: 0; z-index: 39;
    background: rgba(0,0,0,.45);
  }
  .webui-scrim[hidden] { display: none !important; }

  .webui-full {
    flex: 0 0 auto;
    background: transparent; border: 1px solid var(--line); cursor: pointer;
    color: var(--text-dim); border-radius: 8px;
    padding: 5px 9px; font: inherit; font-size: 13px; line-height: 1.2;
  }
  .webui-full:hover { color: var(--text); }

  .webui-node {
    display: flex; align-items: center; gap: 7px;
    padding: 5px 8px; margin: 1px 0;
    border-radius: 7px;
    font-size: 13.5px; color: var(--text-dim);
    cursor: default; user-select: none;
    white-space: nowrap; overflow: hidden;
  }
  .webui-node.is-navigable { cursor: pointer; }
  .webui-node.is-navigable:hover { background: var(--bg-elev-2); color: var(--text); }
  .webui-node.is-selected { background: var(--accent-soft); color: var(--text); font-weight: 550; }
  .webui-node .twisty {
    flex: 0 0 12px; text-align: center; font-size: 9px;
    color: var(--text-faint); transition: transform .12s ease;
  }
  .webui-node .twisty.open { transform: rotate(90deg); }
  .webui-node .twisty.leaf { visibility: hidden; }
  .webui-node .icon { flex: 0 0 auto; font-size: 12px; opacity: .8; }
  .webui-node .label { overflow: hidden; text-overflow: ellipsis; }
  .webui-node .busy {
    flex: 0 0 6px; height: 6px; border-radius: 50%;
    background: var(--accent); margin-left: auto;
    animation: webui-pulse 1.1s ease-in-out infinite;
  }
  @keyframes webui-pulse { 0%,100% { opacity: .25 } 50% { opacity: 1 } }

  .webui-empty { padding: 14px; color: var(--text-faint); font-size: 12.5px; line-height: 1.5; }

  /* Model picker, mirroring the desktop's per-chat dropdown. */
  .webui-model {
    background: var(--bg-elev-2);
    color: var(--text-dim);
    border: 1px solid var(--line);
    border-radius: 8px;
    padding: 5px 8px;
    font: inherit; font-size: 12.5px;
    max-width: 230px;
    cursor: pointer;
  }
  .webui-model:hover:enabled { color: var(--text); }
  .webui-model:disabled { opacity: .5; cursor: not-allowed; }
  .webui-model[hidden] { display: none !important; }

  /* Clear confirmation. Deliberately a real dialog, not a window.confirm():
     the desktop names the chat and its size before emptying it, and a browser
     should be no more casual about it. */
  .webui-veil {
    position: fixed; inset: 0; z-index: 60;
    background: rgba(0,0,0,.62);
    display: flex; align-items: center; justify-content: center; padding: 24px;
  }
  .webui-veil[hidden] { display: none !important; }
  .webui-dialog {
    width: 100%; max-width: 420px;
    background: var(--bg-elev); border: 1px solid var(--line);
    border-radius: 12px; padding: 22px;
  }
  .webui-dialog h2 { margin: 0 0 8px; font-size: 17px; font-weight: 650; color: var(--text); }
  .webui-dialog p { margin: 0 0 8px; color: var(--text-dim); font-size: 13.5px; }
  .webui-dialog .warn { color: var(--text-faint); font-size: 12.5px; }
  .webui-dialog .row { display: flex; justify-content: flex-end; gap: 10px; margin-top: 18px; }
  .webui-dialog button {
    font: inherit; font-size: 13px; padding: 8px 16px;
    border-radius: 8px; border: 1px solid var(--line); cursor: pointer;
    background: var(--bg-elev-2); color: var(--text-dim);
  }
  .webui-dialog button.danger { background: var(--err); border-color: var(--err); color: #fff; }
  .webui-dialog button:disabled { opacity: .5; cursor: default; }
  .webui-guest input[type=text] {
    width: 100%; box-sizing: border-box; font: inherit; font-size: 14px; padding: 9px 11px; margin: 6px 0;
    border-radius: 8px; border: 1px solid var(--line); background: var(--bg-elev-2); color: var(--text);
  }
  .webui-guest-check { display: flex; gap: 8px; align-items: center; color: var(--text-dim); font-size: 13px; margin: 4px 0 8px; }
  .webui-guest-error { color: var(--err) !important; }
  .webui-guest-link { margin-top: 10px; padding: 10px; border: 1px solid var(--line); border-radius: 8px; }
  .webui-guest-linkrow { display: flex; gap: 8px; align-items: center; }
  .webui-guest-linkrow input[type=text] { margin: 0; font-size: 12px; }
  .webui-guest-list { margin-top: 12px; }
  .webui-guest-head { font-size: 12px; font-weight: 600; color: var(--text-dim); margin-bottom: 4px; }
  .webui-guest-row { display: flex; gap: 10px; align-items: center; padding: 6px 0; border-top: 1px solid var(--line); color: var(--text); font-size: 13px; }
  .webui-guest-text { flex: 1; min-width: 0; }
  .webui-guest-detail { color: var(--text-faint); font-size: 12px; }
  .webui-burger {
    display: none;
    background: transparent; border: 1px solid var(--line); color: var(--text-dim);
    border-radius: 8px; padding: 5px 9px; font-size: 14px; cursor: pointer;
  }

  /* On a phone the tree becomes a drawer over the conversation, and the
     furniture around the chat has to give up room to the chat itself. */
  @media (max-width: 720px) {
    .webui-side {
      position: fixed; z-index: 40; top: 0; bottom: 0; left: 0;
      flex-basis: 82vw; max-width: 320px;
      transform: translateX(-100%); transition: transform .18s ease;
      box-shadow: 0 0 40px rgba(0,0,0,.55);
    }
    .webui-shell.drawer-open .webui-side { transform: translateX(0); }
    .webui-burger { display: inline-block; }

    /* The top row holds a burger, a title, a theme toggle, a model picker, a
       status line and Clear. At this width they do not fit, and without
       wrapping the picker simply runs off the right edge. */
    .topbar { padding: 8px 10px; gap: 8px; flex-wrap: wrap; }
    .topbar .brand .sub { display: none; }
    .topbar .actions { gap: 6px; flex-wrap: wrap; justify-content: flex-end; }
    .webui-model { max-width: 46vw; font-size: 12px; }
    .webui-effort { font-size: 12px; padding: 5px 7px; }
    /* The dot still says whether it is working; the words are what cost room,
       and the activity bar spells them out anyway. */
    .statusline #statustext { display: none; }

    /* Give the text box the space back. */
    .composer { padding: 8px 10px; }
    .composer-inner { gap: 6px; padding: 8px 8px 8px 10px; }
    .composer textarea { min-width: 0; }
    .composer .send, .composer .stop { padding: 8px 12px; }
    .webui-clip { padding: 6px; font-size: 16px; }

    .webui-attach-bar { padding: 8px 12px; }
    .webui-chip { max-width: 100%; }

    /* The tool line has no room beside the elapsed time, so it wraps under it
       rather than being truncated to nothing. */
    .webui-activity { padding: 7px 12px; flex-wrap: wrap; }
    .webui-activity .tool { margin-left: 0; flex-basis: 100%; max-width: 100%; }

    .webui-menu { min-width: 60vw; }

    /* The role label is a full word in a gutter beside every message, which on a
       phone costs more width than the conversation can spare. Reduced to an
       initial in a circle: the side it sits on already says which is which, so
       the word was carrying almost no information. */
    .meta {
      font-size: 0;               /* hides the word without touching the markup */
      display: flex; align-items: center; gap: 6px;
      margin: 0 6px 0 0;
    }
    .turn.user .meta { margin: 0 0 0 6px; order: 2; }
    .meta::before {
      content: "A";
      flex: 0 0 auto;
      width: 22px; height: 22px; border-radius: 50%;
      display: inline-flex; align-items: center; justify-content: center;
      font-size: 11px; font-weight: 700; letter-spacing: 0;
      background: var(--accent); color: #fff;
    }
    .turn.user .meta::before {
      content: "Y";
      background: var(--bg-elev-2); color: var(--text-dim);
    }
    .meta .copy-btn { font-size: 11px; margin-left: 0; }

    /* Five separate controls in the top row is more than it can hold. Theme,
       fullscreen and effort move behind one button; the model picker and Clear
       stay out, being the two that get used mid-conversation. */
    .webui-overflow { display: inline-block; }
    .webui-tools {
      display: none;
      position: absolute; right: 10px; top: 46px; z-index: 75;
      flex-direction: column; gap: 6px;
      padding: 8px;
      background: var(--bg-elev); border: 1px solid var(--line);
      border-radius: 10px; box-shadow: 0 8px 28px rgba(0,0,0,.35);
    }
    .webui-tools.open { display: flex; }
    .webui-tools > * { width: 100%; text-align: left; }

    /* The drawer covers the burger that opened it, so without these the only
       way out is to pick a chat. */
    .webui-side-close { display: inline-block; }
  }

  /* At desk width the tree is part of the page and never covers anything, so
     there is nothing to dismiss. */
  @media (min-width: 721px) {
    .webui-scrim { display: none !important; }

    /* The Shell pins its column to 760px, which suits the narrow WebView it was
       written for and leaves most of a desktop window empty. --col drives both
       the transcript and the composer, so widening it here keeps the two
       aligned. Left alone below this width, where 760px already exceeds the
       viewport and the column fills it. */
    :root { --col: 90%; }
  }

  /* Search. The desktop has Ctrl+Shift+F over every transcript on the machine;
     this is the same gesture from a browser, with the same switches. A panel
     under a magnifier rather than a page, because searching is how you get
     somewhere else - it should not be somewhere you have to leave. */
  .webui-search-btn { font-size: 15px; line-height: 1; padding: 6px 9px; }
  .webui-search {
    position: absolute; top: 52px; right: 16px; z-index: 42;
    width: min(600px, calc(100vw - 32px)); max-height: 72vh;
    display: flex; flex-direction: column;
    background: var(--bg-elev); border: 1px solid var(--line);
    border-radius: 10px; padding: 8px;
    box-shadow: 0 12px 32px rgba(0,0,0,0.32);
  }
  .webui-search[hidden] { display: none !important; }
  .webui-search input[type=search] {
    flex: 0 0 auto; width: 100%; box-sizing: border-box;
    font: inherit; font-size: 14px; padding: 9px 11px;
    border-radius: 8px; border: 1px solid var(--line);
    background: var(--bg); color: var(--text);
  }
  .webui-search input[type=search]:focus { outline: none; border-color: var(--accent); }
  .webui-search .switches {
    flex: 0 0 auto; display: flex; flex-wrap: wrap; gap: 4px 14px; align-items: center;
    padding: 8px 4px 2px; font-size: 12px; color: var(--text-dim);
  }
  .webui-search .switches label { display: inline-flex; align-items: center; gap: 5px; cursor: pointer; }
  .webui-search .switches label.off { opacity: .5; cursor: default; }
  .webui-search .switches select {
    font: inherit; font-size: 12px; padding: 2px 6px; border-radius: 6px;
    border: 1px solid var(--line); background: var(--bg); color: var(--text);
  }
  .webui-search .switches .sortwrap { margin-left: auto; display: inline-flex; gap: 4px; align-items: center; }
  .webui-search .switches .dir {
    font: inherit; font-size: 12px; padding: 2px 7px; border-radius: 6px; cursor: pointer;
    border: 1px solid var(--line); background: var(--bg-elev-2); color: var(--text-dim);
  }
  .webui-search .note {
    flex: 0 0 auto; padding: 8px 4px 4px;
    font-size: 11.5px; color: var(--text-faint);
  }
  .webui-search .results { flex: 1 1 auto; overflow-y: auto; margin-top: 4px; }
  .webui-search .hit {
    display: block; width: 100%; text-align: left; font: inherit;
    padding: 9px 10px; margin-top: 3px; cursor: pointer;
    border-radius: 8px; border: 1px solid transparent; background: transparent;
    color: var(--text-dim);
  }
  .webui-search .hit:hover, .webui-search .hit.on {
    background: var(--bg-elev-2); border-color: var(--line);
  }
  .webui-search .hit .name {
    display: flex; align-items: baseline; gap: 8px; flex-wrap: wrap;
    color: var(--text); font-weight: 600; font-size: 13px;
  }
  .webui-search .hit .name .proj {
    flex: 0 0 auto; font-weight: 400; font-size: 11.5px; color: var(--accent);
  }
  .webui-search .hit .name .count {
    flex: 0 0 auto; font-weight: 400; font-size: 11.5px; color: var(--text-faint);
  }
  .webui-search .hit .name .when {
    flex: 0 0 auto; margin-left: auto; font-weight: 400; font-size: 11px; color: var(--text-faint);
  }
  .webui-search .hit .line {
    margin-top: 4px; font-size: 12.5px; line-height: 1.45;
    overflow: hidden; text-overflow: ellipsis; white-space: nowrap;
  }
  .webui-search .hit .line .who {
    font-size: 10.5px; letter-spacing: .05em; text-transform: uppercase;
    color: var(--text-faint); margin-right: 6px;
  }
  /* A hit found by meaning need not contain the words typed, and a summary is
     compaction's words rather than anybody's. Both are worth a tag. */
  .webui-search .hit .line .tag {
    font-size: 10px; letter-spacing: .04em; text-transform: uppercase;
    color: var(--accent); margin-right: 6px; border: 1px solid currentColor;
    border-radius: 999px; padding: 0 5px;
  }
  .webui-search .hit .line mark {
    background: rgba(212, 164, 65, .28); color: var(--text);
    border-radius: 3px; padding: 0 1px;
  }

  /* Scheduled tasks: a button in the header and a panel under it - something
     to glance at, act on and close, not somewhere to be. The full calendar,
     with the month grid and the editor, is a dialog opened from the panel. */
  .webui-calendar-btn { position: relative; font-size: 15px; line-height: 1; padding: 6px 9px; }
  .webui-calendar-btn .count {
    position: absolute; top: -6px; right: -6px;
    min-width: 17px; height: 17px; padding: 0 4px;
    border-radius: 9px; background: var(--bg-elev-2); color: var(--text-dim);
    border: 1px solid var(--line);
    font-size: 11px; line-height: 15px; text-align: center; font-weight: 600;
  }
  .webui-calendar-btn .count[hidden] { display: none !important; }
  .webui-calendar {
    position: absolute; top: 52px; right: 16px; z-index: 40;
    width: min(460px, calc(100vw - 32px)); max-height: 66vh; overflow-y: auto;
    background: var(--bg-elev); border: 1px solid var(--line);
    border-radius: 10px; padding: 8px;
    box-shadow: 0 12px 32px rgba(0,0,0,0.32);
  }
  .webui-calendar[hidden] { display: none !important; }
  .webui-calendar h4 {
    margin: 4px 6px 8px; font-size: 11px; letter-spacing: .06em;
    text-transform: uppercase; color: var(--text-faint); font-weight: 600;
  }
  .webui-calendar .empty { color: var(--text-faint); padding: 14px; text-align: center; }
  .webui-calendar .note { color: var(--text-faint); font-size: 12px; padding: 6px 10px 4px; }
  .webui-calendar .item {
    padding: 10px 12px; border-radius: 8px; border: 1px solid transparent;
  }
  .webui-calendar .item .title { color: var(--text); font-weight: 600; display: flex; align-items: center; gap: 8px; flex-wrap: wrap; }
  .webui-calendar .item .title .name { cursor: pointer; }
  .webui-calendar .item .title .name:hover { text-decoration: underline; }
  .webui-calendar .item .state {
    flex: 0 0 auto; font-size: 10.5px; letter-spacing: .05em; text-transform: uppercase;
    padding: 2px 7px; border-radius: 999px;
    border: 1px solid currentColor; color: var(--text-faint);
  }
  .webui-calendar .item .state.pending   { color: var(--accent); }
  .webui-calendar .item .state.running   { color: #3fa96a; }
  .webui-calendar .item .state.paused    { color: #d9a441; }
  .webui-calendar .item .state.completed { color: var(--text-faint); }
  .webui-calendar .item .state.cancelled { color: var(--text-faint); opacity: .6; }
  .webui-calendar .item .meta { color: var(--text-faint); font-size: 12px; margin-top: 4px; }
  .webui-calendar .item .meta .chat { cursor: pointer; color: var(--text-dim); }
  .webui-calendar .item .meta .chat:hover { text-decoration: underline; }
  .webui-calendar .item .last { color: var(--text-dim); font-size: 12.5px; margin-top: 5px; }
  .webui-calendar .item .last.failed { color: var(--err); }
  .webui-calendar .item .last .snippet {
    display: block; color: var(--text-faint); white-space: nowrap; overflow: hidden; text-overflow: ellipsis;
  }
  .webui-calendar .actions-row { display: flex; gap: 6px; margin-top: 8px; flex-wrap: wrap; }
  .webui-calendar .actions-row button {
    font: inherit; font-size: 12px; padding: 3px 9px; border-radius: 6px; cursor: pointer;
    border: 1px solid var(--line); background: var(--bg-elev); color: var(--text);
  }
  .webui-calendar .actions-row button:hover:not(:disabled) { background: var(--bg-elev-2); }
  .webui-calendar .actions-row button:disabled { opacity: 0.5; cursor: default; }
  .webui-calendar .actions-row button.danger { color: var(--err); }
  .webui-calendar .item .problem { color: var(--err); font-size: 12px; margin-top: 6px; }

  /* The full calendar: the desktop's Calendar view as a dialog. Wide, because
     it is three panes - month or list, details, editor - not a prompt. */
  .webui-calveil { align-items: stretch; padding: 18px; }
  .webui-caldlg {
    width: 100%; max-width: 1180px; height: 100%; max-height: calc(100vh - 36px); margin: auto;
    display: flex; flex-direction: column; overflow: hidden; position: relative;
    background: var(--bg); border: 1px solid var(--line); border-radius: 12px;
  }
  .webui-caldlg .cal-head {
    display: flex; align-items: center; gap: 12px; flex-wrap: wrap;
    padding: 14px 18px 10px; border-bottom: 1px solid var(--line);
  }
  .webui-caldlg .cal-head h2 { margin: 0; font-size: 20px; font-weight: 650; color: var(--text); }
  .webui-caldlg .cal-head .sub { color: var(--text-faint); font-size: 12.5px; }
  .webui-caldlg .cal-head .grow { flex: 1 1 auto; }
  .webui-caldlg button {
    font: inherit; font-size: 12.5px; padding: 6px 12px; border-radius: 8px; cursor: pointer;
    border: 1px solid var(--line); background: var(--bg-elev-2); color: var(--text);
  }
  .webui-caldlg button:hover:not(:disabled) { background: var(--bg-elev); }
  .webui-caldlg button:disabled { opacity: .5; cursor: default; }
  .webui-caldlg button.primary { background: var(--accent); border-color: var(--accent); color: #fff; }
  .webui-caldlg button.primary:hover:not(:disabled) { background: var(--accent); filter: brightness(1.08); }
  .webui-caldlg button.danger { color: var(--err); }
  .webui-caldlg button.on { border-color: var(--accent); color: var(--accent); }
  .webui-caldlg input, .webui-caldlg select, .webui-caldlg textarea {
    font: inherit; font-size: 12.5px; padding: 6px 8px; border-radius: 6px; min-width: 0;
    border: 1px solid var(--line); background: var(--bg); color: var(--text);
  }
  .webui-caldlg textarea { resize: vertical; min-height: 90px; }
  .webui-caldlg input:focus, .webui-caldlg select:focus, .webui-caldlg textarea:focus { outline: 0; border-color: var(--accent); }
  .webui-caldlg .cal-tools {
    display: flex; gap: 8px; flex-wrap: wrap; align-items: center;
    padding: 10px 18px; border-bottom: 1px solid var(--line);
  }
  .webui-caldlg .cal-tools input[type=search] { flex: 1 1 220px; }
  .webui-caldlg .cal-tools .summary { color: var(--text-faint); font-size: 12px; margin-left: auto; }
  .webui-caldlg .cal-error {
    margin: 10px 18px 0; padding: 8px 12px; border-radius: 8px;
    background: var(--bg-elev-2); color: var(--err); font-size: 12.5px;
  }
  .webui-caldlg .cal-error[hidden] { display: none !important; }
  .webui-caldlg .cal-body { flex: 1 1 auto; display: flex; min-height: 0; }
  .webui-caldlg .cal-left { flex: 1 1 50%; min-width: 0; display: flex; flex-direction: column; overflow: hidden; }
  .webui-caldlg .cal-right {
    flex: 1 1 50%; min-width: 0; overflow-y: auto; border-left: 1px solid var(--line); padding: 16px 18px;
  }
  .webui-caldlg .cal-right[hidden] { display: none !important; }
  .webui-caldlg .cal-month { padding: 10px 18px 6px; border-bottom: 1px solid var(--line); }
  .webui-caldlg .cal-month[hidden] { display: none !important; }
  .webui-caldlg .cal-month .nav { display: flex; align-items: center; gap: 8px; margin-bottom: 8px; }
  .webui-caldlg .cal-month .nav .title { flex: 1 1 auto; text-align: center; font-weight: 600; color: var(--text); }
  .webui-caldlg .cal-grid { display: grid; grid-template-columns: repeat(7, 1fr); gap: 2px; }
  .webui-caldlg .cal-grid .dow { text-align: center; font-size: 11px; color: var(--text-faint); padding: 2px 0 4px; }
  .webui-caldlg .cal-grid .day {
    min-height: 46px; padding: 4px 6px; border-radius: 6px; border: 1px solid transparent;
    background: var(--bg-elev); cursor: pointer; text-align: left; display: flex; flex-direction: column; gap: 2px;
  }
  .webui-caldlg .cal-grid .day:hover { border-color: var(--line); }
  .webui-caldlg .cal-grid .day.out { opacity: .45; }
  .webui-caldlg .cal-grid .day.today { border-color: var(--text-faint); }
  .webui-caldlg .cal-grid .day.selected { border-color: var(--accent); background: var(--accent-soft); }
  .webui-caldlg .cal-grid .day .n { font-size: 12px; color: var(--text); }
  .webui-caldlg .cal-grid .day .c { font-size: 10px; color: var(--accent); }
  .webui-caldlg .cal-list { flex: 1 1 auto; overflow-y: auto; padding: 10px 18px; }
  .webui-caldlg .cal-list .empty { text-align: center; color: var(--text-faint); padding: 40px 20px; }
  .webui-caldlg .cal-list .empty h3 { color: var(--text); margin: 0 0 8px; font-size: 18px; }
  .webui-caldlg .cal-row {
    padding: 10px 12px; margin-bottom: 6px; border-radius: 10px; cursor: pointer;
    border: 1px solid var(--line); background: var(--bg-elev);
  }
  .webui-caldlg .cal-row:hover { background: var(--bg-elev-2); }
  .webui-caldlg .cal-row.selected { border-color: var(--accent); }
  .webui-caldlg .cal-row .top { display: flex; justify-content: space-between; font-size: 11px; }
  .webui-caldlg .cal-row .top .group { color: var(--accent); }
  .webui-caldlg .cal-row .top .state { color: var(--text-faint); }
  .webui-caldlg .cal-row .title { color: var(--text); font-size: 15px; font-weight: 600; margin-top: 2px; }
  .webui-caldlg .cal-row .muted { color: var(--text-faint); font-size: 12px; }
  .webui-caldlg .cal-row .next { color: var(--text); font-size: 12px; font-weight: 600; margin-top: 2px; }
  .webui-caldlg .cal-row .err { color: var(--err); }
  .webui-caldlg .cal-row .busy { margin-top: 6px; height: 2px; background: linear-gradient(90deg, var(--accent), transparent); animation: webuiBusy 1.2s linear infinite; background-size: 200% 100%; }
  @keyframes webuiBusy { from { background-position: 200% 0; } to { background-position: -200% 0; } }
  .webui-caldlg .cal-right h3 { margin: 0 0 4px; font-size: 20px; color: var(--text); }
  .webui-caldlg .cal-right .muted { color: var(--text-faint); font-size: 12.5px; }
  .webui-caldlg .cal-right .label { font-size: 11px; letter-spacing: .06em; text-transform: uppercase; color: var(--text-faint); margin: 14px 0 4px; font-weight: 600; }
  .webui-caldlg .cal-right .text { color: var(--text-dim); font-size: 13px; white-space: pre-wrap; }
  .webui-caldlg .cal-right .btns { display: flex; flex-wrap: wrap; gap: 6px; margin-top: 10px; }
  .webui-caldlg .cal-right details { margin-top: 8px; }
  .webui-caldlg .cal-right summary { cursor: pointer; color: var(--text-dim); font-size: 12.5px; }
  .webui-caldlg .run { border: 1px solid var(--line); border-radius: 8px; padding: 8px 10px; margin-top: 8px; background: var(--bg-elev); }
  .webui-caldlg .run .top { display: flex; justify-content: space-between; font-size: 12.5px; }
  .webui-caldlg .run .top .o { font-weight: 600; color: var(--text); }
  .webui-caldlg .run .top .o.bad { color: var(--err); }
  .webui-caldlg .run .sum { color: var(--text-dim); font-size: 12.5px; white-space: pre-wrap; max-height: 180px; overflow-y: auto; margin-top: 4px; }
  .webui-caldlg .run .open { margin-top: 6px; font-size: 11.5px; padding: 2px 8px; }
  .webui-caldlg .cal-overlay {
    position: absolute; inset: 0; background: rgba(0,0,0,.55); z-index: 5;
    display: flex; align-items: center; justify-content: center; padding: 16px;
  }
  .webui-caldlg .cal-overlay[hidden] { display: none !important; }
  .webui-caldlg .cal-editor {
    width: 100%; max-width: 640px; max-height: 100%; overflow-y: auto;
    background: var(--bg-elev); border: 1px solid var(--line); border-radius: 12px; padding: 18px 20px;
    display: flex; flex-direction: column; gap: 8px;
  }
  .webui-caldlg .cal-editor.narrow { max-width: 420px; }
  .webui-caldlg .cal-editor h2 { margin: 0; font-size: 19px; color: var(--text); }
  .webui-caldlg .cal-editor .head { display: flex; justify-content: space-between; align-items: center; }
  .webui-caldlg .cal-editor label { font-size: 11px; letter-spacing: .06em; text-transform: uppercase; color: var(--text-faint); font-weight: 600; margin-top: 6px; }
  .webui-caldlg .cal-editor .hint { color: var(--text-faint); font-size: 12px; }
  .webui-caldlg .cal-editor .cols { display: flex; gap: 10px; flex-wrap: wrap; }
  .webui-caldlg .cal-editor .cols > * { flex: 1 1 140px; }
  .webui-caldlg .cal-editor .check { display: flex; align-items: center; gap: 6px; color: var(--text-dim); font-size: 12.5px; text-transform: none; letter-spacing: 0; font-weight: 400; }
  .webui-caldlg .cal-editor .preview { background: var(--bg); border: 1px solid var(--line); border-radius: 8px; padding: 8px 10px; font-size: 12.5px; color: var(--text-dim); white-space: pre-wrap; }
  .webui-caldlg .cal-editor .preview.bad { color: var(--err); }
  .webui-caldlg .cal-editor .row { display: flex; justify-content: flex-end; gap: 8px; margin-top: 8px; }
  .webui-caldlg .cal-editor .err { color: var(--err); font-size: 12.5px; }
  .webui-caldlg [hidden] { display: none !important; }
  @media (max-width: 860px) {
    .webui-caldlg .cal-body { flex-direction: column; overflow-y: auto; }
    .webui-caldlg .cal-left { flex: 0 0 auto; overflow: visible; }
    .webui-caldlg .cal-list { overflow: visible; }
    .webui-caldlg .cal-right { border-left: 0; border-top: 1px solid var(--line); overflow: visible; }
  }
  @media (max-width: 720px) {
    .webui-search, .webui-calendar { right: 8px; left: 8px; width: auto; }
  }
</style>
<script>
(function () {
  var socket = null;
  var retryDelay = 500;
  var closedByUs = false;
  var treeEl = null;
  var shellEl = null;
  var modelEl = null;
  var veilEl = null;
  var themeEl = null;
  var lastStatus = null;   // the master's last reported GenerationStatus
  var activityEl = null;
  var busySince = 0;       // ms timestamp the current turn started
  var tickHandle = null;
  var lastTool = null;     // {current, count} parsed from the transcript
  var attachBar = null;
  var dropVeil = null;
  var fileInput = null;
  var dragDepth = 0;       // dragenter/leave fire per element; count them
  var menuEl = null;
  var promptEl = null;
  var scrimEl = null;
  var permEl = null;
  var questionEl = null;
  var fullEl = null;
  var effortEl = null;
  var toolsEl = null;
  var expanded = readExpanded();        // node key -> this viewer's expand state

  // Which branches this browser has open, remembered per browser. Only the OPEN
  // keys are stored, so anything unknown - a chat created since, a device that
  // just appeared - still starts closed.
  function readExpanded() {
    var map = Object.create(null);
    try {
      var raw = JSON.parse(localStorage.getItem("automaton.tree") || "[]");
      if (Array.isArray(raw)) {
        for (var i = 0; i < raw.length; i++) {
          if (typeof raw[i] === "string") map[raw[i]] = true;
        }
      }
    } catch (e) {
      // Private window, blocked site data, or a corrupt value: start collapsed.
    }
    return map;
  }

  function saveExpanded() {
    try {
      var open = [];
      for (var k in expanded) {
        if (Object.prototype.hasOwnProperty.call(expanded, k) && expanded[k]) open.push(k);
      }
      localStorage.setItem("automaton.tree", JSON.stringify(open));
    } catch (e) {
      // The branch still opens; it just will not be remembered.
    }
  }

  function setStatus(text, busy) {
    try {
      window.automaton.applyEvent({ event: "GenerationStatus", isBusy: !!busy, statusText: text });
    } catch (e) {}
  }

  // ---------- Sidebar construction ----------
  function buildSidebar() {
    var app = document.querySelector(".app");
    if (!app || !app.parentNode) return;

    shellEl = document.createElement("div");
    shellEl.className = "webui-shell";

    var side = document.createElement("aside");
    side.className = "webui-side";
    side.innerHTML =
      '<div class="webui-side-head"><span>Chats</span>' +
        '<button class="webui-side-close" type="button" id="webuiSideClose" ' +
                'aria-label="Close chat list">\u00D7</button>' +
      '</div>' +
      '<div class="webui-tree" id="webuiTree">' +
        '<div class="webui-empty">Loading\u2026</div>' +
      '</div>';

    app.parentNode.insertBefore(shellEl, app);
    shellEl.appendChild(side);
    shellEl.appendChild(app);
    treeEl = side.querySelector("#webuiTree");

    // Drawer toggle, only visible on narrow screens.
    var burger = document.createElement("button");
    burger.className = "webui-burger";
    burger.type = "button";
    burger.setAttribute("aria-label", "Toggle chat list");
    burger.textContent = "\u2630";
    burger.addEventListener("click", function () { setDrawer(!isDrawerOpen()); });
    var brand = app.querySelector(".topbar .brand");
    if (brand && brand.parentNode) brand.parentNode.insertBefore(burger, brand);

    // The drawer covers the burger that opened it, so it needs its own ways out:
    // the close button in its header, a tap on the page beside it, and Escape.
    side.querySelector("#webuiSideClose").addEventListener("click", function () { setDrawer(false); });

    scrimEl = document.createElement("div");
    scrimEl.className = "webui-scrim";
    scrimEl.hidden = true;
    scrimEl.addEventListener("click", function () { setDrawer(false); });
    document.body.appendChild(scrimEl);

    document.addEventListener("keydown", function (e) {
      if (e.key === "Escape" && isDrawerOpen()) setDrawer(false);
    });

    // The Shell's stock empty-state points at a "Run demo" button that hosted
    // mode hides, so it would send a browser user looking for a control that
    // is not there.
    var empty = app.querySelector("#empty");
    if (empty) empty.textContent = "Pick a chat on the left to get started.";

    buildToolsTray(app);
    buildModelPicker(app);
    buildEffortButton(app);
    buildFullscreenToggle(app);
    buildThemeToggle(app);
    buildClearButton(app);
    buildActivityBar(app);
    buildAttachments(app);
    buildNodeMenu();
    buildSearch(app);
    buildCalendar(app);
  }

  // ---------- Tree context menu ----------
  var menuNode = null;   // the node the open menu belongs to

  function buildNodeMenu() {
    menuEl = document.createElement("div");
    menuEl.className = "webui-menu";
    menuEl.hidden = true;
    menuEl.innerHTML =
      '<div class="head" id="webuiMenuHead"></div>' +
      '<button type="button" id="webuiMenuNew">New chat</button>' +
      '<button type="button" id="webuiMenuRename">Rename\u2026</button>' +
      '<button type="button" id="webuiMenuGuest">Invite a guest\u2026</button>' +
      '<button type="button" class="danger" id="webuiMenuDelete">Delete\u2026</button>';
    document.body.appendChild(menuEl);

    menuEl.querySelector("#webuiMenuNew").addEventListener("click", function () {
      var n = menuNode; hideMenu();
      if (n) post({ type: "createChat", key: n.key });
    });
    menuEl.querySelector("#webuiMenuRename").addEventListener("click", function () {
      var n = menuNode; hideMenu();
      if (n) askText("Rename chat", n.label, function (name) {
        post({ type: "renameChat", key: n.key, text: name });
      });
    });
    menuEl.querySelector("#webuiMenuGuest").addEventListener("click", function () {
      var n = menuNode; hideMenu();
      if (n) openGuestDialog(n);
    });
    menuEl.querySelector("#webuiMenuDelete").addEventListener("click", function () {
      var n = menuNode; hideMenu();
      if (!n) return;
      // Confirmed here, not on the desktop - the same reasoning as Clear.
      var what = n.messageCount
        ? "\u201C" + n.label + "\u201D and its " + n.messageCount + " message" + (n.messageCount === 1 ? "" : "s")
        : "\u201C" + n.label + "\u201D";
      askConfirm("Delete chat", what + " will be deleted. This cannot be undone.", "Delete chat", function () {
        post({ type: "deleteChat", key: n.key });
      });
    });

    document.addEventListener("click", function (e) {
      if (menuEl && !menuEl.hidden && !menuEl.contains(e.target)) hideMenu();
    });
    document.addEventListener("keydown", function (e) {
      if (e.key === "Escape") hideMenu();
    });
    window.addEventListener("blur", hideMenu);
  }

  function hideMenu() { if (menuEl) { menuEl.hidden = true; menuNode = null; } }

  function openNodeMenu(node, x, y) {
    menuNode = { key: node.key, label: node.label, messageCount: 0 };
    // Ask the master what applies before showing anything, so the menu never
    // offers an action that would just fail.
    post({ type: "describeNode", key: node.key });
    menuEl.dataset.x = x;
    menuEl.dataset.y = y;
  }

  function applyNodeActions(a) {
    if (!menuEl || !menuNode || a.key !== menuNode.key) return;

    menuNode.label = a.label || menuNode.label;
    menuNode.messageCount = a.messageCount || 0;

    menuEl.querySelector("#webuiMenuHead").textContent = menuNode.label;
    menuEl.querySelector("#webuiMenuNew").disabled = !a.canCreateChat;
    menuEl.querySelector("#webuiMenuRename").disabled = !a.canRename;
    menuEl.querySelector("#webuiMenuDelete").disabled = !a.canDelete;
    // Shown only where it applies: a chat on the master itself (GUESTS.md).
    menuEl.querySelector("#webuiMenuGuest").hidden = !a.canInviteGuest;

    if (!a.canCreateChat && !a.canRename && !a.canDelete && !a.canInviteGuest) { hideMenu(); return; }

    menuEl.hidden = false;
    // Placed after unhiding so the measured size is real, and kept on screen.
    var x = parseInt(menuEl.dataset.x, 10) || 0;
    var y = parseInt(menuEl.dataset.y, 10) || 0;
    var r = menuEl.getBoundingClientRect();
    menuEl.style.left = Math.max(4, Math.min(x, window.innerWidth  - r.width  - 6)) + "px";
    menuEl.style.top  = Math.max(4, Math.min(y, window.innerHeight - r.height - 6)) + "px";
  }

  // ---------- Small dialogs ----------
  function ensurePrompt() {
    if (promptEl) return;
    promptEl = document.createElement("div");
    promptEl.className = "webui-veil";
    promptEl.hidden = true;
    promptEl.innerHTML =
      '<div class="webui-dialog" role="dialog" aria-modal="true">' +
        '<h2 id="webuiPromptTitle"></h2>' +
        '<p id="webuiPromptBody"></p>' +
        '<input id="webuiPromptInput" type="text" hidden>' +
        '<div class="row">' +
          '<button type="button" id="webuiPromptCancel">Cancel</button>' +
          '<button type="button" class="danger" id="webuiPromptOk">OK</button>' +
        '</div>' +
      '</div>';
    document.body.appendChild(promptEl);
    promptEl.addEventListener("click", function (e) { if (e.target === promptEl) closePrompt(); });
  }

  function closePrompt() { if (promptEl) promptEl.hidden = true; }

  function openPrompt(title, body, okLabel, withInput, initial, onOk) {
    ensurePrompt();
    promptEl.querySelector("#webuiPromptTitle").textContent = title;
    var bodyEl = promptEl.querySelector("#webuiPromptBody");
    bodyEl.textContent = body || "";
    bodyEl.hidden = !body;

    var input = promptEl.querySelector("#webuiPromptInput");
    input.hidden = !withInput;
    input.value = initial || "";

    var ok = promptEl.querySelector("#webuiPromptOk");
    ok.textContent = okLabel;

    // Replaced rather than added to, so a second open does not stack handlers.
    var freshOk = ok.cloneNode(true);
    ok.parentNode.replaceChild(freshOk, ok);
    freshOk.addEventListener("click", function () {
      var v = input.value;
      closePrompt();
      onOk(v);
    });

    var cancel = promptEl.querySelector("#webuiPromptCancel");
    var freshCancel = cancel.cloneNode(true);
    cancel.parentNode.replaceChild(freshCancel, cancel);
    freshCancel.addEventListener("click", closePrompt);

    promptEl.hidden = false;
    if (withInput) {
      input.focus();
      input.select();
      input.onkeydown = function (e) { if (e.key === "Enter") freshOk.click(); };
    }
  }

  function askText(title, initial, onOk) {
    openPrompt(title, "", "Rename", true, initial, function (v) {
      if (v && v.trim()) onOk(v.trim());
    });
  }

  function askConfirm(title, body, okLabel, onOk) {
    openPrompt(title, body, okLabel, false, "", function () { onOk(); });
  }

  // ---------- Guest invites (GUESTS.md) ----------
  // A single-use link into one chat. The master makes it and keeps only a hash, so
  // the link is shown here once, straight from the answer to this browser's request.
  var guestEl = null;
  var guestKey = null;

  function ensureGuestDialog() {
    if (guestEl) return;
    guestEl = document.createElement("div");
    guestEl.className = "webui-veil";
    guestEl.hidden = true;
    guestEl.innerHTML =
      '<div class="webui-dialog webui-guest" role="dialog" aria-modal="true">' +
        '<h2>Invite a guest</h2>' +
        '<p id="webuiGuestIntro"></p>' +
        '<input id="webuiGuestName" type="text" maxlength="40" placeholder="Guest name" autocomplete="off">' +
        '<label class="webui-guest-check"><input id="webuiGuestHistory" type="checkbox"> Let them see the conversation so far</label>' +
        '<p class="webui-guest-error" id="webuiGuestError" hidden></p>' +
        '<div class="webui-guest-link" id="webuiGuestLinkBox" hidden>' +
          '<p>Send this link to your guest. It is shown only now.</p>' +
          '<div class="webui-guest-linkrow">' +
            '<input id="webuiGuestLink" type="text" readonly>' +
            '<button type="button" id="webuiGuestCopy">Copy</button>' +
          '</div>' +
          '<p class="warn" id="webuiGuestWarn" hidden></p>' +
        '</div>' +
        '<div class="webui-guest-list" id="webuiGuestList"></div>' +
        '<div class="row">' +
          '<button type="button" id="webuiGuestClose">Close</button>' +
          '<button type="button" class="danger" id="webuiGuestCreate">Create link</button>' +
        '</div>' +
      '</div>';
    document.body.appendChild(guestEl);

    guestEl.addEventListener("click", function (e) { if (e.target === guestEl) closeGuestDialog(); });
    guestEl.querySelector("#webuiGuestClose").addEventListener("click", closeGuestDialog);
    guestEl.querySelector("#webuiGuestCreate").addEventListener("click", createGuestInvite);
    guestEl.querySelector("#webuiGuestName").addEventListener("keydown", function (e) {
      if (e.key === "Enter") createGuestInvite();
    });
    guestEl.querySelector("#webuiGuestCopy").addEventListener("click", function () {
      var input = guestEl.querySelector("#webuiGuestLink");
      var button = guestEl.querySelector("#webuiGuestCopy");
      var done = function () { button.textContent = "Copied"; };
      var fallback = function () {
        // No clipboard API (an insecure origin, or permission refused): select it
        // so a long-press or Ctrl+C takes it.
        input.focus();
        input.select();
        button.textContent = "Selected";
      };
      try {
        if (navigator.clipboard && navigator.clipboard.writeText) {
          navigator.clipboard.writeText(input.value).then(done, fallback);
        } else {
          fallback();
        }
      } catch (e) {
        fallback();
      }
    });
    document.addEventListener("keydown", function (e) {
      if (e.key === "Escape" && guestEl && !guestEl.hidden) closeGuestDialog();
    });
  }

  function openGuestDialog(node) {
    ensureGuestDialog();
    guestKey = node.key;
    guestEl.querySelector("#webuiGuestIntro").textContent =
      "Into \u201C" + node.label + "\u201D. The link works once. The guest sees only this chat, " +
      "and the assistant answers them with no tools.";
    guestEl.querySelector("#webuiGuestName").value = "";
    guestEl.querySelector("#webuiGuestHistory").checked = false;
    guestEl.querySelector("#webuiGuestError").hidden = true;
    guestEl.querySelector("#webuiGuestLinkBox").hidden = true;
    guestEl.querySelector("#webuiGuestLink").value = "";
    guestEl.querySelector("#webuiGuestList").textContent = "";
    guestEl.querySelector("#webuiGuestCreate").disabled = false;
    guestEl.hidden = false;
    guestEl.querySelector("#webuiGuestName").focus();
    post({ type: "listGuests", key: guestKey });
  }

  function closeGuestDialog() {
    if (!guestEl) return;
    guestEl.hidden = true;
    guestKey = null;
    // The link is shown once; it is not left sitting in a hidden field.
    guestEl.querySelector("#webuiGuestLink").value = "";
  }

  function showGuestError(text) {
    var el = guestEl.querySelector("#webuiGuestError");
    el.textContent = text || "";
    el.hidden = !text;
  }

  function createGuestInvite() {
    if (!guestEl || !guestKey) return;
    var name = guestEl.querySelector("#webuiGuestName").value.trim();
    if (!name) { showGuestError("Give the guest a name. The assistant and the chat use it to tell them apart."); return; }
    showGuestError("");
    guestEl.querySelector("#webuiGuestCreate").disabled = true;
    var options = guestEl.querySelector("#webuiGuestHistory").checked ? ["history"] : [];
    if (!post({ type: "inviteGuest", key: guestKey, text: name, options: options })) {
      guestEl.querySelector("#webuiGuestCreate").disabled = false;
      showGuestError("Not connected to Automaton. Try again in a moment.");
    }
  }

  function applyGuestInvite(evt) {
    if (!guestEl || guestEl.hidden || evt.key !== guestKey) return;
    guestEl.querySelector("#webuiGuestCreate").disabled = false;
    if (!evt.ok) { showGuestError(evt.error || "The invite could not be made."); return; }

    showGuestError("");
    guestEl.querySelector("#webuiGuestName").value = "";
    guestEl.querySelector("#webuiGuestHistory").checked = false;
    guestEl.querySelector("#webuiGuestLink").value = evt.link || "";
    guestEl.querySelector("#webuiGuestCopy").textContent = "Copy";
    var warn = guestEl.querySelector("#webuiGuestWarn");
    warn.textContent = evt.warning || "";
    warn.hidden = !evt.warning;
    guestEl.querySelector("#webuiGuestLinkBox").hidden = false;
  }

  function applyGuestInvites(evt) {
    if (!guestEl || guestEl.hidden || evt.key !== guestKey) return;
    var list = guestEl.querySelector("#webuiGuestList");
    list.textContent = "";
    var invites = evt.invites || [];
    if (!invites.length) return;

    var head = document.createElement("div");
    head.className = "webui-guest-head";
    head.textContent = "Invites into this chat";
    list.appendChild(head);

    invites.forEach(function (invite) {
      var row = document.createElement("div");
      row.className = "webui-guest-row";
      var text = document.createElement("div");
      text.className = "webui-guest-text";
      var title = document.createElement("div");
      title.textContent = invite.name + " \u00B7 " + invite.status;
      var detail = document.createElement("div");
      detail.className = "webui-guest-detail";
      detail.textContent = invite.detail || "";
      text.appendChild(title);
      text.appendChild(detail);
      row.appendChild(text);
      if (invite.canEnd) {
        var end = document.createElement("button");
        end.type = "button";
        end.textContent = "End";
        end.addEventListener("click", function () {
          end.disabled = true;
          post({ type: "endGuest", key: guestKey, text: invite.id });
        });
        row.appendChild(end);
      }
      list.appendChild(row);
    });
  }

  // ---------- Attachments ----------
  function buildAttachments(app) {
    attachBar = document.createElement("div");
    attachBar.className = "webui-attach-bar";
    attachBar.hidden = true;
    var composer = app.querySelector(".composer");
    if (composer && composer.parentNode) composer.parentNode.insertBefore(attachBar, composer);

    // Hidden input driven by the paperclip; the native picker is the only way a
    // browser can read a local file.
    fileInput = document.createElement("input");
    fileInput.type = "file";
    fileInput.multiple = true;
    fileInput.style.display = "none";
    fileInput.addEventListener("change", function () {
      uploadAll(fileInput.files);
      fileInput.value = "";       // so re-picking the same file fires again
    });
    document.body.appendChild(fileInput);

    var clip = document.createElement("button");
    clip.className = "webui-clip";
    clip.type = "button";
    clip.title = "Attach files";
    clip.setAttribute("aria-label", "Attach files");
    clip.textContent = "\uD83D\uDCCE";
    clip.addEventListener("click", function () { fileInput.click(); });
    var inner = app.querySelector(".composer-inner");
    if (inner) inner.insertBefore(clip, inner.firstChild);

    dropVeil = document.createElement("div");
    dropVeil.className = "webui-drop";
    dropVeil.hidden = true;
    dropVeil.textContent = "Drop files to attach";
    document.body.appendChild(dropVeil);

    // Drag events fire for every element entered, so depth is counted rather
    // than toggled - otherwise moving over a child hides the overlay.
    window.addEventListener("dragenter", function (e) {
      if (!hasFiles(e)) return;
      e.preventDefault(); dragDepth++; dropVeil.hidden = false;
    });
    window.addEventListener("dragover", function (e) { if (hasFiles(e)) e.preventDefault(); });
    window.addEventListener("dragleave", function (e) {
      if (!hasFiles(e)) return;
      dragDepth = Math.max(0, dragDepth - 1);
      if (!dragDepth) dropVeil.hidden = true;
    });
    window.addEventListener("drop", function (e) {
      if (!hasFiles(e)) return;
      e.preventDefault(); dragDepth = 0; dropVeil.hidden = true;
      uploadAll(e.dataTransfer.files);
    });

    // Pasted screenshots arrive as files with no name of their own.
    document.addEventListener("paste", function (e) {
      if (!e.clipboardData || !e.clipboardData.files || !e.clipboardData.files.length) return;
      e.preventDefault();
      uploadAll(e.clipboardData.files);
    });
  }

  function hasFiles(e) {
    var dt = e.dataTransfer;
    if (!dt) return false;
    if (dt.types) {
      for (var i = 0; i < dt.types.length; i++) if (dt.types[i] === "Files") return true;
    }
    return false;
  }

  function uploadAll(files) {
    if (!files || !files.length) return;
    for (var i = 0; i < files.length; i++) upload(files[i]);
  }

  function upload(file) {
    setStatus("Attaching " + file.name + "\u2026", true);

    // Sent as a plain body over HTTP rather than through the socket: the socket
    // takes small frames, and a large file would have to be chunked and
    // base64-inflated to fit.
    fetch(basePath() + "/webui/attach?name=" + encodeURIComponent(file.name || "attachment"), {
      method: "POST",
      body: file
    }).then(function (r) {
      return r.json().catch(function () { return { accepted: r.ok }; });
    }).then(function (res) {
      if (res && res.accepted) {
        setStatus("Attached " + file.name, false);
      } else {
        setStatus((res && res.error) || ("Could not attach " + file.name), false);
      }
    }).catch(function () {
      setStatus("Could not attach " + file.name + " \u2014 upload failed", false);
    });
  }

  function formatSize(n) {
    if (!n && n !== 0) return "";
    if (n < 1024) return n + " B";
    if (n < 1024 * 1024) return Math.round(n / 1024) + " KB";
    return (n / (1024 * 1024)).toFixed(1) + " MB";
  }

  function applyAttachments(items) {
    if (!attachBar) return;
    items = items || [];
    attachBar.textContent = "";
    attachBar.hidden = !items.length;

    items.forEach(function (it) {
      var chip = document.createElement("span");
      chip.className = "webui-chip" + (it.error ? " bad" : "");
      chip.title = it.error ? (it.name + " \u2014 " + it.error) : it.name;

      var nm = document.createElement("span");
      nm.className = "nm";
      nm.textContent = it.name;
      chip.appendChild(nm);

      var sz = document.createElement("span");
      sz.className = "sz";
      sz.textContent = it.error ? "!" : formatSize(it.size);
      chip.appendChild(sz);

      var x = document.createElement("button");
      x.className = "x";
      x.type = "button";
      x.setAttribute("aria-label", "Remove " + it.name);
      x.textContent = "\u00D7";
      x.addEventListener("click", function () {
        post({ type: "removeAttachment", key: it.id });
      });
      chip.appendChild(x);

      attachBar.appendChild(chip);
    });
  }

  // ---------- Activity bar ----------
  function buildActivityBar(app) {
    activityEl = document.createElement("div");
    activityEl.className = "webui-activity";
    activityEl.hidden = true;
    activityEl.setAttribute("role", "status");
    activityEl.setAttribute("aria-live", "polite");
    activityEl.innerHTML =
      '<span class="pulse"></span>' +
      '<span class="elapsed" id="webuiElapsed">0s</span>' +
      '<span class="sep">\u00B7</span>' +
      '<span class="what" id="webuiWhat">Working\u2026</span>' +
      '<span class="tool" id="webuiTool"></span>';

    // Between the transcript and the composer, so it reads as a footer to the
    // conversation rather than part of the input.
    var composer = app.querySelector(".composer");
    if (composer && composer.parentNode) {
      composer.parentNode.insertBefore(activityEl, composer);
    }
  }

  function formatElapsed(ms) {
    var total = Math.floor(ms / 1000);
    var mins = Math.floor(total / 60);
    var secs = total % 60;
    if (mins < 1) return total + "s";
    return mins + "m " + (secs < 10 ? "0" : "") + secs + "s";
  }

  function renderActivity() {
    if (!activityEl) return;

    var busy = !!(lastStatus && lastStatus.isBusy);
    var wasHidden = activityEl.hidden;
    activityEl.hidden = !busy;

    // Showing the bar takes height away from the transcript. That happens right
    // after a message is sent, so without re-pinning here the message the
    // person just sent ends up half-hidden behind the bar - the scroll ran
    // while the transcript was still the taller size.
    if (wasHidden !== activityEl.hidden) {
      requestAnimationFrame(function () {
        try {
          if (window.automaton && typeof window.automaton.keepPinned === "function") {
            window.automaton.keepPinned();
          }
        } catch (e) {}
      });
    }

    if (!busy) return;

    document.getElementById("webuiElapsed").textContent =
      formatElapsed(Date.now() - busySince);

    var what = (lastStatus && lastStatus.statusText) || "";
    document.getElementById("webuiWhat").textContent = what || "Working\u2026";

    // The tool line is pinned to the right, the way the desktop keeps the
    // current call visible rather than letting it scroll away up the
    // transcript.
    var toolEl = document.getElementById("webuiTool");
    if (lastTool && lastTool.current) {
      toolEl.textContent = lastTool.count > 1
        ? lastTool.current + "  (" + lastTool.count + " calls)"
        : lastTool.current;
    } else if (lastTool && lastTool.count) {
      toolEl.textContent = lastTool.count + (lastTool.count === 1 ? " tool call" : " tool calls");
    } else {
      toolEl.textContent = "";
    }
  }

  // Starts and stops the once-a-second clock with the turn, so an idle page
  // does no work at all.
  function syncActivityClock() {
    var busy = !!(lastStatus && lastStatus.isBusy);

    if (busy && !tickHandle) {
      busySince = Date.now();
      lastTool = null;              // a new turn has not called anything yet
      tickHandle = setInterval(renderActivity, 1000);
    } else if (!busy && tickHandle) {
      clearInterval(tickHandle);
      tickHandle = null;
    }

    renderActivity();
  }

  // Tool activity rides in the transcript: the assistant message carries
  // "<toolcall>[called tool(s): N]\ncurrent: ...</toolcall>". Only the newest
  // assistant message is considered, so a finished turn's calls are not shown
  // against the next one.
  function readToolActivity(messages) {
    if (!messages) return null;

    for (var i = messages.length - 1; i >= 0; i--) {
      var m = messages[i];
      if (!m || m.role !== "Assistant" || !m.content) continue;

      var blocks = m.content.match(/<toolcall>[\s\S]*?<\/toolcall>/g);
      if (!blocks || !blocks.length) return null;

      var inner = blocks[blocks.length - 1].replace(/<\/?toolcall>/g, "");
      var current = inner.match(/current:\s*([\s\S]+?)\s*$/);
      var count = inner.match(/called tool\(s\):\s*(\d+)/);
      return {
        current: current ? current[1].replace(/\s+/g, " ") : null,
        count: count ? parseInt(count[1], 10) : null
      };
    }
    return null;
  }

  // ---------- Theme ----------
  // Three states, in this order: follow the device, then force light, then
  // force dark. "Auto" is first and is the default, so a phone that switches
  // itself to dark at night carries the page with it unless told otherwise.
  var THEMES = ["auto", "light", "dark"];
  var THEME_LABEL = { auto: "\u25D0 Auto", light: "\u2600 Light", dark: "\u263E Dark" };

  function readTheme() {
    try {
      var t = localStorage.getItem("automaton.theme");
      return (t === "light" || t === "dark") ? t : "auto";
    } catch (e) {
      return "auto";   // private window, or site data blocked
    }
  }

  function applyTheme(theme) {
    if (theme === "auto") {
      document.documentElement.removeAttribute("data-theme");
    } else {
      document.documentElement.setAttribute("data-theme", theme);
    }

    try {
      if (theme === "auto") { localStorage.removeItem("automaton.theme"); }
      else { localStorage.setItem("automaton.theme", theme); }
    } catch (e) {
      // The choice still applies to this page; it just will not be remembered.
    }

    if (themeEl) {
      themeEl.textContent = THEME_LABEL[theme];
      themeEl.title = "Theme: " + theme + " (click to change)";
    }
  }

  function buildThemeToggle(app) {
    themeEl = document.createElement("button");
    themeEl.className = "webui-theme";
    themeEl.type = "button";
    themeEl.addEventListener("click", function () {
      var next = THEMES[(THEMES.indexOf(readTheme()) + 1) % THEMES.length];
      applyTheme(next);
    });

    addTool(app, themeEl);

    // The head script already set the attribute; this syncs the button label
    // and is the single place the label is derived from the stored value.
    applyTheme(readTheme());
  }

  // ---------- Clear ----------
  function buildClearButton(app) {
    // The Shell's "Reset" only re-drew the page from the master, which in a
    // browser is indistinguishable from doing nothing. Make it the desktop's
    // Clear instead: empty this chat, having asked first.
    var btn = app.querySelector("#resetBtn");
    if (!btn) return;
    btn.textContent = "Clear";
    btn.title = "Empty this chat";

    var clone = btn.cloneNode(true);          // drops the Shell's own handler
    btn.parentNode.replaceChild(clone, btn);
    clone.addEventListener("click", function () {
      post({ type: "describeClear" });        // answered by a ClearTarget event
    });

    veilEl = document.createElement("div");
    veilEl.className = "webui-veil";
    veilEl.hidden = true;
    veilEl.innerHTML =
      '<div class="webui-dialog" role="dialog" aria-modal="true" aria-labelledby="webuiClearTitle">' +
        '<h2 id="webuiClearTitle">Clear chat</h2>' +
        '<p id="webuiClearWhat"></p>' +
        '<p class="warn">This empties the whole chat. It is not the button that clears the composer.</p>' +
        '<div class="row">' +
          '<button type="button" id="webuiClearCancel">Cancel</button>' +
          '<button type="button" class="danger" id="webuiClearGo">Clear chat</button>' +
        '</div>' +
      '</div>';
    document.body.appendChild(veilEl);

    veilEl.querySelector("#webuiClearCancel").addEventListener("click", hideClear);
    veilEl.querySelector("#webuiClearGo").addEventListener("click", function () {
      hideClear();
      post({ type: "clearChat" });
    });
    veilEl.addEventListener("click", function (e) {
      if (e.target === veilEl) hideClear();   // click-away cancels
    });
    document.addEventListener("keydown", function (e) {
      if (e.key === "Escape" && veilEl && !veilEl.hidden) hideClear();
    });
  }

  function hideClear() { if (veilEl) veilEl.hidden = true; }

  function applyClearTarget(t) {
    if (!veilEl) return;
    if (!t || !t.canClear) {
      setStatus("No chat is open to clear.", false);
      return;
    }
    var n = t.messageCount;
    veilEl.querySelector("#webuiClearWhat").textContent =
      "\u201C" + (t.chatName || "this chat") + "\u201D will lose " +
      n + (n === 1 ? " message." : " messages.");
    veilEl.hidden = false;
  }

  // ---------- Model picker ----------
  function buildModelPicker(app) {
    modelEl = document.createElement("select");
    modelEl.className = "webui-model";
    modelEl.id = "webuiModel";
    modelEl.title = "Model for this chat";
    modelEl.setAttribute("aria-label", "Model for this chat");
    modelEl.hidden = true;
    modelEl.addEventListener("change", function () {
      if (!modelEl.value) return;
      post({ type: "selectModel", key: modelEl.value });
      setStatus("Switching model\u2026", true);
    });

    // Ahead of the status line, where the desktop keeps its picker.
    var actions = app.querySelector(".topbar .actions");
    if (actions) actions.insertBefore(modelEl, actions.firstChild);
  }

  function applyModels(payload) {
    if (!modelEl) return;
    var models = (payload && payload.models) || [];

    if (!models.length) {
      // No chat open, or a chat with nothing to choose between.
      modelEl.hidden = true;
      return;
    }

    // Rebuilding while the menu is open would snap it shut under the pointer.
    if (document.activeElement !== modelEl) {
      modelEl.textContent = "";
      for (var i = 0; i < models.length; i++) {
        var m = models[i];
        var opt = document.createElement("option");
        opt.value = m.key;
        opt.textContent = m.label;
        if (m.selected) opt.selected = true;
        modelEl.appendChild(opt);
      }
    }

    modelEl.hidden = false;
    // Mirrors CanSelectChatModel: unavailable on a read-only chat, and while a
    // turn is running.
    modelEl.disabled = !payload.canSelect;

    // What the host actually ran. The picker alone only ever echoed the request
    // back, so a chat could name a model that had never answered a turn.
    var resolved = payload.resolved || "";
    var reason = payload.substitutionReason || "";
    var selectedLabel = "";
    for (var j = 0; j < models.length; j++) {
      if (models[j].selected) { selectedLabel = models[j].label || ""; break; }
    }

    if (!resolved) {
      modelEl.title = selectedLabel;
      return;
    }

    var detail = "Running: " + resolved;
    if (payload.resolvedBaseUrl) detail += "\nEndpoint: " + payload.resolvedBaseUrl;
    if (reason) detail += "\nSubstituted: " + reason;
    modelEl.title = detail;

    // Only shout when the two disagree - matching them is the normal case and
    // does not need decorating.
    var mismatch = reason || (selectedLabel.indexOf(resolved) === -1);
    if (mismatch && modelEl.selectedIndex >= 0 && document.activeElement !== modelEl) {
      var opt = modelEl.options[modelEl.selectedIndex];
      if (opt && opt.textContent.indexOf(" → ") === -1) {
        opt.textContent = opt.textContent + " → running " + resolved;
      }
    }
  }

  function isDrawerOpen() {
    return !!(shellEl && shellEl.classList.contains("drawer-open"));
  }

  function setDrawer(open) {
    if (!shellEl) return;
    shellEl.classList.toggle("drawer-open", !!open);
    if (scrimEl) scrimEl.hidden = !open;
  }

  // ---------- Permission prompt ----------
  function ensurePermissionDialog() {
    if (permEl) return;

    permEl = document.createElement("div");
    permEl.className = "webui-veil webui-perm";
    permEl.hidden = true;
    permEl.innerHTML =
      '<div class="webui-dialog" role="alertdialog" aria-modal="true" aria-labelledby="webuiPermTitle">' +
        '<h2 id="webuiPermTitle">Permission request</h2>' +
        '<p id="webuiPermMessage"></p>' +
        '<div class="detail" id="webuiPermDetail"></div>' +
        '<div class="row">' +
          '<button type="button" id="webuiPermDeny">Deny</button>' +
          '<button type="button" class="allow" id="webuiPermAllow">Allow</button>' +
        '</div>' +
      '</div>';
    document.body.appendChild(permEl);

    permEl.querySelector("#webuiPermAllow").addEventListener("click", function () {
      post({ type: "answerPermission", text: "allow" });
    });
    permEl.querySelector("#webuiPermDeny").addEventListener("click", function () {
      post({ type: "answerPermission", text: "deny" });
    });

    // No click-away and no Escape. Every other dialog here can be dismissed
    // without consequence; this one is a decision, and a stray tap must not
    // make it. It closes when the master says it has been answered - by this
    // browser, another one, or the desktop.
  }

  function applyPermission(p) {
    ensurePermissionDialog();

    if (!p.show) { permEl.hidden = true; return; }

    permEl.querySelector("#webuiPermTitle").textContent = p.title || "Permission request";
    permEl.querySelector("#webuiPermMessage").textContent = p.message || "";

    var detail = permEl.querySelector("#webuiPermDetail");
    detail.textContent = p.detail || p.details || "";
    detail.hidden = !detail.textContent;

    permEl.hidden = false;
  }

  // ---------- Question prompt ----------
  // A tool asking the person something. Like the permission prompt it holds the
  // turn open, so it cannot be dismissed by tapping away - it closes when the
  // master says it has been answered, whether that was here, at the desktop, or
  // in another browser.
  var questionPicked = [];

  function ensureQuestionDialog() {
    if (questionEl) return;

    questionEl = document.createElement("div");
    questionEl.className = "webui-veil webui-question";
    questionEl.hidden = true;
    questionEl.innerHTML =
      '<div class="webui-dialog" role="alertdialog" aria-modal="true" aria-labelledby="webuiQTitle">' +
        '<h2 id="webuiQTitle">Question</h2>' +
        '<p id="webuiQMessage"></p>' +
        '<div class="opts" id="webuiQOptions"></div>' +
        '<input class="typed" id="webuiQTyped" type="text" autocomplete="off" placeholder="Or type an answer">' +
        '<div class="row">' +
          '<button type="button" class="allow" id="webuiQSend">Answer</button>' +
        '</div>' +
      '</div>';
    document.body.appendChild(questionEl);

    questionEl.querySelector("#webuiQSend").addEventListener("click", submitQuestion);
    questionEl.querySelector("#webuiQTyped").addEventListener("keydown", function (e) {
      if (e.key === "Enter") { e.preventDefault(); submitQuestion(); }
    });
  }

  function submitQuestion() {
    var typed = questionEl.querySelector("#webuiQTyped").value || "";

    // Nothing picked and nothing typed is not an answer. The master ignores it
    // anyway; not sending spares the round trip.
    if (!questionPicked.length && !typed.trim()) return;

    post({ type: "answerQuestion", text: typed, options: questionPicked.slice() });
  }

  function applyQuestion(q) {
    ensureQuestionDialog();

    if (!q.show) {
      questionEl.hidden = true;
      questionPicked = [];
      questionEl.querySelector("#webuiQTyped").value = "";
      questionEl.dataset.signature = "";
      return;
    }

    // Only rebuild when the question itself changes. Redrawing on every update
    // would wipe a half-typed answer and drop selections under the pointer.
    var labels = (q.options || []).map(function (o) { return o.label; });
    var signature = (q.message || "") + "|" + labels.join("|");

    if (questionEl.dataset.signature !== signature) {
      questionEl.dataset.signature = signature;
      questionPicked = [];
      questionEl.querySelector("#webuiQTyped").value = "";
      questionEl.querySelector("#webuiQTitle").textContent = q.title || "Question";
      questionEl.querySelector("#webuiQMessage").textContent = q.message || "";

      var box = questionEl.querySelector("#webuiQOptions");
      box.textContent = "";

      (q.options || []).forEach(function (option) {
        var button = document.createElement("button");
        button.type = "button";
        button.className = "opt";
        button.textContent = option.label || "";

        if (option.description) {
          var desc = document.createElement("span");
          desc.className = "desc";
          desc.textContent = option.description;
          button.appendChild(desc);
        }

        button.addEventListener("click", function () {
          if (!q.multiSelect) {
            // A single-choice question is answered by the tap, exactly as it is
            // on the desktop - there is nothing left to decide afterwards.
            questionPicked = [option.label];
            post({ type: "answerQuestion", text: "", options: questionPicked.slice() });
            return;
          }

          var at = questionPicked.indexOf(option.label);
          if (at === -1) { questionPicked.push(option.label); } else { questionPicked.splice(at, 1); }
          button.classList.toggle("picked", at === -1);
        });

        box.appendChild(button);
      });

      box.hidden = labels.length === 0;
    }

    questionEl.hidden = false;
  }

  // ---------- Tools tray ----------
  // Theme, fullscreen and effort share one container: inline at desk width,
  // behind a single button on a phone where the row cannot hold them all.
  function buildToolsTray(app) {
    var actions = app.querySelector(".topbar .actions");
    if (!actions) return;

    toolsEl = document.createElement("div");
    toolsEl.className = "webui-tools";
    actions.insertBefore(toolsEl, actions.firstChild);

    var more = document.createElement("button");
    more.className = "webui-overflow";
    more.type = "button";
    more.title = "More";
    more.setAttribute("aria-label", "More controls");
    more.textContent = "\u22EF";
    more.addEventListener("click", function (e) {
      e.stopPropagation();
      toolsEl.classList.toggle("open");
    });
    actions.insertBefore(more, toolsEl);

    // Anywhere else closes it, including picking one of the tools inside.
    document.addEventListener("click", function () { toolsEl.classList.remove("open"); });
    toolsEl.addEventListener("click", function () { toolsEl.classList.remove("open"); });
  }

  // Tools go in the tray; anything else stays directly in the top row.
  function addTool(app, node) {
    if (toolsEl) { toolsEl.appendChild(node); return; }
    var actions = app.querySelector(".topbar .actions");
    if (actions) actions.insertBefore(node, actions.firstChild);
  }

  // ---------- Thinking effort ----------
  // A cycling button, like the desktop's, so a click means the same thing on
  // both. The level belongs to the chat, not the app.
  function buildEffortButton(app) {
    effortEl = document.createElement("button");
    effortEl.className = "webui-effort";
    effortEl.type = "button";
    effortEl.hidden = true;
    effortEl.addEventListener("click", function () {
      post({ type: "cycleEffort" });
      setStatus("Changing thinking effort\u2026", true);
    });

    addTool(app, effortEl);
  }

  function applyEffort(e) {
    if (!effortEl) return;
    // Nothing to show, and nothing a click could do, when no chat is open.
    effortEl.hidden = !e.canChange;
    effortEl.textContent = e.label || "Effort auto";
    effortEl.title = e.tooltip || "";
  }

  // ---------- Fullscreen ----------
  function buildFullscreenToggle(app) {
    // Not offered where it cannot work - iPhone Safari has no Fullscreen API,
    // and a button that does nothing is worse than no button.
    if (!document.documentElement.requestFullscreen) return;

    fullEl = document.createElement("button");
    fullEl.className = "webui-full";
    fullEl.type = "button";
    fullEl.addEventListener("click", function () {
      var promise = document.fullscreenElement
        ? document.exitFullscreen()
        : document.documentElement.requestFullscreen();

      // Rejected when the gesture is not trusted, or the browser simply refuses.
      if (promise && promise.catch) {
        promise.catch(function () { setStatus("Fullscreen was refused by the browser", false); });
      }
    });

    addTool(app, fullEl);

    // Driven by the event, not by the click, so leaving fullscreen with Escape
    // or a system gesture still updates the button.
    document.addEventListener("fullscreenchange", syncFullscreenLabel);
    syncFullscreenLabel();
  }

  function syncFullscreenLabel() {
    if (!fullEl) return;
    var on = !!document.fullscreenElement;
    fullEl.textContent = on ? "\u2715" : "\u26F6";
    fullEl.title = on ? "Leave fullscreen" : "Fullscreen";
    fullEl.setAttribute("aria-label", fullEl.title);
  }

  function iconFor(kind) {
    if (kind === "thread") return "\u25CB";
    if (kind === "device") return "\u25A3";
    if (kind === "project") return "\u25B8";
    return "\u2022";
  }

  function isOpen(node) {
    // Every branch starts closed and stays closed until this viewer opens it.
    // The desktop's expansion is its own: a tree that arrives fully unfolded is
    // a long scroll before you can see the shape of it, which a phone-width
    // drawer feels first.
    return !!expanded[node.key];
  }

  function renderNode(node, depth) {
    var frag = document.createDocumentFragment();
    var row = document.createElement("div");
    row.className = "webui-node" + (node.navigable ? " is-navigable" : "") +
                    (node.selected ? " is-selected" : "");
    row.style.paddingLeft = (8 + depth * 13) + "px";
    row.title = node.label;

    var kids = node.children || [];
    var open = kids.length > 0 && isOpen(node);

    var twisty = document.createElement("span");
    twisty.className = "twisty" + (kids.length ? (open ? " open" : "") : " leaf");
    twisty.textContent = "\u25B6";
    twisty.addEventListener("click", function (e) {
      e.stopPropagation();
      expanded[node.key] = !open;
      saveExpanded();
      render(lastNodes);
    });
    row.appendChild(twisty);

    var icon = document.createElement("span");
    icon.className = "icon";
    icon.textContent = iconFor(node.kind);
    row.appendChild(icon);

    var label = document.createElement("span");
    label.className = "label";
    label.textContent = node.label || "(untitled)";
    row.appendChild(label);

    if (node.busy) {
      var dot = document.createElement("span");
      dot.className = "busy";
      row.appendChild(dot);
    }

    row.addEventListener("contextmenu", function (e) {
      e.preventDefault();
      openNodeMenu(node, e.clientX, e.clientY);
    });

    // Long-press is the right-click of a touchscreen, and this is meant to be
    // usable from a phone.
    var pressTimer = null;
    row.addEventListener("touchstart", function (e) {
      var t = e.touches[0];
      pressTimer = setTimeout(function () {
        pressTimer = null;
        openNodeMenu(node, t.clientX, t.clientY);
      }, 500);
    }, { passive: true });
    ["touchend", "touchmove", "touchcancel"].forEach(function (ev) {
      row.addEventListener(ev, function () {
        if (pressTimer) { clearTimeout(pressTimer); pressTimer = null; }
      }, { passive: true });
    });

    row.addEventListener("click", function () {
      if (node.navigable) {
        post({ type: "selectNode", key: node.key });
        setStatus("Opening " + (node.label || "chat") + "\u2026", true);
        setDrawer(false);
      } else if (kids.length) {
        expanded[node.key] = !open;
        saveExpanded();
        render(lastNodes);
      }
    });

    frag.appendChild(row);
    if (open) {
      for (var i = 0; i < kids.length; i++) frag.appendChild(renderNode(kids[i], depth + 1));
    }
    return frag;
  }

  var lastNodes = [];
  function render(nodes) {
    if (!treeEl) return;
    lastNodes = nodes || [];
    treeEl.textContent = "";
    if (!lastNodes.length) {
      var none = document.createElement("div");
      none.className = "webui-empty";
      none.textContent = "No chats yet. Create one in the Automaton desktop window.";
      treeEl.appendChild(none);
      return;
    }
    for (var i = 0; i < lastNodes.length; i++) treeEl.appendChild(renderNode(lastNodes[i], 0));
  }

  function applyTree(nodes) {
    // Expansion belongs to this viewer alone: remembered in this browser, never
    // seeded from the desktop, and not undone by the next push from the master.
    pruneExpanded(nodes);
    render(nodes);
  }

  // A key kept for a chat that has since been deleted would sit in storage for
  // good. Drop anything the master no longer sends - but only when it sent a
  // tree at all, so an empty push cannot wipe what the viewer has open.
  function pruneExpanded(nodes) {
    if (!nodes || !nodes.length) return;

    var live = Object.create(null);
    (function walk(list) {
      for (var i = 0; i < list.length; i++) {
        live[list[i].key] = true;
        if (list[i].children) walk(list[i].children);
      }
    })(nodes);

    var changed = false;
    for (var k in expanded) {
      if (Object.prototype.hasOwnProperty.call(expanded, k) && !live[k]) {
        delete expanded[k];
        changed = true;
      }
    }
    if (changed) saveExpanded();
  }

  // ---------- Opening a stored conversation ----------
  // Search hits and calendar tasks name a chat by its persistence state id,
  // which is not a tree key. The master resolves it the way its own Calendar
  // and search dialog do, and the desktop window follows.
  function openConversation(stateId) {
    if (!stateId) return;
    if (!post({ type: "openConversation", key: stateId })) {
      setStatus("Not connected — could not open that chat", false);
      return;
    }
    setStatus("Opening chat…", true);
    setDrawer(false);
  }

  function el(tag, cls, text) {
    var e = document.createElement(tag);
    if (cls) e.className = cls;
    if (text !== undefined && text !== null) e.textContent = text;
    return e;
  }

  // "just now", "5m ago", "yesterday 09:00" - a past instant, in the words a
  // person would use for it.
  function formatWhen(iso) {
    if (!iso) return "";
    var when = new Date(iso);
    if (isNaN(when.getTime())) return "";

    var mins = Math.round((Date.now() - when.getTime()) / 60000);
    if (mins < 1) return "just now";
    if (mins < 60) return mins + "m ago";
    if (mins < 1440) return Math.round(mins / 60) + "h ago";

    var time = when.toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" });
    var yesterday = new Date(); yesterday.setDate(yesterday.getDate() - 1);
    if (when.toDateString() === yesterday.toDateString()) return "yesterday " + time;
    return when.toLocaleDateString() + " " + time;
  }

  // "in 5m", "in 3h", "tomorrow 09:00" - a future instant, likewise.
  function formatUntil(iso) {
    if (!iso) return "";
    var when = new Date(iso);
    if (isNaN(when.getTime())) return "";

    var mins = Math.round((when.getTime() - Date.now()) / 60000);
    if (mins <= 0) return "any moment";
    if (mins < 60) return "in " + mins + "m";
    if (mins < 1440) return "in " + Math.round(mins / 60) + "h";

    var time = when.toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" });
    var tomorrow = new Date(); tomorrow.setDate(tomorrow.getDate() + 1);
    if (when.toDateString() === tomorrow.toDateString()) return "tomorrow " + time;
    return when.toLocaleDateString() + " " + time;
  }

  function readSwitch(key, fallback) {
    try {
      var v = localStorage.getItem(key);
      if (v === "1") return true;
      if (v === "0") return false;
    } catch (e) {}
    return fallback;
  }

  function saveSwitch(key, on) {
    try { localStorage.setItem(key, on ? "1" : "0"); } catch (e) {}
  }

  // ---------- Search ----------
  // The desktop's Ctrl+Shift+F, from a browser: every transcript on the
  // machine, with the same switches - messages as sent, compaction summaries,
  // and hits found by meaning - and the same grouping under the chat each hit
  // came from.
  var searchEl = null;
  var searchInputEl = null;
  var searchResultsEl = null;
  var searchNoteEl = null;
  var searchTimer = null;
  var searchSeq = 0;
  var searchHits = [];
  var searchCursor = -1;
  var searchSemanticEl = null;
  var searchSwitches = {
    raw: readSwitch("automaton.search.raw", true),
    compressed: readSwitch("automaton.search.compressed", true),
    semantic: readSwitch("automaton.search.semantic", true),
    sort: "relevance",
    descending: true
  };
  try { searchSwitches.sort = localStorage.getItem("automaton.search.sort") || "relevance"; } catch (e) {}
  searchSwitches.descending = readSwitch("automaton.search.desc", true);

  /// The magnifier and its panel.
  ///
  /// Type-ahead rather than a search button: watching the list narrow as you
  /// type is how somebody finds a chat they can only half remember.
  /// Ctrl+Shift+F opens it too, because that is what the desktop trained
  /// everybody to press.
  function buildSearch(app) {
    var actions = app.querySelector(".actions");
    if (!actions) return;

    var btn = document.createElement("button");
    btn.type = "button";
    btn.className = "btn ghost webui-search-btn";
    btn.title = "Search all chats (Ctrl+Shift+F)";
    btn.setAttribute("aria-label", "Search all chats");
    btn.textContent = "🔍";

    searchEl = el("div", "webui-search");
    searchEl.hidden = true;

    searchInputEl = el("input");
    searchInputEl.type = "search";
    searchInputEl.placeholder = "Search every chat on this machine…";
    searchInputEl.setAttribute("aria-label", "Search all chats");
    searchEl.appendChild(searchInputEl);

    // The switches the desktop dialog has, remembered per browser.
    var switches = el("div", "switches");
    function toggle(label, key, storeKey) {
      var wrap = el("label");
      var box = el("input");
      box.type = "checkbox";
      box.checked = searchSwitches[key];
      box.addEventListener("change", function () {
        searchSwitches[key] = box.checked;
        saveSwitch(storeKey, box.checked);
        runSearch();
      });
      wrap.appendChild(box);
      wrap.appendChild(document.createTextNode(label));
      switches.appendChild(wrap);
      return wrap;
    }
    toggle("Messages", "raw", "automaton.search.raw");
    toggle("Summaries", "compressed", "automaton.search.compressed");
    searchSemanticEl = toggle("By meaning", "semantic", "automaton.search.semantic");
    searchSemanticEl.title = "Hits found by meaning as well as by the words typed";

    var sortWrap = el("span", "sortwrap");
    sortWrap.appendChild(document.createTextNode("Sort"));
    var sort = el("select");
    [["relevance", "Relevance"], ["date", "Date"], ["importance", "Importance"], ["matches", "Matches"], ["title", "Title"]].forEach(function (o) {
      var opt = el("option", null, o[1]); opt.value = o[0]; sort.appendChild(opt);
    });
    sort.value = searchSwitches.sort;
    if (sort.value !== searchSwitches.sort) { sort.value = "relevance"; searchSwitches.sort = "relevance"; }
    sort.addEventListener("change", function () {
      searchSwitches.sort = sort.value;
      try { localStorage.setItem("automaton.search.sort", sort.value); } catch (e) {}
      renderSearch(searchHits);
    });
    sortWrap.appendChild(sort);
    var dir = el("button", "dir");
    dir.type = "button";
    function syncDir() {
      dir.textContent = searchSwitches.descending ? "↓" : "↑";
      dir.title = searchSwitches.descending ? "Descending" : "Ascending";
    }
    dir.addEventListener("click", function () {
      searchSwitches.descending = !searchSwitches.descending;
      saveSwitch("automaton.search.desc", searchSwitches.descending);
      syncDir();
      renderSearch(searchHits);
    });
    syncDir();
    sortWrap.appendChild(dir);
    switches.appendChild(sortWrap);
    searchEl.appendChild(switches);

    searchNoteEl = el("div", "note");
    searchEl.appendChild(searchNoteEl);

    searchResultsEl = el("div", "results");
    searchEl.appendChild(searchResultsEl);

    btn.addEventListener("click", function (e) {
      e.stopPropagation();
      toggleSearch(searchEl.hidden);
    });

    searchInputEl.addEventListener("input", function () {
      // Debounced rather than fired per keystroke: somebody typing a word sends
      // five queries for a result they will never look at, and only the last
      // one matters.
      if (searchTimer) clearTimeout(searchTimer);
      searchTimer = setTimeout(runSearch, 180);
    });

    searchInputEl.addEventListener("keydown", function (e) {
      if (e.key === "Escape") { toggleSearch(false); return; }
      if (e.key === "ArrowDown") { e.preventDefault(); moveSearchCursor(1); return; }
      if (e.key === "ArrowUp") { e.preventDefault(); moveSearchCursor(-1); return; }
      if (e.key === "Enter") {
        e.preventDefault();
        var pick = searchHits[searchCursor >= 0 ? searchCursor : 0];
        if (pick) goToSearchHit(pick);
      }
    });

    document.addEventListener("click", function (e) {
      if (searchEl.hidden) return;
      if (searchEl.contains(e.target) || btn.contains(e.target)) return;
      toggleSearch(false);
    });

    document.addEventListener("keydown", function (e) {
      if (!e.ctrlKey || !e.shiftKey) return;
      if (e.key !== "F" && e.key !== "f") return;

      e.preventDefault();
      toggleSearch(true);
    });

    actions.insertBefore(btn, actions.firstChild);
    (app.querySelector(".topbar") || app).appendChild(searchEl);
  }

  function toggleSearch(open) {
    if (!searchEl) return;

    searchEl.hidden = !open;
    if (!open) return;

    if (calendarEl) calendarEl.hidden = true;

    // Opened with whatever was there last, selected - so a second look at the
    // same thing is one keystroke, and a different search is just typing.
    searchInputEl.focus();
    searchInputEl.select();

    if (searchInputEl.value.trim().length >= 2) runSearch();
    else showSearchNote("Type at least two letters.");
  }

  function showSearchNote(text) {
    searchNoteEl.textContent = text || "";
    searchNoteEl.hidden = !text;
  }

  function runSearch() {
    var query = searchInputEl.value.trim();

    if (query.length < 2) {
      searchHits = [];
      searchCursor = -1;
      searchResultsEl.textContent = "";
      showSearchNote("Type at least two letters.");
      return;
    }

    // Answers can arrive out of order, and a slow query for "or" landing after
    // a fast one for "order" would show the wrong list under the right text.
    var seq = ++searchSeq;
    showSearchNote("Searching…");

    var url = basePath() + "/webui/search?q=" + encodeURIComponent(query)
      + "&raw=" + (searchSwitches.raw ? 1 : 0)
      + "&compressed=" + (searchSwitches.compressed ? 1 : 0)
      + "&semantic=" + (searchSwitches.semantic ? 1 : 0);

    fetch(url, { credentials: "same-origin" })
      .then(function (r) { return r.ok ? r.json() : null; })
      .then(function (payload) {
        if (seq !== searchSeq) return;
        if (!payload) { showSearchNote("Search is not answering."); return; }
        if (payload.available === false) { showSearchNote("Search is not available on this master."); return; }
        if (searchSemanticEl) {
          searchSemanticEl.classList.toggle("off", !payload.semanticAvailable);
          searchSemanticEl.title = payload.semanticAvailable
            ? "Hits found by meaning as well as by the words typed"
            : "No embedding server is configured, so search is by keyword only";
        }
        renderSearch(payload.chats || []);
      })
      .catch(function () {
        if (seq !== searchSeq) return;
        showSearchNote("Search is not answering.");
      });
  }

  function sortedSearchHits(chats) {
    var mode = searchSwitches.sort;
    var desc = searchSwitches.descending;
    var list = chats.slice();
    if (mode === "relevance") return desc ? list : list.reverse();

    function num(v) { return typeof v === "number" ? v : -1; }
    function time(v) { var t = v ? new Date(v).getTime() : NaN; return isNaN(t) ? 0 : t; }
    list.sort(function (a, b) {
      var r = 0;
      if (mode === "date") r = time(a.lastActive) - time(b.lastActive);
      else if (mode === "importance") r = num(a.importance) - num(b.importance);
      else if (mode === "matches") r = (a.matches || 0) - (b.matches || 0);
      else if (mode === "title") r = (a.title || "").localeCompare(b.title || "");
      return desc ? -r : r;
    });
    return list;
  }

  function renderSearch(chats) {
    searchHits = sortedSearchHits(chats || []);
    searchCursor = searchHits.length ? 0 : -1;
    searchResultsEl.textContent = "";

    if (!searchHits.length) {
      showSearchNote("Nothing in any chat says that.");
      return;
    }

    showSearchNote(searchHits.length === 1 ? "1 chat" : searchHits.length + " chats");

    searchHits.forEach(function (chat, index) {
      var row = el("button", "hit" + (index === searchCursor ? " on" : ""));
      row.type = "button";

      var name = el("div", "name");
      name.appendChild(el("span", null, chat.title || "Untitled chat"));
      if (chat.project) name.appendChild(el("span", "proj", chat.project));
      name.appendChild(el("span", "count", chat.matches === 1 ? "1 match" : chat.matches + " matches"));
      if (chat.lastActive) name.appendChild(el("span", "when", formatWhen(chat.lastActive)));
      row.appendChild(name);

      (chat.snippets || []).forEach(function (snippet) {
        row.appendChild(buildSnippet(snippet));
      });

      row.addEventListener("click", function () { goToSearchHit(chat); });
      searchResultsEl.appendChild(row);
    });
  }

  /// One quoted line.
  ///
  /// Assembled from the parts the server sent rather than from markup it built.
  /// The text is whatever somebody typed into a chat, and the one thing never
  /// to do with that is hand it to innerHTML.
  function buildSnippet(snippet) {
    var line = el("div", "line");

    line.appendChild(el("span", "who", snippet.role === "user" ? "You" : "AI"));
    if (snippet.kind === "semantic") line.appendChild(el("span", "tag", "meaning"));
    if (snippet.origin === "compressed") line.appendChild(el("span", "tag", "summary"));

    (snippet.parts || []).forEach(function (part) {
      if (part.m) {
        line.appendChild(el("mark", null, part.t));
        return;
      }

      line.appendChild(document.createTextNode(part.t));
    });

    return line;
  }

  function moveSearchCursor(step) {
    if (!searchHits.length) return;

    searchCursor = (searchCursor + step + searchHits.length) % searchHits.length;

    var rows = searchResultsEl.querySelectorAll(".hit");
    for (var i = 0; i < rows.length; i++) {
      rows[i].classList.toggle("on", i === searchCursor);
    }

    if (rows[searchCursor]) rows[searchCursor].scrollIntoView({ block: "nearest" });
  }

  function goToSearchHit(chat) {
    if (!chat) return;
    if (!chat.id) {
      showSearchNote("That chat has no stored transcript to open.");
      return;
    }

    toggleSearch(false);
    openConversation(chat.id);
  }

  // ---------- Scheduled tasks ----------
  var calendarBtn = null;
  var calendarCountEl = null;
  var calendarEl = null;
  var lastSchedules = [];   // what /webui/calendar last said
  var calendarAvailable = true;

  /// The calendar button and its panel.
  ///
  /// The panel shows what the master's scheduler knows - the next run, what
  /// happened last time, whether one is running now - and the things a person
  /// does to a schedule without rewriting it. The full view, with the month
  /// grid and the editor, is a dialog opened from here.
  function buildCalendar(app) {
    var actions = app.querySelector(".actions");
    if (!actions) return;

    calendarBtn = el("button", "btn ghost webui-calendar-btn");
    calendarBtn.type = "button";
    calendarBtn.title = "Scheduled tasks";
    calendarBtn.setAttribute("aria-label", "Scheduled tasks");
    calendarBtn.textContent = "📅";

    calendarCountEl = el("span", "count");
    calendarCountEl.hidden = true;
    calendarBtn.appendChild(calendarCountEl);

    calendarEl = el("div", "webui-calendar");
    calendarEl.hidden = true;

    calendarBtn.addEventListener("click", function () {
      calendarEl.hidden = !calendarEl.hidden;
      if (!calendarEl.hidden) {
        if (searchEl) searchEl.hidden = true;
        renderCalendar();
        refreshCalendar();
      }
    });

    document.addEventListener("click", function (e) {
      if (calendarEl.hidden) return;
      if (calendarEl.contains(e.target) || calendarBtn.contains(e.target)) return;
      if (promptEl && !promptEl.hidden && promptEl.contains(e.target)) return;
      calendarEl.hidden = true;
    });

    actions.insertBefore(calendarBtn, actions.firstChild);
    (app.querySelector(".topbar") || app).appendChild(calendarEl);

    refreshCalendar();

    // A schedule moves on its own - a run finishes, a failure pauses it - with
    // nothing pushing that to the browser, so the count is re-read on a timer.
    // Faster while the panel is open and being looked at.
    setInterval(function () {
      if (calendarEl && !calendarEl.hidden) refreshCalendar();
    }, 10000);
    setInterval(refreshCalendar, 60000);
  }

  function refreshCalendar() {
    fetch(basePath() + "/webui/calendar", { credentials: "same-origin" })
      .then(function (r) { return r.ok ? r.json() : null; })
      .then(function (payload) {
        if (!payload) return;

        calendarAvailable = payload.available !== false;
        if (!calendarAvailable) {
          if (calendarBtn) calendarBtn.hidden = true;
          return;
        }

        lastSchedules = payload.items || [];
        if (calendarBtn) calendarBtn.hidden = false;
        applyCalendarCount(payload.active || 0);
        if (calendarEl && !calendarEl.hidden) renderCalendar();
      })
      .catch(function () { /* Offline or signed out; the next tick tries again. */ });
  }

  function applyCalendarCount(active) {
    if (!calendarCountEl) return;
    calendarCountEl.textContent = active > 99 ? "99+" : String(active);
    calendarCountEl.hidden = active === 0;
  }

  /// The state in the words somebody would use, and the class that colours it.
  function describeScheduleState(item) {
    if (item.running) return { text: "Running now", cls: "running" };
    switch (item.status) {
      case "Pending": return { text: item.nextRunAt ? "Next " + formatUntil(item.nextRunAt) : "Scheduled", cls: "pending" };
      case "Paused": return { text: "Paused", cls: "paused" };
      case "Completed": return { text: "Finished", cls: "completed" };
      case "Cancelled": return { text: "Cancelled", cls: "cancelled" };
      default: return { text: item.status || "", cls: "" };
    }
  }

  function renderCalendar() {
    if (!calendarEl) return;
    calendarEl.textContent = "";

    calendarEl.appendChild(el("h4", null, "Scheduled tasks"));

    // The full view - month, details, history, editor - is a dialog rather
    // than more panel. The panel is for a glance; the dialog is for working.
    var openFull = el("div", "actions-row");
    openFull.style.margin = "0 6px 8px";
    var fullBtn = el("button", null, "Open calendar");
    fullBtn.type = "button";
    fullBtn.addEventListener("click", function () {
      calendarEl.hidden = true;
      openCalendarDialog(null);
    });
    openFull.appendChild(fullBtn);
    var newBtn = el("button", null, "New task");
    newBtn.type = "button";
    newBtn.addEventListener("click", function () {
      calendarEl.hidden = true;
      openCalendarDialog(null, { newTask: true });
    });
    openFull.appendChild(newBtn);
    calendarEl.appendChild(openFull);

    // Finished and cancelled schedules belong in the dialog's history, not in
    // a glance.
    var live = lastSchedules.filter(function (item) {
      return item.status === "Pending" || item.status === "Paused" || item.running;
    });

    if (!live.length) {
      calendarEl.appendChild(el("div", "empty",
        "Nothing is scheduled. Ask the assistant in a chat to check something later or on a schedule, or create a task here."));
      return;
    }

    live.forEach(function (item) {
      var row = el("div", "item");

      var title = el("div", "title");
      var name = el("span", "name", item.title || "Scheduled task");
      name.title = item.instructions || "";
      name.addEventListener("click", function () {
        calendarEl.hidden = true;
        openCalendarDialog(item.id);
      });
      title.appendChild(name);

      var state = describeScheduleState(item);
      title.appendChild(el("span", "state " + state.cls, state.text));
      row.appendChild(title);

      var meta = el("div", "meta");
      meta.appendChild(document.createTextNode(item.schedule || ""));
      meta.appendChild(document.createTextNode(" · in "));
      var chat = el("span", "chat", item.conversationTitle || "an unnamed chat");
      chat.title = "Open this chat";
      chat.addEventListener("click", function () {
        calendarEl.hidden = true;
        openConversation(item.conversationId);
      });
      meta.appendChild(chat);
      if (item.runCount) {
        meta.appendChild(document.createTextNode(" · " + item.runCount + (item.runCount === 1 ? " run" : " runs")));
      }
      row.appendChild(meta);

      // What happened last time, because "is it working" is the question a
      // schedule gets asked, and the answer is not on the next-run time.
      if (item.lastOutcome) {
        var failed = item.lastOutcome === "Failed" || item.lastOutcome === "Needs input";
        var last = el("div", "last" + (failed ? " failed" : ""));
        last.appendChild(document.createTextNode(
          "Last run " + (item.lastRunAt ? formatWhen(item.lastRunAt) : "") + ": " + item.lastOutcome.toLowerCase()));
        if (item.lastSummary) {
          var snippet = el("span", "snippet", item.lastSummary);
          snippet.title = item.lastSummary;
          last.appendChild(snippet);
        }
        row.appendChild(last);
      }

      row.appendChild(buildScheduleActions(item, row));
      calendarEl.appendChild(row);
    });

    calendarEl.appendChild(el("div", "note",
      "A task runs in the chat it was made in, with the same tools that chat has. Open the calendar to change what it does or when."));
  }

  /// Pause, resume, run now, skip and delete - the things a person does to a
  /// schedule without wanting to rewrite it.
  function buildScheduleActions(item, row) {
    var actions = el("div", "actions-row");

    function button(label, action, cls, confirm) {
      var b = el("button", cls || null, label);
      b.type = "button";
      b.addEventListener("click", function () {
        var go = function () {
          b.disabled = true;
          postCalendar(item.id, action).then(function (payload) {
            if (payload && payload.error) showScheduleProblem(row, payload.error);
          });
        };
        if (confirm) askConfirm(confirm.title, confirm.body, confirm.ok, go);
        else go();
      });
      actions.appendChild(b);
    }

    if (item.running) {
      button("Stop run", "stop_run");
    } else if (item.status === "Pending") {
      button("Run now", "run_now");
      button("Pause", "pause");
      if (item.schedule && item.schedule.indexOf("Once") !== 0) button("Skip next", "skip_next");
    } else if (item.status === "Paused") {
      button("Resume", "resume");
    }

    button("Cancel", "cancel", null, {
      title: "Cancel schedule",
      body: "“" + (item.title || "This task") + "” will not run again. Its history stays.",
      ok: "Cancel schedule"
    });

    button("Delete", "delete", "danger", {
      title: "Delete schedule",
      body: "“" + (item.title || "This task") + "” and its run history will be removed.",
      ok: "Delete"
    });

    return actions;
  }

  function showScheduleProblem(row, text) {
    var existing = row.querySelector(".problem");
    if (existing) existing.remove();
    row.appendChild(el("div", "problem", text));
  }

  /// Posts one action against a schedule and re-reads the list.
  ///
  /// Re-read rather than patched: the scheduler may have moved the task in the
  /// meantime, and its answer is the one worth showing.
  function postCalendar(id, action) {
    return fetch(
      basePath() + "/webui/calendar?id=" + encodeURIComponent(id) + "&action=" + encodeURIComponent(action),
      { method: "POST", credentials: "same-origin" })
      .then(function (response) {
        var payload = response && response.ok ? response.json() : null;
        return Promise.resolve(payload).then(function (body) {
          refreshCalendar();
          return body;
        });
      })
      .catch(function () { refreshCalendar(); return null; });
  }

  // ---------- The calendar dialog ----------
  //
  // The desktop's Calendar view, served from /webui/calendar: a filterable
  // list or a month grid on the left, the selected task's details and run
  // history on the right, and an editor over the top.

  var cal = null;   // dialog state, null until first opened

  function openCalendarDialog(selectId, opts) {
    ensureCalendarDialog();
    cal.veil.hidden = false;
    cal.statusFilter = cal.statusFilter || "Active";
    cal.selectedId = selectId || cal.selectedId || null;
    if (!cal.selectedDate) cal.selectedDate = startOfDay(new Date());
    if (cal.timer) clearInterval(cal.timer);
    cal.timer = setInterval(function () { if (!cal.veil.hidden) calRefresh(true); }, 5000);
    calRefresh(false).then(function () {
      if (opts && opts.newTask) calOpenEditor(null);
    });
  }

  function closeCalendarDialog() {
    if (!cal) return;
    cal.veil.hidden = true;
    if (cal.timer) { clearInterval(cal.timer); cal.timer = null; }
    refreshCalendar();
  }

  function startOfDay(d) { var x = new Date(d.getTime()); x.setHours(0, 0, 0, 0); return x; }
  function isoDate(d) {
    var m = d.getMonth() + 1, day = d.getDate();
    return d.getFullYear() + "-" + (m < 10 ? "0" : "") + m + "-" + (day < 10 ? "0" : "") + day;
  }
  function sameDay(a, b) { return a.getFullYear() === b.getFullYear() && a.getMonth() === b.getMonth() && a.getDate() === b.getDate(); }

  function ensureCalendarDialog() {
    if (cal) return;
    cal = { items: [], meta: null, month: {}, runs: [], monthMode: false, search: "", chatFilter: "" };

    var veil = el("div", "webui-veil webui-calveil");
    veil.hidden = true;
    veil.addEventListener("click", function (e) { if (e.target === veil) closeCalendarDialog(); });
    document.addEventListener("keydown", function (e) {
      if (e.key !== "Escape" || veil.hidden) return;
      if (!cal.editorVeil.hidden) { cal.editorVeil.hidden = true; return; }
      if (!cal.nextVeil.hidden) { cal.nextVeil.hidden = true; return; }
      closeCalendarDialog();
    });

    var dlg = el("div", "webui-caldlg");
    dlg.setAttribute("role", "dialog");
    dlg.setAttribute("aria-modal", "true");
    veil.appendChild(dlg);

    // Header
    var head = el("div", "cal-head");
    var titles = el("div");
    titles.appendChild(el("h2", null, "Calendar"));
    titles.appendChild(el("div", "sub", "Scheduled work, connected to your chats."));
    head.appendChild(titles);
    head.appendChild(el("div", "grow"));
    var newTask = el("button", "primary", "New task");
    newTask.addEventListener("click", function () { calOpenEditor(null); });
    head.appendChild(newTask);
    var close = el("button", null, "Close");
    close.addEventListener("click", closeCalendarDialog);
    head.appendChild(close);
    dlg.appendChild(head);

    // Toolbar
    var tools = el("div", "cal-tools");
    var search = el("input");
    search.type = "search";
    search.placeholder = "Search tasks, instructions or chats";
    search.addEventListener("input", function () { cal.search = search.value; calRender(); });
    tools.appendChild(search);

    var status = el("select");
    ["Active", "All", "Needs attention", "Paused", "Finished", "Cancelled"].forEach(function (s) {
      var o = el("option", null, s); o.value = s; status.appendChild(o);
    });
    status.value = "Active";
    status.addEventListener("change", function () { cal.statusFilter = status.value; calRender(); });
    tools.appendChild(status);

    var chat = el("select");
    chat.addEventListener("change", function () { cal.chatFilter = chat.value; calRender(); });
    tools.appendChild(chat);

    var clear = el("button", null, "Clear filters");
    clear.addEventListener("click", function () {
      search.value = ""; cal.search = "";
      status.value = "Active"; cal.statusFilter = "Active";
      chat.value = ""; cal.chatFilter = "";
      calRender();
    });
    tools.appendChild(clear);

    var monthToggle = el("button", null, "Month view");
    monthToggle.addEventListener("click", function () {
      cal.monthMode = !cal.monthMode;
      monthToggle.className = cal.monthMode ? "on" : "";
      cal.monthEl.hidden = !cal.monthMode;
      if (cal.monthMode) calLoadMonth();
      calRender();
    });
    tools.appendChild(monthToggle);

    var refresh = el("button", null, "Refresh");
    refresh.addEventListener("click", function () { calRefresh(false); });
    tools.appendChild(refresh);

    var summary = el("div", "summary");
    tools.appendChild(summary);
    dlg.appendChild(tools);

    var error = el("div", "cal-error");
    error.hidden = true;
    dlg.appendChild(error);

    // Body
    var body = el("div", "cal-body");
    var left = el("div", "cal-left");
    var monthEl = el("div", "cal-month");
    monthEl.hidden = true;
    left.appendChild(monthEl);
    var list = el("div", "cal-list");
    left.appendChild(list);
    body.appendChild(left);
    var right = el("div", "cal-right");
    right.hidden = true;
    body.appendChild(right);
    dlg.appendChild(body);

    // Editor overlay
    var editorVeil = el("div", "cal-overlay");
    editorVeil.hidden = true;
    editorVeil.addEventListener("click", function (e) { if (e.target === editorVeil) editorVeil.hidden = true; });
    dlg.appendChild(editorVeil);

    // Move-next overlay
    var nextVeil = el("div", "cal-overlay");
    nextVeil.hidden = true;
    nextVeil.addEventListener("click", function (e) { if (e.target === nextVeil) nextVeil.hidden = true; });
    dlg.appendChild(nextVeil);

    document.body.appendChild(veil);

    cal.veil = veil; cal.dlg = dlg; cal.searchEl = search; cal.statusEl = status; cal.chatEl = chat;
    cal.summaryEl = summary; cal.errorEl = error; cal.monthEl = monthEl; cal.listEl = list; cal.rightEl = right;
    cal.editorVeil = editorVeil; cal.nextVeil = nextVeil; cal.monthToggle = monthToggle;
  }

  function calGet(query) {
    return fetch(basePath() + "/webui/calendar" + (query || ""), { credentials: "same-origin" })
      .then(function (r) { return r.ok ? r.json() : null; })
      .catch(function () { return null; });
  }

  function calPost(query, body) {
    return fetch(basePath() + "/webui/calendar" + query, {
      method: "POST",
      credentials: "same-origin",
      headers: body ? { "Content-Type": "application/json" } : undefined,
      body: body ? JSON.stringify(body) : undefined
    })
      .then(function (r) { return r.ok ? r.json() : { ok: false, error: "The master did not accept that (" + r.status + ")." }; })
      .catch(function () { return { ok: false, error: "The master could not be reached." }; });
  }

  /// Re-reads everything the dialog shows. Quiet refreshes come from the
  /// timer and must not disturb what is being looked at.
  function calRefresh(quiet) {
    var wanted = [calGet("")];
    if (!cal.meta || !quiet) wanted.push(calGet("?action=meta"));
    return Promise.all(wanted).then(function (results) {
      var listPayload = results[0];
      if (results[1]) cal.meta = results[1];
      if (!listPayload) {
        if (!quiet) calError("The calendar could not be loaded.");
        return;
      }
      cal.items = listPayload.items || [];
      cal.schedulerRunning = !!listPayload.schedulerRunning;
      lastSchedules = cal.items;
      applyCalendarCount(listPayload.active || 0);
      calFillChats();
      if (cal.monthMode) calLoadMonth();
      calRender();
      if (cal.selectedId) calLoadRuns(cal.selectedId);
    });
  }

  function calError(text) {
    cal.errorEl.textContent = text || "";
    cal.errorEl.hidden = !text;
  }

  function calFillChats() {
    var select = cal.chatEl;
    var current = select.value;
    select.textContent = "";
    var all = el("option", null, "All chats"); all.value = ""; select.appendChild(all);
    ((cal.meta && cal.meta.chats) || []).forEach(function (c) {
      var o = el("option", null, c.title || "Chat"); o.value = c.id; select.appendChild(o);
    });
    select.value = current;
    if (select.value !== current) { select.value = ""; cal.chatFilter = ""; }
  }

  function calSelected() {
    for (var i = 0; i < cal.items.length; i++) if (cal.items[i].id === cal.selectedId) return cal.items[i];
    return null;
  }

  /// The row's group label, in the desktop's words.
  function calGroup(item) {
    if (item.running) return "Running";
    if (item.lastRunError) return "Needs attention";
    if (item.status !== "Pending") return calState(item);
    if (item.nextRunAt) {
      var next = new Date(item.nextRunAt);
      if (!isNaN(next.getTime()) && startOfDay(next) <= startOfDay(new Date())) return "Today";
    }
    return "Later";
  }

  function calState(item) {
    if (item.running) return "Running";
    return item.status === "Pending" ? "Active" : item.status;
  }

  function calNextText(item) {
    if (!item.nextRunAt) return "No upcoming run";
    var d = new Date(item.nextRunAt);
    if (isNaN(d.getTime())) return "No upcoming run";
    return "Next: " + d.toLocaleDateString([], { weekday: "short", day: "2-digit", month: "short" }) + ", "
      + d.toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" });
  }

  function calLastResult(item) {
    if (item.lastRunError) return item.lastRunError;
    if (!item.lastRunAt) return "Has not run yet";
    var d = new Date(item.lastRunAt);
    return "Last run " + (item.lastOutcome ? item.lastOutcome.toLowerCase() : "succeeded") + " · "
      + d.toLocaleDateString([], { day: "2-digit", month: "short" }) + " " + d.toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" });
  }

  function calMatchesStatus(item) {
    switch (cal.statusFilter) {
      case "All": return true;
      case "Needs attention": return !!item.lastRunError;
      case "Paused": return item.status === "Paused";
      case "Finished": return item.status === "Completed";
      case "Cancelled": return item.status === "Cancelled";
      default: return item.status === "Pending";
    }
  }

  function calSortRank(item) {
    if (item.running) return 0;
    if (item.lastRunError) return 1;
    if (item.status === "Pending") return 2;
    if (item.status === "Paused") return 3;
    return 4;
  }

  function calFiltered() {
    var q = (cal.search || "").trim().toLowerCase();
    var day = cal.monthMode ? isoDate(cal.selectedDate) : null;
    var onDay = day && cal.month[day] ? cal.month[day] : null;

    return cal.items.filter(function (item) {
      if (!calMatchesStatus(item)) return false;
      if (cal.chatFilter && item.conversationId !== cal.chatFilter) return false;
      if (q && ((item.title || "") + " " + (item.instructions || "") + " " + (item.conversationTitle || "")).toLowerCase().indexOf(q) < 0) return false;
      if (day && !(onDay && onDay.indexOf(item.id) >= 0)) return false;
      return true;
    }).sort(function (a, b) {
      var r = calSortRank(a) - calSortRank(b);
      if (r) return r;
      var an = a.nextRunAt ? new Date(a.nextRunAt).getTime() : Infinity;
      var bn = b.nextRunAt ? new Date(b.nextRunAt).getTime() : Infinity;
      return an - bn;
    });
  }

  function calRender() {
    var items = calFiltered();
    var list = cal.listEl;
    list.textContent = "";

    var active = cal.items.filter(function (i) { return i.status === "Pending"; }).length;
    var paused = cal.items.filter(function (i) { return i.status === "Paused"; }).length;
    cal.summaryEl.textContent = (cal.schedulerRunning ? "Scheduler running" : "Scheduler not running · scheduled work will not run")
      + " · " + active + " active · " + paused + " paused · " + items.length + " shown";

    if (!items.length) {
      var empty = el("div", "empty");
      empty.appendChild(el("h3", null, cal.items.length ? "Nothing matches" : "No schedules yet"));
      empty.appendChild(el("div", null, cal.items.length
        ? "Try another filter, or another day."
        : "Ask in a chat: “Check this every morning and tell me when something changes.” You can also create a task here."));
      if (!cal.items.length) {
        var create = el("button", null, "Create a task");
        create.style.marginTop = "12px";
        create.addEventListener("click", function () { calOpenEditor(null); });
        empty.appendChild(create);
      }
      list.appendChild(empty);
    }

    items.forEach(function (item) {
      var row = el("div", "cal-row" + (item.id === cal.selectedId ? " selected" : ""));
      var top = el("div", "top");
      top.appendChild(el("span", "group", calGroup(item)));
      top.appendChild(el("span", "state", calState(item)));
      row.appendChild(top);
      row.appendChild(el("div", "title", item.title || "Scheduled task"));
      row.appendChild(el("div", "muted", item.conversationTitle || "No chat"));
      row.appendChild(el("div", "muted", item.schedule || ""));
      row.appendChild(el("div", "next", calNextText(item)));
      row.appendChild(el("div", "muted" + (item.lastRunError ? " err" : ""), calLastResult(item)));
      if (item.running) row.appendChild(el("div", "busy"));
      row.addEventListener("click", function () {
        cal.selectedId = item.id;
        calRender();
        calLoadRuns(item.id);
      });
      list.appendChild(row);
    });

    if (cal.monthMode) calRenderMonth();
    calRenderDetails();
  }

  function calLoadMonth() {
    var first = new Date(cal.selectedDate.getFullYear(), cal.selectedDate.getMonth(), 1);
    var start = new Date(first.getTime());
    start.setDate(first.getDate() - ((first.getDay() + 6) % 7));
    var end = new Date(start.getTime()); end.setDate(start.getDate() + 41);
    return calGet("?action=month&from=" + isoDate(start) + "&to=" + isoDate(end)).then(function (payload) {
      cal.month = {};
      ((payload && payload.days) || []).forEach(function (d) { cal.month[d.date] = d.taskIds || []; });
      calRenderMonth();
      calRender();
    });
  }

  function calRenderMonth() {
    var host = cal.monthEl;
    host.textContent = "";
    var nav = el("div", "nav");
    var prev = el("button", null, "‹");
    prev.addEventListener("click", function () { calShiftMonth(-1); });
    nav.appendChild(prev);
    nav.appendChild(el("div", "title", cal.selectedDate.toLocaleDateString([], { month: "long", year: "numeric" })));
    var today = el("button", null, "Today");
    today.addEventListener("click", function () { cal.selectedDate = startOfDay(new Date()); calLoadMonth(); });
    nav.appendChild(today);
    var next = el("button", null, "›");
    next.addEventListener("click", function () { calShiftMonth(1); });
    nav.appendChild(next);
    host.appendChild(nav);

    var grid = el("div", "cal-grid");
    ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"].forEach(function (d) { grid.appendChild(el("div", "dow", d)); });

    var first = new Date(cal.selectedDate.getFullYear(), cal.selectedDate.getMonth(), 1);
    var start = new Date(first.getTime());
    start.setDate(first.getDate() - ((first.getDay() + 6) % 7));
    var now = new Date();
    for (var i = 0; i < 42; i++) {
      (function () {
        var day = new Date(start.getTime()); day.setDate(start.getDate() + i);
        var key = isoDate(day);
        var count = cal.month[key] ? cal.month[key].length : 0;
        var cell = el("button", "day"
          + (day.getMonth() !== cal.selectedDate.getMonth() ? " out" : "")
          + (sameDay(day, now) ? " today" : "")
          + (sameDay(day, cal.selectedDate) ? " selected" : ""));
        cell.type = "button";
        cell.title = day.toLocaleDateString();
        cell.appendChild(el("span", "n", String(day.getDate())));
        if (count) cell.appendChild(el("span", "c", count + " scheduled"));
        cell.addEventListener("click", function () {
          var changedMonth = day.getMonth() !== cal.selectedDate.getMonth();
          cal.selectedDate = startOfDay(day);
          if (changedMonth) calLoadMonth(); else calRender();
        });
        grid.appendChild(cell);
      })();
    }
    host.appendChild(grid);
  }

  function calShiftMonth(delta) {
    var d = new Date(cal.selectedDate.getFullYear(), cal.selectedDate.getMonth() + delta, 1);
    cal.selectedDate = startOfDay(d);
    calLoadMonth();
  }

  function calLoadRuns(id) {
    return calGet("?id=" + encodeURIComponent(id) + "&action=history").then(function (payload) {
      if (!payload || payload.taskId !== cal.selectedId) return;
      cal.runs = payload.runs || [];
      calRenderDetails();
    });
  }

  /// One action on the selected task, then a re-read. The endpoint's answer is
  /// shown rather than assumed: "already running" and "resume it first" are
  /// things only the master knows.
  function calAct(item, action, body) {
    calError(null);
    return calPost("?id=" + encodeURIComponent(item.id) + "&action=" + encodeURIComponent(action), body)
      .then(function (payload) {
        if (payload && payload.error) calError(payload.error);
        if (action === "delete" && payload && payload.ok) { cal.selectedId = null; cal.runs = []; }
        return calRefresh(false).then(function () { return payload; });
      });
  }

  function calNotifyText(item) {
    switch (item.notify) {
      case "all": return "Every result";
      case "failures": return "Failures only";
      case "custom": return item.notifyCriteria || "Custom criteria";
      default: return "Meaningful changes";
    }
  }

  function calRenderDetails() {
    var item = calSelected();
    var pane = cal.rightEl;
    pane.hidden = !item;
    if (!item) return;
    pane.textContent = "";

    var head = el("div", "cal-head");
    head.style.padding = "0 0 8px";
    head.style.borderBottom = "0";
    head.appendChild(el("span", "muted", "Task details"));
    head.appendChild(el("div", "grow"));
    var close = el("button", null, "Close");
    close.addEventListener("click", function () { cal.selectedId = null; calRender(); });
    head.appendChild(close);
    pane.appendChild(head);

    pane.appendChild(el("h3", null, item.title || "Scheduled task"));
    pane.appendChild(el("div", "muted", "Runs in " + (item.conversationTitle || "no chat")));
    if (item.conversationId) {
      var open = el("button", null, "Open chat");
      open.style.marginTop = "8px";
      open.addEventListener("click", function () { closeCalendarDialog(); openConversation(item.conversationId); });
      pane.appendChild(open);
    }

    pane.appendChild(el("div", "label", "Instructions"));
    pane.appendChild(el("div", "text", item.instructions || ""));
    pane.appendChild(el("div", "label", "Schedule"));
    pane.appendChild(el("div", "muted", item.schedule || ""));
    pane.appendChild(el("div", "text", calNextText(item)));

    var btns = el("div", "btns");
    function action(label, fn, opts) {
      var b = el("button", (opts && opts.cls) || null, label);
      if (opts && opts.disabled) b.disabled = true;
      b.addEventListener("click", fn);
      btns.appendChild(b);
    }
    var pending = item.status === "Pending", paused = item.status === "Paused";
    action("Edit schedule", function () { calOpenEditor(item); });
    action("Run now", function () { calAct(item, "run_now"); }, { disabled: item.running || !pending });
    if (item.running) action("Stop run", function () { calAct(item, "stop_run"); });
    action(paused ? "Resume" : "Pause", function () { calAct(item, paused ? "resume" : "pause"); }, { disabled: !(pending || paused) });
    action("Skip next", function () { calAct(item, "skip_next"); }, { disabled: !pending || item.running });
    action("Move next run", function () { calOpenMoveNext(item); }, { disabled: !pending || item.running });
    action("Cancel schedule", function () {
      askConfirm("Cancel schedule", "“" + item.title + "” will not run again. Its history stays.", "Cancel schedule", function () { calAct(item, "cancel"); });
    }, { disabled: !(pending || paused) });
    action("Delete", function () {
      askConfirm("Delete schedule", "“" + item.title + "” and its run history will be removed.", "Delete", function () { calAct(item, "delete"); });
    }, { cls: "danger" });
    pane.appendChild(btns);

    pane.appendChild(el("div", "label", "Notifications"));
    pane.appendChild(el("div", "muted", calNotifyText(item)));
    pane.appendChild(el("div", "label", "Stop condition"));
    pane.appendChild(el("div", "muted", item.stopCondition || "No conditional stop"));

    var baseline = el("details");
    baseline.appendChild(el("summary", null, "Last observation"));
    baseline.appendChild(el("div", "text", item.baseline || "No observation recorded yet."));
    pane.appendChild(baseline);

    pane.appendChild(el("div", "label", "Run history"));
    if (!cal.runs.length) {
      pane.appendChild(el("div", "muted", "No runs yet. Each execution will appear here with its result."));
    }
    cal.runs.forEach(function (run) {
      var box = el("div", "run");
      var top = el("div", "top");
      var bad = run.outcome === "Failed" || run.outcome === "Needs input";
      top.appendChild(el("span", "o" + (bad ? " bad" : ""), run.outcome));
      top.appendChild(el("span", "muted", run.duration || ""));
      box.appendChild(top);
      var started = new Date(run.startedAt);
      box.appendChild(el("div", "muted", isNaN(started.getTime()) ? "" : started.toLocaleString()));
      box.appendChild(el("div", "sum", run.summary || ""));
      if (run.sessionId) {
        var openRun = el("button", "open", "Open run chat");
        openRun.addEventListener("click", function () { closeCalendarDialog(); openConversation(run.sessionId); });
        box.appendChild(openRun);
      }
      pane.appendChild(box);
    });
  }

  // ---- Editor ----

  function calOpenEditor(item) {
    var host = cal.editorVeil;
    host.textContent = "";
    var form = el("div", "cal-editor");
    host.appendChild(form);
    host.hidden = false;

    var head = el("div", "head");
    head.appendChild(el("h2", null, item ? "Edit schedule" : "Schedule a task"));
    var close = el("button", null, "Close");
    close.addEventListener("click", function () { host.hidden = true; });
    head.appendChild(close);
    form.appendChild(head);

    var err = el("div", "err");
    err.hidden = true;
    form.appendChild(err);

    function field(label, control, hint) {
      form.appendChild(el("label", null, label));
      form.appendChild(control);
      if (hint) form.appendChild(el("div", "hint", hint));
      return control;
    }
    function select(options, value) {
      var s = el("select");
      options.forEach(function (o) { var opt = el("option", null, o[1]); opt.value = o[0]; s.appendChild(opt); });
      s.value = value;
      return s;
    }

    var title = field("Title", el("input")); title.placeholder = "A short name for this task"; title.value = item ? item.title || "" : "";
    var instr = field("What should the assistant do?", el("textarea")); instr.value = item ? item.instructions || "" : "";

    var chats = ((cal.meta && cal.meta.chats) || []).map(function (c) { return [c.id, c.title || "Chat"]; });
    var defaultChat = item ? item.conversationId : ((chats[0] && chats[0][0]) || "");
    var chatSel = field("Run in chat", select(chats, defaultChat),
      "The task runs in this chat, with the same tools and context that chat has.");

    var kind = field("Schedule", select([["once", "Once"], ["repeating", "Repeating"], ["check", "Periodic check"]], item ? item.kind : "once"));

    var whenRow = el("div", "cols");
    var dateCol = el("div"); dateCol.appendChild(el("label", null, "Start date"));
    var date = el("input"); date.type = "date"; date.value = item ? item.dueDate || "" : isoDate(new Date()); dateCol.appendChild(date);
    var timeCol = el("div"); timeCol.appendChild(el("label", null, "Time"));
    var time = el("input"); time.type = "time"; time.step = 60; time.value = item ? item.dueTime || "09:00" : "09:00"; timeCol.appendChild(time);
    whenRow.appendChild(dateCol); whenRow.appendChild(timeCol);
    form.appendChild(whenRow);

    var zones = ((cal.meta && cal.meta.timeZones) || []).map(function (z) { return [z, z]; });
    var defaultZone = (cal.meta && cal.meta.defaultTimeZone) || (zones[0] && zones[0][0]) || "UTC";
    if (!zones.length) zones = [[defaultZone, defaultZone]];
    var tz = field("Timezone", select(zones, item ? item.timeZoneId || defaultZone : defaultZone));

    var intervalBlock = el("div");
    intervalBlock.appendChild(el("label", null, "Repeat every"));
    var intervalRow = el("div", "cols");
    var interval = el("input"); interval.type = "number"; interval.min = "1"; interval.max = "100000";
    interval.value = item && item.interval ? item.interval : 1;
    intervalRow.appendChild(interval);
    var unit = select([["Minutely", "Minutes"], ["Hourly", "Hours"], ["Daily", "Days"], ["Weekly", "Weeks"], ["Monthly", "Months"]], item && item.recurrence ? item.recurrence : "Daily");
    intervalRow.appendChild(unit);
    intervalBlock.appendChild(intervalRow);
    var checkHint = el("div", "hint", "Minutes between checks. The first check runs after one interval.");
    intervalBlock.appendChild(checkHint);
    var weekdaysWrap = el("label", "check");
    var weekdays = el("input"); weekdays.type = "checkbox"; weekdays.checked = !!(item && item.weekdaysOnly);
    weekdaysWrap.appendChild(weekdays); weekdaysWrap.appendChild(document.createTextNode("Weekdays only"));
    intervalBlock.appendChild(weekdaysWrap);
    form.appendChild(intervalBlock);

    // Nobody is there to click Allow during a scheduled run, so this is asked here, up front.
    var unattendedWrap = el("label", "check");
    var unattended = el("input"); unattended.type = "checkbox"; unattended.checked = !!(item && item.runWithoutAsking);
    unattendedWrap.appendChild(unattended); unattendedWrap.appendChild(document.createTextNode("Let scheduled runs use tools without asking"));
    form.appendChild(unattendedWrap);
    form.appendChild(el("div", "hint", "Without this, a run that needs a tool's permission stops and waits for you."));

    var endMode = field("End schedule", select([["never", "Never"], ["count", "After runs"], ["date", "On date"]], item ? item.endMode || "never" : "never"));
    var endCount = el("input"); endCount.type = "number"; endCount.min = "1"; endCount.value = item && item.endCount ? item.endCount : 10; form.appendChild(endCount);
    var endDate = el("input"); endDate.type = "date"; endDate.value = item && item.endDate ? item.endDate : ""; form.appendChild(endDate);
    var stop = el("input"); stop.placeholder = "Or stop when… (optional condition)"; stop.value = item ? item.stopCondition || "" : ""; form.appendChild(stop);

    var notify = field("Notify me", select([["changes", "Meaningful changes"], ["all", "Every result"], ["failures", "Failures only"], ["custom", "Custom criteria"]], item ? item.notify || "changes" : "changes"));
    var criteria = el("input"); criteria.placeholder = "What changes should trigger an alert?"; criteria.value = item ? item.notifyCriteria || "" : ""; form.appendChild(criteria);
    var missed = field("If a run is missed", select([["run_once", "Run once on return"], ["skip", "Skip missed runs"]], item ? item.missed || "run_once" : "run_once"));

    var baselineBlock = el("details");
    baselineBlock.appendChild(el("summary", null, "Current observation / baseline"));
    var baseline = el("textarea"); baseline.value = item ? item.baseline || "" : ""; baselineBlock.appendChild(baseline);
    form.appendChild(baselineBlock);

    var preview = el("div", "preview", "");
    form.appendChild(preview);

    var row = el("div", "row");
    var cancel = el("button", null, "Cancel");
    cancel.addEventListener("click", function () { host.hidden = true; });
    row.appendChild(cancel);
    var save = el("button", "primary", "Save schedule");
    row.appendChild(save);
    form.appendChild(row);

    function draft() {
      var k = kind.value;
      return {
        title: title.value, instructions: instr.value, kind: k, conversationId: chatSel.value,
        dueDate: date.value, dueTime: time.value, timeZoneId: tz.value,
        recurrence: k === "repeating" ? unit.value : null,
        interval: parseInt(interval.value, 10) || 1,
        weekdaysOnly: weekdays.checked,
        runWithoutAsking: unattended.checked,
        endMode: endMode.value, endCount: parseInt(endCount.value, 10) || 1, endDate: endDate.value || null,
        stopCondition: stop.value, notify: notify.value, notifyCriteria: criteria.value, missed: missed.value,
        baseline: baseline.value
      };
    }

    function syncVisibility() {
      var k = kind.value;
      whenRow.hidden = k === "check";
      intervalBlock.hidden = k === "once";
      unit.hidden = k !== "repeating";
      checkHint.hidden = k !== "check";
      weekdaysWrap.hidden = !(k === "repeating" && unit.value === "Daily");
      endCount.hidden = endMode.value !== "count";
      endDate.hidden = endMode.value !== "date";
      criteria.hidden = notify.value !== "custom";
      baselineBlock.hidden = k !== "check";
    }

    var previewTimer = null;
    function schedulePreview() {
      if (previewTimer) clearTimeout(previewTimer);
      previewTimer = setTimeout(function () {
        calPost("?action=preview" + (item ? "&id=" + encodeURIComponent(item.id) : ""), draft()).then(function (p) {
          if (!p) return;
          if (p.ok) {
            preview.className = "preview";
            preview.textContent = p.summary + (p.nextRuns && p.nextRuns.length ? "\nNext runs: " + p.nextRuns.join(" · ") : "") + (p.note ? "\n" + p.note : "");
          } else {
            preview.className = "preview bad";
            preview.textContent = p.error || "This schedule cannot run.";
          }
        });
      }, 250);
    }

    [title, instr, chatSel, kind, date, time, tz, interval, unit, weekdays, endMode, endCount, endDate, stop, notify, criteria, missed, baseline].forEach(function (c) {
      c.addEventListener("input", function () { syncVisibility(); schedulePreview(); });
      c.addEventListener("change", function () { syncVisibility(); schedulePreview(); });
    });
    syncVisibility();
    schedulePreview();
    setTimeout(function () { title.focus(); }, 0);

    save.addEventListener("click", function () {
      err.hidden = true;
      save.disabled = true;
      var query = item ? "?id=" + encodeURIComponent(item.id) + "&action=update" : "?action=create";
      calPost(query, draft()).then(function (p) {
        save.disabled = false;
        if (!p || !p.ok) {
          err.textContent = (p && p.error) || "The schedule could not be saved.";
          err.hidden = false;
          return;
        }
        host.hidden = true;
        if (p.item) cal.selectedId = p.item.id;
        calRefresh(false);
      });
    });
  }

  // ---- Move the next run ----

  function calOpenMoveNext(item) {
    var host = cal.nextVeil;
    host.textContent = "";
    var form = el("div", "cal-editor narrow");
    host.appendChild(form);
    host.hidden = false;

    form.appendChild(el("h2", null, "Move the next run"));
    form.appendChild(el("div", "hint", "Only the next run changes. Uses the schedule’s timezone (" + (item.timeZoneId || "") + ")."));

    var next = item.nextRunAt ? new Date(item.nextRunAt) : new Date();
    var cols = el("div", "cols");
    var date = el("input"); date.type = "date"; date.value = isoDate(next); cols.appendChild(date);
    var time = el("input"); time.type = "time"; time.step = 60;
    time.value = (next.getHours() < 10 ? "0" : "") + next.getHours() + ":" + (next.getMinutes() < 10 ? "0" : "") + next.getMinutes();
    cols.appendChild(time);
    form.appendChild(cols);

    var err = el("div", "err"); err.hidden = true; form.appendChild(err);

    var row = el("div", "row");
    var cancel = el("button", null, "Cancel"); cancel.addEventListener("click", function () { host.hidden = true; }); row.appendChild(cancel);
    var save = el("button", "primary", "Save");
    save.addEventListener("click", function () {
      save.disabled = true;
      calPost("?id=" + encodeURIComponent(item.id) + "&action=move_next", { date: date.value, time: time.value }).then(function (p) {
        save.disabled = false;
        if (!p || !p.ok) { err.textContent = (p && p.error) || "That did not work."; err.hidden = false; return; }
        host.hidden = true;
        calRefresh(false);
      });
    });
    row.appendChild(save);
    form.appendChild(row);
  }

  // ---------- Transport ----------
  // Where this page is mounted. Served straight from the master this is "",
  // but behind a reverse proxy the page may live under a prefix such as /web,
  // and every request has to carry that prefix or it lands on whatever else
  // the proxy serves at the root.
  function basePath() {
    return window.location.pathname.replace(/\/(index\.html)?$/, "");
  }

  function connect() {
    var scheme = window.location.protocol === "https:" ? "wss:" : "ws:";
    var url = scheme + "//" + window.location.host + basePath() + "/webui/ws";

    try {
      socket = new WebSocket(url);
    } catch (e) {
      scheduleReconnect();
      return;
    }

    socket.onopen = function () {
      retryDelay = 500;
      setStatus("Connected", false);
    };

    socket.onmessage = function (e) {
      var evt;
      try { evt = JSON.parse(e.data); } catch (err) { return; }

      // The tree and picker are ours, not the Shell's - it would ignore both
      // as unknown events.
      if (evt && evt.event === "TreeUpdate") { applyTree(evt.nodes); return; }
      if (evt && evt.event === "ModelsUpdate") { applyModels(evt); return; }
      if (evt && evt.event === "ClearTarget") { applyClearTarget(evt); return; }
      if (evt && evt.event === "AttachmentsUpdate") { applyAttachments(evt.items); return; }
      if (evt && evt.event === "NodeActions") { applyNodeActions(evt); return; }
      if (evt && evt.event === "GuestInvite") { applyGuestInvite(evt); return; }
      if (evt && evt.event === "GuestInvites") { applyGuestInvites(evt); return; }
      if (evt && evt.event === "EffortUpdate") { applyEffort(evt); return; }
      if (evt && evt.event === "PermissionRequest") { applyPermission(evt); return; }
      if (evt && evt.event === "QuestionRequest") { applyQuestion(evt); return; }

      if (evt && evt.event === "GenerationStatus") {
        lastStatus = evt;
        syncActivityClock();
      }
      if (evt && evt.event === "TranscriptReset") {
        lastTool = readToolActivity(evt.messages);
        renderActivity();
      }

      try { window.automaton.applyEvent(evt); } catch (err) {}

      // Applying a transcript calls the Shell's reset(), which sets the status
      // line back to "Ready". The master pushes a fresh transcript on every
      // streamed delta, so without restoring this the busy indicator would be
      // wiped a few times a second for the whole reply - which is exactly when
      // it needs to be showing.
      if (evt && evt.event === "TranscriptReset" && lastStatus) {
        try { window.automaton.applyEvent(lastStatus); } catch (err) {}
      }
    };

    socket.onclose = function () {
      socket = null;
      if (!closedByUs) {
        setStatus("Reconnecting\u2026", true);
        scheduleReconnect();
      }
    };

    socket.onerror = function () {
      try { socket.close(); } catch (e) {}
    };
  }

  // Exponential backoff to 10s. The master may simply be closed; a browser left
  // open overnight must not spin on it.
  function scheduleReconnect() {
    setTimeout(connect, retryDelay);
    retryDelay = Math.min(retryDelay * 2, 10000);
  }

  function post(obj) {
    if (socket && socket.readyState === WebSocket.OPEN) {
      try { socket.send(JSON.stringify(obj)); return true; } catch (e) {}
    }
    return false;
  }

  // The three hooks the Shell's postToHost() falls back to when there is no
  // WebView bridge.
  window.automatonSend = function (text) {
    if (!post({ type: "sendMessage", text: text || "" })) {
      setStatus("Not connected \u2014 message not sent", false);
    }
  };
  window.automatonStop = function () { post({ type: "stopGeneration" }); };
  // The Shell still calls this from its own paths; re-sync rather than blank,
  // so a browser never ends up showing less than the master has.
  window.automatonReset = function () { post({ type: "requestTranscript" }); };

  // ---------- Composer history ----------
  // Up and Down recall what was sent from this browser, the way a shell does.
  // It is deliberately a browser-local log rather than the master's history:
  // the desktop and each browser keep their own, and nothing about what was
  // typed here has to travel to be useful.
  (function () {
    var KEY = "automaton.history";
    var LIMIT = 100;
    // A pasted log recalled by arrow key is nobody's intent, and a few of them
    // would spend the whole origin quota - after which nothing records at all.
    var MAX_ENTRY = 10000;

    var input = document.getElementById("input");
    if (!input) return;

    var browsing = -1;    // -1 while editing a draft, else index back from newest
    var draft = null;     // what was in the box before Up was first pressed
    var applying = false; // set while WE write to the box, to tell it from typing

    function read() {
      try {
        var raw = JSON.parse(localStorage.getItem(KEY) || "[]");
        if (!Array.isArray(raw)) return [];
        return raw.filter(function (s) { return typeof s === "string" && s !== ""; });
      } catch (e) {
        return [];        // private window, blocked site data, or a corrupt value
      }
    }

    function reset() { browsing = -1; draft = null; }

    function record(text) {
      if (!text || !text.trim() || text.length > MAX_ENTRY) { reset(); return; }
      var list = read();
      // Sending the same thing twice should not cost two Ups to get past it.
      if (!list.length || list[list.length - 1] !== text) {
        list.push(text);
        if (list.length > LIMIT) list = list.slice(list.length - LIMIT);
        try { localStorage.setItem(KEY, JSON.stringify(list)); } catch (e) {}
      }
      reset();
    }

    function setValue(text) {
      applying = true;
      input.value = text;
      // The Shell grows the box on input; recalling a long message has to grow
      // it too, or the text is there but only one line of it is visible.
      try { input.dispatchEvent(new Event("input", { bubbles: true })); } catch (e) {}
      applying = false;
      try { input.setSelectionRange(input.value.length, input.value.length); } catch (e) {}
    }

    // Only step through history when the arrow key had nothing else to do:
    // inside a multi-line message it still moves the caret, as it should.
    function caretOnFirstLine() {
      return input.selectionStart === input.selectionEnd
        && input.value.lastIndexOf("\n", input.selectionStart - 1) === -1;
    }

    function caretOnLastLine() {
      return input.selectionStart === input.selectionEnd
        && input.value.indexOf("\n", input.selectionStart) === -1;
    }

    input.addEventListener("keydown", function (e) {
      if (e.altKey || e.ctrlKey || e.metaKey) return;

      if (e.key === "ArrowUp") {
        if (!caretOnFirstLine()) return;
        var older = read();
        if (browsing >= older.length - 1) return;   // already at the oldest
        if (browsing === -1) draft = input.value;
        browsing += 1;
        e.preventDefault();
        setValue(older[older.length - 1 - browsing]);
        return;
      }

      if (e.key === "ArrowDown") {
        if (browsing === -1 || !caretOnLastLine()) return;
        var newer = read();
        browsing -= 1;
        e.preventDefault();
        // Past the newest entry is the draft the recall interrupted.
        setValue(browsing === -1 ? (draft || "") : newer[newer.length - 1 - browsing]);
        if (browsing === -1) draft = null;
        return;
      }

      if (e.key === "Escape" && browsing !== -1) {
        e.preventDefault();
        setValue(draft || "");
        reset();
      }
    });

    // Typing over a recalled message makes it the user's own draft again, so a
    // later Up starts from the newest entry instead of discarding the edit.
    input.addEventListener("input", function () {
      if (!applying) reset();
    });

    // Recorded here rather than on Enter: the Shell's own key handler runs
    // first and has already emptied the box by the time ours would see it.
    var send = window.automatonSend;
    window.automatonSend = function (text) {
      record(text);
      return send.apply(this, arguments);
    };
  })();

  // Keeps the layout exactly as tall as what is actually visible. The keyboard
  // is the case that matters: where interactive-widget is not supported, dvh
  // still reports the keyboard-less height and the composer ends up floating
  // above a band of page. visualViewport reports the truth in every browser
  // that has it.
  function syncViewportHeight() {
    var vv = window.visualViewport;
    if (!vv) return;

    // Only while something is actually eating the viewport. Pinch-zoom also
    // shrinks visualViewport, and pinning the height then would fight the zoom,
    // so a small difference is left to dvh.
    var covered = window.innerHeight - vv.height;
    if (covered > 120) {
      document.documentElement.style.setProperty("--webui-vh", vv.height + "px");
    } else {
      document.documentElement.style.removeProperty("--webui-vh");
    }
  }

  if (window.visualViewport) {
    window.visualViewport.addEventListener("resize", syncViewportHeight);
    window.visualViewport.addEventListener("scroll", syncViewportHeight);
  }

  window.addEventListener("beforeunload", function () {
    closedByUs = true;
    if (socket) { try { socket.close(); } catch (e) {} }
  });

  // Runs after the Shell's own load handler, which hid the composer on the
  // hosted flag. In a browser the Shell's composer IS the input, so put it back.
  window.addEventListener("load", function () {
    var composer = document.querySelector(".composer");
    if (composer) { composer.style.display = ""; }
    buildSidebar();
    syncViewportHeight();
    connect();
  });
})();
</script>
""";
}
