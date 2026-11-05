using System;
using System.Net;

namespace Automaton.Desktop.Services.Guests;

/// <summary>
/// The guest's pages: the invite's landing page, the chat itself, and the page for
/// an invite that cannot be used. Self-contained - every style and script is inline,
/// and the pages' Content-Security-Policy forbids loading anything from anywhere.
/// </summary>
/// <remarks>
/// The landing page names only the guest, never the chat: chat apps fetch a link to
/// draw its preview, and a chat's name is the owner's business until the guest joins.
/// Everything shown in the chat page arrives over its socket and is written into the
/// page as text or through the escaping renderer, never as raw HTML.
/// </remarks>
public static class GuestPages
{
    /// <summary>The invite's landing page, with the Join button that claims it.</summary>
    public static string Landing(string guestName)
    {
        if (string.IsNullOrWhiteSpace(guestName))
        {
            throw new ArgumentException("A guest name is required.", nameof(guestName));
        }

        var body = """
            <main class="card">
              <div class="mark">A</div>
              <h1>Hi __NAME__</h1>
              <p>You have been invited to join a chat with an Automaton assistant.</p>
              <p class="small">This link works once. Joining opens the chat in this browser, and you can come back to it here until the invite ends.</p>
              <button id="join" type="button">Join the chat</button>
              <p id="error" class="error" role="alert"></p>
            </main>
            <script>
            (function () {
              var button = document.getElementById('join');
              var error = document.getElementById('error');
              button.addEventListener('click', function () {
                button.disabled = true;
                button.textContent = 'Joining…';
                error.textContent = '';
                fetch(location.pathname.replace(/\/+$/, '') + '/join', { method: 'POST', credentials: 'same-origin' })
                  .then(function (response) { return response.json(); })
                  .then(function (result) {
                    if (result && result.ok) { location.replace(result.next || '/guest/'); return; }
                    error.textContent = (result && result.error) || 'This invite cannot be used.';
                    button.textContent = 'Join the chat';
                  })
                  .catch(function () {
                    error.textContent = 'Could not reach the chat. Check your connection and try again.';
                    button.disabled = false;
                    button.textContent = 'Join the chat';
                  });
              });
            })();
            </script>
            """;

        return Document("You're invited", body.Replace("__NAME__", WebUtility.HtmlEncode(guestName), StringComparison.Ordinal));
    }

    /// <summary>The page for an invite that is not valid, used, or ended.</summary>
    public static string Ended(string message)
    {
        var text = string.IsNullOrWhiteSpace(message) ? "This invite cannot be used." : message;
        var body = """
            <main class="card">
              <div class="mark">A</div>
              <h1>Chat unavailable</h1>
              <p>__MESSAGE__</p>
            </main>
            """;

        return Document("Chat unavailable", body.Replace("__MESSAGE__", WebUtility.HtmlEncode(text), StringComparison.Ordinal));
    }

    /// <summary>The guest's chat. Everything in it comes over the socket.</summary>
    public static string Chat()
    {
        const string body = """
            <div class="chat">
              <header>
                <div class="mark small-mark">A</div>
                <div class="titles">
                  <div id="chat-name" class="chat-name">Chat</div>
                  <div id="who" class="who">Connecting…</div>
                </div>
                <div id="conn" class="conn" title="Connection"></div>
              </header>
              <section id="log" class="log" aria-live="polite"></section>
              <div id="notice" class="notice" role="alert" hidden></div>
              <footer>
                <textarea id="input" rows="1" maxlength="8000" placeholder="Message" aria-label="Message"></textarea>
                <button id="send" type="button" title="Send (Enter)">Send</button>
                <button id="stop" type="button" class="secondary" hidden>Stop</button>
              </footer>
            </div>
            <script>
            (function () {
              var log = document.getElementById('log');
              var input = document.getElementById('input');
              var sendButton = document.getElementById('send');
              var stopButton = document.getElementById('stop');
              var notice = document.getElementById('notice');
              var conn = document.getElementById('conn');
              var chatName = document.getElementById('chat-name');
              var who = document.getElementById('who');

              var socket = null;
              var ended = false;
              var retry = 0;
              var guestName = '';
              var messages = [];
              var pending = null;
              var live = '';
              var busy = false;
              var mine = false;

              function esc(text) {
                return String(text).replace(/[&<>"']/g, function (c) {
                  return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c];
                });
              }

              // Input is escaped first; only these few patterns are turned back into markup.
              function inline(text) {
                return text
                  .replace(/`([^`\n]+)`/g, '<code>$1</code>')
                  .replace(/\*\*([^*\n]+)\*\*/g, '<strong>$1</strong>')
                  .replace(/(^|[^*\w])\*([^*\n]+)\*(?!\w)/g, '$1<em>$2</em>')
                  .replace(/\[([^\]\n]+)\]\((https?:\/\/[^\s)]+)\)/g, '<a href="$2" target="_blank" rel="noopener noreferrer nofollow">$1</a>');
              }

              function blocks(text) {
                return text.split(/\n{2,}/).map(function (block) { return block.replace(/^\n+|\n+$/g, ''); })
                  .filter(function (block) { return block.trim().length > 0; })
                  .map(function (block) {
                    // A block can mix kinds - "Here is a list:" then its items - so the
                    // lines are grouped into runs of bullets, numbers, headings and text.
                    var html = '';
                    var kind = null;
                    var run = [];
                    function flush() {
                      if (!run.length) { return; }
                      if (kind === 'ul' || kind === 'ol') {
                        html += '<' + kind + '>' + run.map(function (l) { return '<li>' + inline(esc(l)) + '</li>'; }).join('') + '</' + kind + '>';
                      } else if (kind === 'h') {
                        html += run.map(function (l) { return '<p class="heading">' + inline(esc(l)) + '</p>'; }).join('');
                      } else {
                        html += '<p>' + run.map(function (l) { return inline(esc(l)); }).join('<br>') + '</p>';
                      }
                      run = [];
                    }
                    block.split('\n').forEach(function (line) {
                      var next = 'p';
                      var text = line;
                      if (/^\s*[-*•] /.test(line)) { next = 'ul'; text = line.replace(/^\s*[-*•] /, ''); }
                      else if (/^\s*\d+[.)] /.test(line)) { next = 'ol'; text = line.replace(/^\s*\d+[.)] /, ''); }
                      else if (/^#{1,6} /.test(line)) { next = 'h'; text = line.replace(/^#{1,6} /, ''); }
                      if (next !== kind) { flush(); kind = next; }
                      run.push(text);
                    });
                    flush();
                    return html;
                  }).join('');
              }

              function render(text) {
                var parts = String(text).split('```');
                var html = '';
                for (var i = 0; i < parts.length; i++) {
                  if (i % 2 === 1) {
                    var part = parts[i];
                    var newline = part.indexOf('\n');
                    if (newline >= 0 && /^[\w+#.-]*$/.test(part.slice(0, newline))) { part = part.slice(newline + 1); }
                    html += '<pre><code>' + esc(part.replace(/\n$/, '')) + '</code></pre>';
                  } else {
                    html += blocks(parts[i]);
                  }
                }
                return html;
              }

              function labelFor(entry) {
                if (entry.who === 'you') { return 'You'; }
                if (entry.who === 'guest') { return entry.name + ' (guest)'; }
                if (entry.who === 'host') { return 'Host'; }
                return 'Assistant';
              }

              function bubble(entry, extraClass) {
                var row = document.createElement('div');
                row.className = 'row ' + entry.who + (extraClass ? ' ' + extraClass : '');
                var label = document.createElement('div');
                label.className = 'label';
                label.textContent = labelFor(entry);
                var body = document.createElement('div');
                body.className = 'bubble';
                body.innerHTML = render(entry.text);
                row.appendChild(label);
                row.appendChild(body);
                return row;
              }

              function draw() {
                var atBottom = log.scrollHeight - log.scrollTop - log.clientHeight < 80;
                log.textContent = '';
                if (messages.length === 0 && !pending && !live) {
                  var empty = document.createElement('div');
                  empty.className = 'empty';
                  empty.textContent = 'Say hello to start the conversation.';
                  log.appendChild(empty);
                }
                messages.forEach(function (entry) { log.appendChild(bubble(entry)); });
                if (pending) { log.appendChild(bubble({ who: 'you', name: guestName, text: pending }, 'pending')); }
                if (live) {
                  log.appendChild(bubble({ who: 'assistant', name: '', text: live }, 'streaming'));
                } else if (busy) {
                  var typing = document.createElement('div');
                  typing.className = 'row assistant';
                  typing.innerHTML = '<div class="label">Assistant</div><div class="bubble typing"><span></span><span></span><span></span></div>';
                  log.appendChild(typing);
                }
                if (atBottom || pending) { log.scrollTop = log.scrollHeight; }
              }

              function setControls() {
                sendButton.disabled = busy || ended || !socket || socket.readyState !== 1;
                input.disabled = ended;
                stopButton.hidden = !mine;
              }

              function showNotice(text) {
                notice.textContent = text || '';
                notice.hidden = !text;
              }

              function onEvent(data) {
                switch (data.event) {
                  case 'hello':
                    guestName = data.guestName || '';
                    chatName.textContent = data.chatName || 'Chat';
                    document.title = data.chatName || 'Chat';
                    who.textContent = 'You are chatting as ' + guestName + ', a guest';
                    break;
                  case 'transcript':
                    messages = data.messages || [];
                    live = '';
                    if (pending && messages.some(function (m) { return m.who === 'you' && m.text === pending; })) { pending = null; }
                    draw();
                    break;
                  case 'status':
                    busy = !!data.busy;
                    mine = !!data.mine;
                    // The finished reply stays on screen until the transcript that holds it arrives.
                    if (!busy) { pending = null; }
                    setControls();
                    draw();
                    break;
                  case 'live':
                    live = data.text || '';
                    draw();
                    break;
                  case 'error':
                    pending = null;
                    showNotice(data.text);
                    draw();
                    break;
                  case 'ended':
                    ended = true;
                    showNotice(data.text || 'This invite has ended.');
                    who.textContent = 'This chat has ended';
                    setControls();
                    break;
                }
              }

              function connect() {
                if (ended) { return; }
                var url = (location.protocol === 'https:' ? 'wss:' : 'ws:') + '//' + location.host + location.pathname.replace(/[^/]*$/, '') + 'ws';
                socket = new WebSocket(url);
                conn.className = 'conn connecting';
                socket.onopen = function () {
                  retry = 0;
                  conn.className = 'conn up';
                  showNotice('');
                  setControls();
                };
                socket.onmessage = function (message) {
                  try { onEvent(JSON.parse(message.data)); } catch (e) { /* ignore a bad frame */ }
                };
                socket.onclose = function () {
                  conn.className = 'conn down';
                  setControls();
                  if (ended) { return; }
                  retry = Math.min(retry + 1, 6);
                  if (retry > 2) { showNotice('Reconnecting…'); }
                  setTimeout(function () {
                    // A revoked or expired invite answers the socket with 401; the page says why.
                    fetch(location.pathname, { method: 'HEAD', credentials: 'same-origin', cache: 'no-store' })
                      .then(function (response) {
                        if (response.status === 401) {
                          ended = true;
                          showNotice('This invite has ended.');
                          who.textContent = 'This chat has ended';
                          setControls();
                          return;
                        }
                        connect();
                      })
                      .catch(connect);
                  }, 500 * Math.pow(2, retry));
                };
              }

              function send() {
                var text = input.value.trim();
                if (!text || busy || ended || !socket || socket.readyState !== 1) { return; }
                showNotice('');
                pending = text;
                busy = true;
                socket.send(JSON.stringify({ type: 'send', text: text }));
                input.value = '';
                resize();
                setControls();
                draw();
              }

              function resize() {
                input.style.height = 'auto';
                input.style.height = Math.min(input.scrollHeight, 180) + 'px';
              }

              sendButton.addEventListener('click', send);
              stopButton.addEventListener('click', function () {
                if (socket && socket.readyState === 1) { socket.send(JSON.stringify({ type: 'stop' })); }
              });
              input.addEventListener('input', resize);
              input.addEventListener('keydown', function (event) {
                if (event.key === 'Enter' && !event.shiftKey && !event.isComposing) {
                  event.preventDefault();
                  send();
                }
              });

              setControls();
              draw();
              connect();
              input.focus();
            })();
            </script>
            """;

        return Document("Chat", body);
    }

    private static string Document(string title, string body)
    {
        return "<!doctype html>\n<html lang=\"en\">\n<head>\n<meta charset=\"utf-8\">\n" +
               "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1, viewport-fit=cover\">\n" +
               "<meta name=\"robots\" content=\"noindex, nofollow\">\n" +
               "<meta name=\"referrer\" content=\"no-referrer\">\n" +
               "<title>" + WebUtility.HtmlEncode(title) + "</title>\n" +
               "<style>" + Styles + "</style>\n</head>\n<body>\n" + body + "\n</body>\n</html>\n";
    }

    private const string Styles = """
        :root {
          --bg: #f6f6f4; --surface: #ffffff; --text: #1d1d1b; --dim: #6b6b66; --line: #e3e2dd;
          --accent: #3a5ccc; --accent-text: #ffffff; --you: #3a5ccc; --host: #efeee9; --guest: #e9f1ea;
          --code: #f0efea; --error: #b3261e;
          color-scheme: light;
        }
        @media (prefers-color-scheme: dark) {
          :root {
            --bg: #161615; --surface: #1f1f1d; --text: #ecebe6; --dim: #9a9993; --line: #33322f;
            --accent: #7d97ef; --accent-text: #10131c; --you: #3c55a8; --host: #2a2a27; --guest: #23302a;
            --code: #2a2a27; --error: #f2b8b5;
            color-scheme: dark;
          }
        }
        * { box-sizing: border-box; }
        html, body { height: 100%; margin: 0; }
        body {
          background: var(--bg); color: var(--text);
          font: 15px/1.5 system-ui, -apple-system, "Segoe UI", Roboto, sans-serif;
          -webkit-text-size-adjust: 100%;
        }
        .card {
          max-width: 420px; margin: 12vh auto 0; padding: 32px 24px; text-align: center;
          background: var(--surface); border: 1px solid var(--line); border-radius: 16px;
        }
        @media (max-width: 480px) { .card { margin: 8vh 16px 0; } }
        .card h1 { font-size: 22px; margin: 16px 0 8px; }
        .card p { margin: 8px 0; }
        .small { color: var(--dim); font-size: 13px; }
        .mark {
          width: 44px; height: 44px; margin: 0 auto; border-radius: 12px;
          background: var(--accent); color: var(--accent-text);
          display: flex; align-items: center; justify-content: center; font-weight: 700; font-size: 20px;
        }
        button {
          font: inherit; border: 0; border-radius: 10px; padding: 10px 18px; cursor: pointer;
          background: var(--accent); color: var(--accent-text); font-weight: 600;
        }
        button:disabled { opacity: .5; cursor: default; }
        button.secondary { background: var(--host); color: var(--text); }
        .card button { margin-top: 16px; width: 100%; padding: 12px; }
        .error { color: var(--error); min-height: 1.5em; }
        .chat { display: flex; flex-direction: column; height: 100%; max-width: 760px; margin: 0 auto; }
        header {
          display: flex; align-items: center; gap: 12px; padding: 12px 16px;
          padding-top: max(12px, env(safe-area-inset-top));
          border-bottom: 1px solid var(--line); background: var(--surface);
        }
        .small-mark { width: 32px; height: 32px; margin: 0; font-size: 15px; border-radius: 9px; flex: none; }
        .titles { flex: 1; min-width: 0; }
        .chat-name { font-weight: 600; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
        .who { color: var(--dim); font-size: 12px; }
        .conn { width: 9px; height: 9px; border-radius: 50%; background: var(--dim); flex: none; }
        .conn.up { background: #2e9d57; }
        .conn.down { background: var(--error); }
        .log { flex: 1; overflow-y: auto; padding: 16px; display: flex; flex-direction: column; gap: 14px; }
        .empty { margin: auto; color: var(--dim); }
        .row { display: flex; flex-direction: column; max-width: 85%; align-self: flex-start; }
        .row.you { align-self: flex-end; align-items: flex-end; }
        .label { font-size: 12px; color: var(--dim); margin: 0 4px 3px; }
        .bubble {
          padding: 9px 13px; border-radius: 14px; background: var(--surface); border: 1px solid var(--line);
          overflow-wrap: anywhere; min-width: 0; max-width: 100%;
        }
        .row.you .bubble { background: var(--you); color: #fff; border-color: transparent; }
        .row.host .bubble { background: var(--host); }
        .row.guest .bubble { background: var(--guest); }
        .row.pending { opacity: .6; }
        .bubble p { margin: 0 0 8px; }
        .bubble p:last-child, .bubble ul:last-child, .bubble ol:last-child, .bubble pre:last-child { margin-bottom: 0; }
        .bubble .heading { font-weight: 700; }
        .bubble ul, .bubble ol { margin: 0 0 8px; padding-left: 22px; }
        .bubble pre { background: var(--code); color: var(--text); padding: 10px; border-radius: 8px; overflow-x: auto; margin: 0 0 8px; }
        .bubble code { font: 13px/1.45 ui-monospace, "Cascadia Code", Consolas, monospace; }
        .bubble :not(pre) > code { background: var(--code); color: var(--text); padding: 1px 5px; border-radius: 5px; }
        .bubble a { color: inherit; }
        .typing { display: flex; gap: 4px; padding: 13px 15px; }
        .typing span { width: 7px; height: 7px; border-radius: 50%; background: var(--dim); animation: blink 1.2s infinite; }
        .typing span:nth-child(2) { animation-delay: .2s; }
        .typing span:nth-child(3) { animation-delay: .4s; }
        @keyframes blink { 0%, 80%, 100% { opacity: .25; } 40% { opacity: 1; } }
        .notice { margin: 0 16px 8px; padding: 8px 12px; border-radius: 10px; background: var(--host); color: var(--error); font-size: 13px; }
        footer {
          display: flex; gap: 8px; align-items: flex-end; padding: 10px 16px;
          padding-bottom: max(10px, env(safe-area-inset-bottom));
          border-top: 1px solid var(--line); background: var(--surface);
        }
        textarea {
          flex: 1; min-width: 0; resize: none; font: inherit; color: var(--text); background: var(--bg);
          border: 1px solid var(--line); border-radius: 10px; padding: 9px 12px; max-height: 180px;
        }
        textarea:focus { outline: 2px solid var(--accent); outline-offset: -1px; }
        """;
}
