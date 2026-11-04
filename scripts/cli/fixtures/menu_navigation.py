"""Drive the native navigation menu using acknowledged visible selections."""


def _highlighted(terminal):
    rows = terminal.screen.display
    top = next((y for y, row in enumerate(rows) if '┌ Automaton — Menu ' in row), None)
    if top is None:
        return None
    left = rows[top].index('┌')
    right = rows[top].find('┐', left)
    if right < 0:
        return None  # A VT redraw may have delivered only part of the frame.
    for y in range(top + 1, len(rows)):
        if rows[y][left] == '└':
            break
        text = rows[y][left + 1:right].strip()
        if text and terminal.screen.buffer[y][left + 1].bg == '7c3aed':
            return y, text
    return None


def _open(terminal):
    terminal.focus_button('Menu')
    terminal.send(b'\r')
    terminal.wait_for('Automaton — Menu')
    terminal.until(lambda: _highlighted(terminal) is not None, 'Navigation list has visible focus')


def _down(terminal):
    before = _highlighted(terminal)
    assert before is not None, 'Navigation menu closed before selection'
    terminal.send(b'\x1b[B')
    def moved():
        after = _highlighted(terminal)
        return after is not None and after != before
    terminal.until(moved, 'Navigation arrow receives a visible acknowledgement')


def _activate(terminal, label, expected):
    terminal.settle(.1)
    def selected():
        current = _highlighted(terminal)
        return current is not None and current[1] == label
    terminal.until(selected, 'Navigation selection remains visible before activation')
    terminal.send(b'\r')
    terminal.wait_for(expected)
    terminal.until(lambda: 'Automaton — Menu' not in terminal.text(), 'Navigation menu closes')


def navigate_menu(terminal, label, expected):
    _open(terminal)
    for _ in range(40):
        current = _highlighted(terminal)
        assert current is not None, 'Navigation menu closed before selection'
        if current[1] == label:
            _activate(terminal, label, expected)
            return
        _down(terminal)
    raise AssertionError('Navigation choice is not reachable: ' + label)


def navigate_menu_index(terminal, index, expected):
    assert 0 <= index < 40
    _open(terminal)
    for _ in range(index):
        _down(terminal)
    current = _highlighted(terminal)
    assert current is not None, 'Navigation menu closed before activation'
    _activate(terminal, current[1], expected)
