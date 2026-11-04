"""Native local model selection with synthetic providers and saved-state checks."""
import json
import sqlite3
from contextlib import closing
from menu_navigation import navigate_menu


def exercise_models(open_terminal, server, check, profile, original_model='conpty-model'):
    def saved():
        with closing(sqlite3.connect(profile / 'configcli.db')) as connection:
            row = connection.execute("SELECT State FROM ConversationState WHERE Id='desktop_default'").fetchone()
            return json.loads(row[0]) if row else {}

    def defaults():
        with closing(sqlite3.connect(profile / 'configcli.db')) as connection:
            return connection.execute("SELECT Value FROM Config WHERE Key='app_config'").fetchone()

    original_defaults = defaults()
    assert original_defaults is not None, 'Expected saved application configuration'
    count = len(server.requests)
    terminal = None
    try:
        terminal = open_terminal()
        terminal.wait_for('Model: fixture')
        navigate_menu(terminal, 'Choose chat model', 'Select model (Enter picks, Esc closes)')
        terminal.send(b'\x1b')
        terminal.until(lambda: 'Select model (Enter picks' not in terminal.text(), 'Model picker cancels')
        check('native model picker Cancel preserves the chat model and makes no request',
              saved().get('selectedProviderKey') != 'zfixture' and len(server.requests) == count)

        navigate_menu(terminal, 'Choose chat model', 'Select model (Enter picks, Esc closes)')
        terminal.wait_for('zfixture — alternate-model')
        terminal.send(b'\x1b[H'); terminal.settle(.2)
        for _ in range(20):
            matches = [(y, row.index('zfixture — alternate-model')) for y, row in enumerate(terminal.screen.display)
                       if 'zfixture — alternate-model' in row]
            assert len(matches) == 1, 'Expected one advertised alternate model'
            y, x = matches[0]
            if terminal.screen.buffer[y][x].bg == '7c3aed':
                break
            terminal.send(b'\x1b[B'); terminal.settle(.2)
        else:
            raise AssertionError('Alternate model was not reachable with arrows')
        terminal.capture('model-picker-choice')
        terminal.focus_button('Select'); terminal.send(b'\r')
        terminal.wait_for('Model: zfixture')
        terminal.until(lambda: saved().get('selectedProviderKey') == 'zfixture', 'Selected provider persists')
        check('native model picker Select saves the provider and its own model together',
              saved().get('selectedModelId') == 'alternate-model')
        terminal.ready_composer(); terminal.send('Native alternate model probe'); terminal.send(b'\r')
        terminal.until(lambda: len(server.requests) == count + 1, 'Alternate model request arrives')
        terminal.wait_for('Model request ' + str(count + 1) + ' complete.')
        terminal.until(lambda: 'Turn running' not in terminal.text(), 'Alternate model turn completes')
        check('native selected model reaches the actual loopback request', server.requests[-1]['model'] == 'alternate-model')
        check('native conversation model selection preserves configured application defaults', defaults() == original_defaults)
        terminal.capture('model-selected')
        status = terminal.close()
        check('native model selection session exits normally', (terminal.status if status is None else status) == 0)
        terminal = None

        terminal = open_terminal()
        terminal.wait_for('Model: zfixture')
        check('native restart restores the saved conversation provider and model',
              saved().get('selectedProviderKey') == 'zfixture' and saved().get('selectedModelId') == 'alternate-model'
              and len(server.requests) == count + 1)
        navigate_menu(terminal, 'Models', '[ Actions ]')
        terminal.focus_button('Actions'); terminal.send(b'\r'); terminal.wait_for('Models — Actions')
        terminal.send(b'\r')  # Use selected model, first row/provider: fixture.
        terminal.until(lambda: saved().get('selectedProviderKey') == 'fixture', 'Models page switches the saved chat')
        navigate_menu(terminal, 'Chat', 'Model: fixture')
        terminal.ready_composer(); terminal.send('Native Models page probe'); terminal.send(b'\r')
        terminal.until(lambda: len(server.requests) == count + 2, 'Models page request arrives')
        terminal.wait_for('Model request ' + str(count + 2) + ' complete.')
        terminal.until(lambda: 'Turn running' not in terminal.text(), 'Models page turn completes')
        check('native Models page action restores the intended provider model without default crossover',
              server.requests[-1]['model'] == original_model and saved().get('selectedModelId') == original_model
              and defaults() == original_defaults)
        terminal.capture('models-page-selected')
        status = terminal.close()
        check('native restarted model session exits normally', (terminal.status if status is None else status) == 0)
        terminal = None
    except BaseException:
        if terminal is not None:
            terminal.capture('model-selection-failure')
        raise
    finally:
        if terminal is not None:
            terminal.close()
