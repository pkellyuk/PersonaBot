"""Visible remote creation acceptance using only the synthetic paired peer."""
import json


def open_create(terminal, capture):
    terminal.focus_button('More'); terminal.send(b'\r'); terminal.wait_for('Tree — Actions')
    terminal.wait_for('New remote chat')
    # Scoped startup selects a remote thread: details, refresh, open, rename,
    # new. Send that exact navigation sequence, then acknowledge its final
    # selection. Repeated timed Down keys can overshoot on an emulated guest.
    terminal.send(b'\x1b[H' + b'\x1b[B' * 4)
    terminal.until(lambda: any('New remote chat' in row and terminal.screen.buffer[y][row.index('New remote chat')].bg == '7c3aed'
                              for y, row in enumerate(terminal.screen.display)),
                   'New remote chat is visibly selected before Enter')
    terminal.capture(capture); terminal.send(b'\r')
    terminal.wait_for('Create an empty chat on this device?')


def close_and_record(terminal, results, name):
    status = terminal.close()
    exit_code = status if status is not None else terminal.status
    forced = getattr(terminal, 'shutdown_signals', [])
    (results / (name + '.json')).write_text(json.dumps({'exitCode': exit_code, 'forcedSignals': forced}), encoding='utf-8')
    (results / (name + '.vt')).write_bytes(bytes(terminal.raw))
    return exit_code == 0 and not forced


def exercise_peer_creation(terminal, server, relay, check, results):
    count = len(server.requests)
    terminal.wait_for('Native peer transcript ready.')

    open_create(terminal, 'peer-create-first-menu')
    terminal.capture('peer-create-confirmation')
    check('native remote creation shows the selected peer and project before sending',
          'Selected peer' in terminal.text() and 'Remote project' in terminal.text() and not relay.created_chats)
    terminal.focus_button('Cancel'); terminal.send(b'\r')
    terminal.until(lambda: 'Create an empty chat on this device?' not in terminal.text(), 'Cancelled creation dialog closes')
    check('native Cancel creates no remote chat', not relay.created_chats)
    open_create(terminal, 'peer-create-confirmed-menu')
    terminal.focus_button('Create'); terminal.send(b'\r')
    terminal.until(lambda: len(relay.created_chats) == 1, 'Selected peer creates exactly one chat')
    state = relay.created_chats[0]
    terminal.until(lambda: any(item['type'] == 'session_input' and item['body'].get('kind') == 'conversation_get'
                              and item['body'].get('stateId') == state for item in relay.messages),
                   'Confirmed new remote chat is opened')
    terminal.wait_for('Native created chat')
    # The new name can appear in the tree while the conversation switch is
    # still loading. Require the committed chat page and usable composer too.
    terminal.wait_for('Model: peer-fixture-model')
    terminal.wait_for('[ Send ]'); terminal.ready_composer()
    terminal.capture('peer-create-opened')
    check('native remote creation opens the confirmed chat without replaying a model turn',
          not relay.turns and not relay.failures and len(server.requests) == count)
    commands = [item for item in relay.messages if item['type'] == 'session_input' and item['body'].get('kind') == 'text']
    check('native remote creation sends the desktop command exactly once to its selected peer',
          len(commands) == 1 and commands[0]['targetDeviceId'] == relay.peer
          and commands[0]['body']['text'] == f'thread new {relay.project} --json')
    (results / 'peer-create-routing.json').write_text(json.dumps({'created': state, 'project': relay.project,
        'commands': commands, 'failures': relay.failures}, indent=2), encoding='utf-8')
    check('native remote creation exits normally without forced signals', close_and_record(terminal, results, 'peer-create-exit'))


def exercise_pending_creation_quit(terminal, server, relay, check, results):
    count = len(server.requests)
    before = len(relay.created_chats)
    terminal.wait_for('Native peer transcript ready.')
    open_create(terminal, 'peer-create-pending-menu'); terminal.focus_button('Create'); terminal.send(b'\r')
    terminal.until(lambda: len(relay.created_chats) == before + 1 and relay.created_chats[-1] in relay.held_created_fetches,
                   'New chat transcript request is held at the selected peer')
    terminal.capture('peer-create-pending-fetch')
    check('native pending new-chat fetch has no reply or model turn',
          relay.hold_created_fetches and not relay.turns and len(server.requests) == count)
    check('native Quit during new-chat fetch exits normally without forced signals',
          close_and_record(terminal, results, 'peer-create-pending-exit'))
    commands = [item for item in relay.messages if item['type'] == 'session_input' and item['body'].get('kind') == 'text']
    check('native pending-fetch shutdown preserves created chats without replay or other-peer traffic',
          len(commands) == len(relay.created_chats) == before + 1 and not relay.failures
          and all(item['targetDeviceId'] == relay.peer for item in commands))
    (results / 'peer-create-pending-routing.json').write_text(json.dumps({'created': relay.created_chats,
        'heldFetches': relay.held_created_fetches, 'commands': commands, 'failures': relay.failures}, indent=2), encoding='utf-8')
