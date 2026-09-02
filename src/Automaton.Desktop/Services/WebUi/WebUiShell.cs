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

    if (!a.canCreateChat && !a.canRename && !a.canDelete) { hideMenu(); return; }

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
