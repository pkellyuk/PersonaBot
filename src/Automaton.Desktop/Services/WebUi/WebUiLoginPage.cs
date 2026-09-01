namespace Automaton.Desktop.Services.WebUi;

/// <summary>
/// The page a browser gets before it has a session.
/// </summary>
/// <remarks>
/// It has no form and no secret to submit: the only way in is for someone to
/// approve the prompt that appears on the master's desktop. The page's whole job
/// is to raise that prompt and show the code that must match the one on the
/// desktop, so the approver can tell this browser apart from anyone else's.
/// </remarks>
public static class WebUiLoginPage
{
    public const string Html = """
<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>Automaton — Sign in</title>
""" + WebUiBranding.FaviconLink + """
<style>
  :root {
    color-scheme: light dark;
    --bg: #f6f7f9;
    --card: #ffffff;
    --fg: #12161c;
    --muted: #5b6472;
    --line: #dfe3e9;
    --accent: #2f6fed;
    --bad: #b3261e;
  }
  @media (prefers-color-scheme: dark) {
    :root {
      --bg: #14171c;
      --card: #1c2027;
      --fg: #e8eaee;
      --muted: #9aa3b1;
      --line: #2b313a;
      --accent: #6f9bff;
      --bad: #ef857c;
    }
  }
  * { box-sizing: border-box; }
  body {
    margin: 0;
    min-height: 100vh;
    display: flex;
    align-items: center;
    justify-content: center;
    padding: 24px;
    background: var(--bg);
    color: var(--fg);
    font: 15px/1.5 system-ui, -apple-system, "Segoe UI", Roboto, sans-serif;
  }
  .card {
    width: 100%;
    max-width: 420px;
    background: var(--card);
    border: 1px solid var(--line);
    border-radius: 14px;
    padding: 32px;
    text-align: center;
  }
  h1 { margin: 0 0 6px; font-size: 20px; font-weight: 650; letter-spacing: -0.01em; }
  p { margin: 0 0 20px; color: var(--muted); }
  .code {
    font: 600 34px/1.2 ui-monospace, SFMono-Regular, "SF Mono", Menlo, Consolas, monospace;
    letter-spacing: 0.22em;
    padding: 18px 12px 18px 22px;
    margin: 0 0 20px;
    border: 1px solid var(--line);
    border-radius: 10px;
    background: var(--bg);
  }
  button {
    width: 100%;
    padding: 11px 18px;
    font: inherit;
    font-weight: 550;
    color: #fff;
    background: var(--accent);
    border: 0;
    border-radius: 9px;
    cursor: pointer;
  }
  button:disabled { opacity: 0.55; cursor: default; }
  .status { margin-top: 16px; min-height: 1.5em; color: var(--muted); font-size: 14px; }
  .status.error { color: var(--bad); }
  [hidden] { display: none !important; }
</style>
</head>
<body>
  <main class="card">
    <h1>Automaton</h1>
    <p id="intro">This browser needs to be approved on the Automaton desktop before it can see your conversation.</p>

    <div id="codeBox" hidden>
      <div class="code" id="code">------</div>
      <p>Check that this code matches the one in the prompt on your desktop, then approve it there.</p>
    </div>

    <button id="startBtn" type="button">Request access</button>
    <div class="status" id="status" role="status" aria-live="polite"></div>
  </main>

<script>
(function () {
  var startBtn = document.getElementById("startBtn");
  var codeBox = document.getElementById("codeBox");
  var codeEl = document.getElementById("code");
  var statusEl = document.getElementById("status");
  var introEl = document.getElementById("intro");

  function setStatus(text, isError) {
    statusEl.textContent = text;
    statusEl.className = isError ? "status error" : "status";
  }

  function reset(message, isError) {
    codeBox.hidden = true;
    introEl.hidden = false;
    startBtn.hidden = false;
    startBtn.disabled = false;
    startBtn.textContent = "Try again";
    setStatus(message, isError);
  }

  // Where this page is mounted: "" when served straight from the master, or a
  // prefix such as /web behind a reverse proxy. Requests must carry it, or they
  // land on whatever the proxy serves at the root instead.
  function basePath() {
    return window.location.pathname.replace(/\/(index\.html)?$/, "");
  }

  async function start() {
    startBtn.disabled = true;
    setStatus("Asking the desktop…", false);

    var pairing;
    var url = basePath() + "/webui/pair";
    try {
      var response = await fetch(url, { method: "POST" });
      if (!response.ok) {
        // Naming the status and the path matters: served behind a reverse proxy
        // a misrouted request looks identical to a stopped master otherwise, and
        // "is it running?" sends you looking in the wrong place entirely.
        reset("Automaton answered " + response.status + " for " + url + ".", true);
        return;
      }
      pairing = await response.json();
    } catch (e) {
      // A genuine transport failure - nothing answered at all.
      reset("Could not reach " + url + ". Is Automaton still running?", true);
      return;
    }

    codeEl.textContent = pairing.code;
    codeBox.hidden = false;
    introEl.hidden = true;
    startBtn.hidden = true;
    setStatus("Waiting for approval…", false);

    try {
      // Held open by the server until someone answers the desktop prompt.
      var waited = await fetch(basePath() + "/webui/wait?id=" + encodeURIComponent(pairing.id));
      if (!waited.ok) {
        reset("Automaton answered " + waited.status + " while waiting for approval.", true);
        return;
      }
      var result = await waited.json();

      if (result.status === "approved") {
        setStatus("Approved. Opening…", false);
        window.location.reload();
        return;
      }

      if (result.status === "denied") {
        reset("The request was declined on the desktop.", true);
        return;
      }

      reset("The request timed out.", false);
    } catch (e) {
      reset("Lost contact with the master while waiting.", true);
    }
  }

  startBtn.addEventListener("click", start);
})();
</script>
</body>
</html>
""";
}
