"""Scripted, loopback-only model replies for the native runtime-widget probe."""
import json

CREATE = 'Native widget create probe'
VERIFY = 'Native widget verify probe'
FIELD_TEXT = 'Native edit α 😀'
AREA_TEXT = 'Area edit α 😀'


def tool(identity, name, arguments):
    return {'id': identity, 'type': 'function', 'function': {'name': name, 'arguments': json.dumps(arguments)}}


def find_tree(content):
    if isinstance(content, str):
        try:
            return find_tree(json.loads(content))
        except (ValueError, TypeError):
            return None
    if isinstance(content, dict):
        if isinstance(content.get('widgets'), list):
            return content
        for value in content.values():
            found = find_tree(value)
            if found is not None:
                return found
    if isinstance(content, list):
        for value in content:
            found = find_tree(value)
            if found is not None:
                return found
    return None


class WidgetScenario:
    def __init__(self):
        self.snapshot = None
        self.empty_snapshot = None

    def reply(self, request):
        users = [str(message.get('content', '')) for message in request['messages'] if message['role'] == 'user']
        latest = users[-1] if users else ''
        completed = {message.get('tool_call_id'): message.get('content') for message in request['messages'] if message['role'] == 'tool'}
        if CREATE in latest:
            definitions = [
                ('native-check', 'checkbox', 'Widget choice', 1, 1),
                ('native-field', 'textfield', '', 1, 3),
                ('native-area', 'textarea', '', 1, 5),
                ('native-marker', 'label', 'Widget fixture', 1, 0),
            ]
            for index, (identity, kind, text, x, y) in enumerate(definitions):
                call = 'native-create-' + str(index)
                if call not in completed:
                    return [tool(call, 'ui_widget_create', {'id': identity, 'type': kind, 'text': text,
                                 'x': x, 'y': y, 'width': 24, 'height': 3 if kind == 'textarea' else 1})]
            return 'Native widgets ready.'
        if VERIFY in latest:
            updates = [
                tool('native-update-check', 'ui_widget_update', {'id': 'native-check', 'text': 'Widget changed'}),
                tool('native-update-field', 'ui_widget_update', {'id': 'native-field', 'width': 22}),
                tool('native-update-area', 'ui_widget_update', {'id': 'native-area', 'isReadOnly': True}),
            ]
            pending = [call for call in updates if call['id'] not in completed]
            if pending:
                return pending
            if 'native-tree' not in completed:
                return [tool('native-tree', 'ui_tree_get', {})]
            self.snapshot = find_tree(completed['native-tree'])
            removals = [tool('native-remove-' + suffix, 'ui_widget_remove', {'id': 'native-' + suffix})
                        for suffix in ['check', 'field', 'area', 'marker']]
            pending = [call for call in removals if call['id'] not in completed]
            if pending:
                return pending
            if 'native-empty-tree' not in completed:
                return [tool('native-empty-tree', 'ui_tree_get', {})]
            self.empty_snapshot = find_tree(completed['native-empty-tree'])
            return 'Native widgets verified.'
        return None


def exercise_widgets(terminal, server, check):
    """Run the same keyboard/tool contract against either native transport."""
    terminal.wait_for('Model: fixture')
    terminal.focus_button('Perm: ASK'); terminal.send(b'\r'); terminal.wait_for('Perm: FULL')
    terminal.ready_composer(); terminal.send(CREATE); terminal.wait_for(CREATE); terminal.send(b'\r')
    terminal.wait_for('Native widgets ready.')
    terminal.until(lambda: 'Turn running' not in terminal.text(), 'Widget creation turn completes')
    terminal.wait_for('Widget fixture')
    terminal.capture('widgets-created')
    check('native actual tool calls create editable runtime widgets')
    request_count = len(server.requests)
    terminal.focus_checkbox('Widget choice'); terminal.send(b'\r')
    terminal.wait_for('√ Widget choice')
    check('native Enter visibly checks a runtime checkbox without submitting chat', len(server.requests) == request_count)
    terminal.send(b'\t'); terminal.settle(); terminal.send(FIELD_TEXT); terminal.wait_for(FIELD_TEXT)
    terminal.send(b'\t'); terminal.settle(); terminal.send(AREA_TEXT); terminal.wait_for(AREA_TEXT)
    terminal.capture('widgets-user-edited')
    check('native Tab and Unicode typing edit widget fields without sending a model request', len(server.requests) == request_count)
    terminal.ready_composer(); terminal.send(VERIFY); terminal.wait_for(VERIFY); terminal.send(b'\r')
    terminal.wait_for('Native widgets verified.')
    terminal.until(lambda: 'Turn running' not in terminal.text(), 'Widget verification turn completes')
    snapshot = server.widget_scenario.snapshot
    assert snapshot is not None, 'Model did not receive a widget tree response'
    widgets = {widget['id']: widget for widget in snapshot['widgets']}
    check('native widget tool readback retains checked state and its exact new event',
          widgets['native-check']['isChecked'] and widgets['native-check']['lastEvent'] == 'checked'
          and widgets['native-check']['eventCount'] == 1)
    check('native sparse widget updates preserve user edits and apply requested properties',
          widgets['native-field']['text'] == FIELD_TEXT and widgets['native-field']['width'] == 22
          and widgets['native-area']['text'] == AREA_TEXT and widgets['native-area']['isReadOnly'])
    check('native widget removal is confirmed through an empty tool tree', server.widget_scenario.empty_snapshot == {'widgets': []})
    terminal.capture('widgets-removed')
    status = terminal.close()
    check('native widget conversation quits normally', (terminal.status if status is None else status) == 0)
