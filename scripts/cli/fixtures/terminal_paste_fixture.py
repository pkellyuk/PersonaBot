"""Emulator paste delivery to native CLI; synthetic provider, no OS clipboard."""


def exercise_terminal_paste(terminal, server, check):
    count = len(server.requests)
    terminal.ready_composer()
    terminal.settle()
    enabled = terminal.raw.rfind(b'\x1b[?2004h') > terminal.raw.rfind(b'\x1b[?2004l')
    first = 'Terminal pasted first α 😀'
    second = 'Terminal pasted second n s q'
    # Windows Terminal normalizes multiline paste to CR. It adds these markers
    # only when the app requests bracketed paste. Model the observed mode.
    content = (first + '\r' + second).encode()
    terminal.send(b'\x1b[200~' + content + b'\x1b[201~' if enabled else content)
    terminal.wait_for(second)
    terminal.settle(1)
    terminal.capture('terminal-paste-draft')
    check('native emulator multiline paste stays in the draft until explicit Send', len(server.requests) == count)
    check('native CLI requests bracketed paste', enabled)
    terminal.focus_button('Send'); terminal.send(b'\r')
    terminal.until(lambda: len(server.requests) == count + 1, 'Explicit Send submits one pasted message')
    check('native emulator paste preserves exact normalized multiline text',
          any(item.get('role') == 'user' and item.get('content') == first + '\n' + second
              for item in server.requests[-1]['messages']))
    terminal.wait_for(f'Paste request {count + 1} complete.')
    terminal.capture('terminal-paste-sent')
