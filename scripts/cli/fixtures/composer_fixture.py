"""Native multiline/selection input; no OS clipboard access."""


def exercise_composer(terminal, server, check):
    count = len(server.requests)
    terminal.ready_composer()

    def caret_in_editor():
        rows = terminal.screen.display
        model = next(y for y, row in enumerate(rows) if 'Model:' in row)
        buttons = next(y for y, row in enumerate(rows) if '[ Files ]' in row and '[ Send ]' in row)
        caret = terminal.screen.cursor
        return not caret.hidden and model < caret.y < buttons and caret.x > 28

    terminal.until(caret_in_editor, 'Multiline test caret is in the message editor')
    first = 'Native multiline first α 😀'
    second = 'Second line with navigation letters n s q'
    terminal.send(first); terminal.wait_for(first)
    terminal.send(b'\x0a'); terminal.send(second); terminal.wait_for(second)
    terminal.settle()
    first_row = next(y for y, row in enumerate(terminal.screen.display) if first in row)
    second_row = next(y for y, row in enumerate(terminal.screen.display) if second in row)
    check('native Ctrl+J inserts a newline without sending a model request',
          len(server.requests) == count and second_row > first_row)
    terminal.capture('composer-multiline-draft')
    terminal.send(b'\x01'); terminal.send('Replaced draft α 😀')
    terminal.until(lambda: first not in terminal.text() and second not in terminal.text()
                   and 'Replaced draft α 😀' in terminal.text(), 'Select-all replaces the whole multiline draft')
    check('native select-all replacement preserves Unicode and does not activate letter shortcuts', len(server.requests) == count)
    terminal.send(b'\x01'); terminal.send(first); terminal.send(b'\x0a'); terminal.send(second)
    terminal.wait_for(second)
    terminal.focus_button('Send'); terminal.send(b'\r')
    terminal.until(lambda: len(server.requests) == count + 1, 'Explicit Send submits the edited multiline draft')
    expected = first + '\n' + second
    check('native multiline Send reaches the provider exactly once with exact source text',
          any(item.get('role') == 'user' and item.get('content') == expected for item in server.requests[-1]['messages']))
    terminal.wait_for(f'Composer request {count + 1} complete.')
    terminal.until(lambda: 'Turn running' not in terminal.text(), 'Multiline turn finishes')
    terminal.capture('composer-multiline-sent')
