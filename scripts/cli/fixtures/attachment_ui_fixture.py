"""Native Files-button acceptance; synthetic files and loopback provider only."""
import json


def exercise_attachment_ui(terminal, server, check, workspace, completion):
    count = len(server.requests)
    first = workspace / 'Native attachment α 😀.txt'
    second = workspace / 'Native second attachment.txt'
    first.write_text('OLD_ATTACHMENT_CONTENT', encoding='utf-8')
    second.write_text('SECOND_ATTACHMENT_CONTENT', encoding='utf-8')

    def open_files():
        terminal.focus_button('Files'); terminal.send(b'\r')
        terminal.wait_for('Local file path:')
        terminal.wait_for('Changes update this draft.')

    def add(path):
        terminal.send(str(path)); terminal.focus_button('Add'); terminal.send(b'\r')
        terminal.wait_for('Added to this draft.')

    terminal.wait_for('Model: fixture')
    open_files()
    terminal.send('missing-native-attachment.txt'); terminal.send(b'\r')
    terminal.wait_for('Choose an existing regular file.')
    check('native Files dialog validates Enter without sending model input', len(server.requests) == count)
    terminal.send(b'\x1b'); terminal.until(lambda: 'Local file path:' not in terminal.text(), 'Files Escape closes')
    open_files(); add(first); terminal.wait_for('Native attachment α 😀.txt')
    add(second); terminal.wait_for('Native second attachment.txt')
    terminal.capture('attachment-ui-draft')
    check('native Files dialog adds Unicode paths through reachable controls', len(server.requests) == count)
    # Add returns to the path field; Tab reaches Add then the pending-file list.
    for _ in range(2):
        if hasattr(terminal, 'navigate_once'): terminal.navigate_once()
        else: terminal.send(b'\t'); terminal.settle(.2)
    terminal.send(b'\x1b[B'); terminal.settle(.2)
    terminal.focus_button('Remove'); terminal.send(b'\r')
    terminal.wait_for('Removed from this draft.')
    terminal.until(lambda: 'Native second attachment.txt' not in terminal.text(), 'Selected draft file disappears')
    check('native Files Remove preserves the other draft attachment', 'Native attachment α 😀.txt' in terminal.text())
    terminal.focus_button('Clear'); terminal.send(b'\r'); terminal.wait_for('Draft files cleared.')
    terminal.until(lambda: 'Native attachment α 😀.txt' not in terminal.text(), 'Draft file list clears')
    terminal.focus_button('Close'); terminal.send(b'\r')
    terminal.until(lambda: 'Local file path:' not in terminal.text(), 'Files Close returns to chat')
    open_files(); add(first)
    terminal.focus_button('Close'); terminal.send(b'\r')
    terminal.until(lambda: 'Local file path:' not in terminal.text(), 'Attached draft returns to chat')
    terminal.wait_for('Files (1)')
    first.write_text('SEND_TIME_ATTACHMENT_MARKER α 😀', encoding='utf-8')
    terminal.ready_composer(); terminal.send('Native attachment UI send-time verification'); terminal.send(b'\r')
    terminal.until(lambda: len(server.requests) == count + 1, 'Attachment submit reaches the loopback provider')
    terminal.wait_for(completion)
    terminal.until(lambda: 'Turn running' not in terminal.text(), 'Attachment turn completes')
    payload = json.dumps(server.requests[-1]['messages'], ensure_ascii=False)
    check('native attachment send reads current file content only when submitted',
          'SEND_TIME_ATTACHMENT_MARKER α 😀' in payload and 'OLD_ATTACHMENT_CONTENT' not in payload
          and 'SECOND_ATTACHMENT_CONTENT' not in payload)
    terminal.capture('attachment-ui-complete')
