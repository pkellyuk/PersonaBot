"""Native SGR pointer input through the owned terminal transport, not FakeDriver."""
import re


def exercise_pointer(terminal, server, check):
    requests = len(server.requests)

    def click(x, y):
        # SGR coordinates are one-based; explicit press and release are required.
        terminal.send(f'\x1b[<0;{x + 1};{y + 1}M\x1b[<0;{x + 1};{y + 1}m')
        terminal.settle()

    def button(label):
        terminal.settle()
        pattern = re.compile(r'\[\s*[<◦]?\s*' + re.escape(label) + r'\s*[>◦]?\s*\]')
        matches = [(match.start() + match.group().index(label), y)
                   for y, row in enumerate(terminal.screen.display) for match in pattern.finditer(row)]
        assert len(matches) == 1, 'Expected one pointer target: ' + label
        click(*matches[0])

    button('Menu')
    terminal.wait_for('Automaton — Menu')
    check('native SGR pointer opens the main menu')
    terminal.capture('pointer-menu')

    # The menu overlays, rather than replaces, the search control. A click on
    # its visible background followed by typing must stay owned by the modal.
    y = next(y for y, row in enumerate(terminal.screen.display) if 'Find:' in row)
    x = terminal.screen.display[y].index('Find:') + 6
    click(x, y)
    terminal.send('z'); terminal.settle()
    check('native outside-modal click cannot edit the background tree search',
          'Automaton — Menu' in terminal.text() and terminal.search() == '')
    button('Close')
    terminal.until(lambda: 'Automaton — Menu' not in terminal.text(), 'Pointer closes main menu')
    check('native SGR pointer closes the main menu')

    click(x, y); terminal.send('pointer')
    terminal.until(lambda: terminal.search() == 'pointer', 'Pointer focuses tree search')
    terminal.send(b'\x1b')
    terminal.until(lambda: terminal.search() == '', 'Pointer-focused search clears')
    check('native pointer restores editable background search after modal close')
    terminal.capture('pointer-search-restored')

    button('Files'); terminal.wait_for('┌ Attachments ')
    check('native SGR pointer opens chat attachments')
    terminal.capture('pointer-attachments')
    button('Close')
    terminal.until(lambda: '┌ Attachments ' not in terminal.text(), 'Pointer closes attachments')
    check('native pointer attachment controls preserve the chat without model requests',
          'Windows fixture complete.' in terminal.text() and len(server.requests) == requests)
