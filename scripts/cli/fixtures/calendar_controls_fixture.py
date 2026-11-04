"""Native recurrence, periodic observation and active-run cancellation checks."""
import json
import re
import sqlite3
import threading
import time
from contextlib import closing

WATCH = 'Native periodic observation probe'
SLOW = 'Native calendar streaming stop probe'


class CalendarControlsScenario:
    def __init__(self):
        self.started = threading.Event()
        self.disconnected = threading.Event()
        self.finished = threading.Event()
        self.observation_results = []
        self.readback = None

    @staticmethod
    def latest(request):
        return next((str(message.get('content', '')) for message in reversed(request['messages']) if message['role'] == 'user'), '')

    def reply(self, request):
        latest = self.latest(request)
        if WATCH not in latest:
            return None
        task = re.search(r'Calendar task ID: ([0-9a-f-]+)', latest)
        assert task, 'Periodic request must identify its exact calendar task'
        identity = 'native-observation-' + task.group(1)
        completed = {message.get('tool_call_id'): message.get('content') for message in request['messages'] if message['role'] == 'tool'}
        if identity in completed:
            self.observation_results.append(completed[identity])
            return 'Native periodic observation recorded.'
        return [{'id': identity, 'type': 'function', 'function': {
            'name': 'calendar_control', 'arguments': json.dumps({
                'operation': 'update', 'taskId': task.group(1),
                'lastObservation': 'Native observed state α 😀'})}}]

    def stream_if_requested(self, handler, request):
        if SLOW not in self.latest(request):
            return False
        handler.send_response(200)
        handler.send_header('Content-Type', 'text/event-stream')
        handler.send_header('Connection', 'close')
        handler.end_headers()
        self.started.set()
        try:
            # A bounded active response, rather than sleeping before headers:
            # cancellation must close the actual in-flight HTTP stream.
            for _ in range(1200):
                event = {'choices': [{'delta': {'content': 'Native active stream. '}, 'finish_reason': None}]}
                handler.wfile.write(('data: ' + json.dumps(event) + '\n\n').encode())
                handler.wfile.flush()
                time.sleep(.05)
        except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError):
            self.disconnected.set()
        finally:
            self.finished.set()
        return True


def exercise_calendar_controls(terminal, server, check, profile, workspace, completion='Windows fixture complete.'):
    database = profile / 'configcli.db'
    folder = workspace / 'Native calendar controls α 😀'
    folder.mkdir()
    sentinel = folder / 'keep.txt'
    sentinel.write_text('Calendar control actions preserve project files.', encoding='utf-8')
    initial_requests = len(server.requests)

    def rows(sql, parameters=()):
        with closing(sqlite3.connect(database)) as connection:
            return connection.execute(sql, parameters).fetchall()

    def action(index):
        terminal.focus_button('Actions'); terminal.send(b'\r'); terminal.wait_for('Local calendar — Actions')
        terminal.send(b'\x1b[B' * index); terminal.settle(.2); terminal.send(b'\r')
        terminal.until(lambda: 'Local calendar — Actions' not in terminal.text(), 'Calendar control menu closes')

    def page_action(page, index):
        terminal.focus_button('Actions'); terminal.send(b'\r'); terminal.wait_for(page + ' — Actions')
        terminal.send(b'\x1b[B' * index); terminal.settle(.2); terminal.send(b'\r')
        terminal.until(lambda: page + ' — Actions' not in terminal.text(), 'Calendar workspace menu closes')

    def prompt(label, value):
        terminal.wait_for(label)
        if value: terminal.send(value)
        terminal.settle(.2); terminal.focus_button('OK'); terminal.send(b'\r')
        terminal.until(lambda: label not in terminal.text(), 'Calendar control prompt closes')

    def choose(title, index):
        terminal.wait_for(title); terminal.send(b'\x1b[H'); terminal.settle(.2)
        terminal.send(b'\x1b[B' * index); terminal.settle(.2)
        terminal.focus_button('Select'); terminal.send(b'\r')
        terminal.until(lambda: title not in terminal.text(), 'Calendar control choice closes')

    def confirm(title, button):
        terminal.wait_for(title); terminal.focus_button(button); terminal.send(b'\r')
        terminal.until(lambda: title not in terminal.text(), 'Calendar control confirmation closes')

    terminal.wait_for('Model: fixture'); terminal.navigate(5, '[ Actions ]')
    page_action('Projects', 0); prompt('Existing project folder:', str(folder))
    terminal.until(lambda: len(rows('SELECT Id FROM Projects WHERE Path=?', (str(folder),))) == 1, 'Calendar control project registers')
    project = rows('SELECT Id FROM Projects WHERE Path=?', (str(folder),))[0][0]
    page_action('Projects', 1); prompt('New chat name:', 'Native calendar controls chat α 😀')
    terminal.until(lambda: len(rows('SELECT StateFilePath FROM Threads WHERE ProjectId=?', (project,))) == 1, 'Calendar control source saves')
    source = rows('SELECT StateFilePath FROM Threads WHERE ProjectId=?', (project,))[0][0]
    page_action('Chats', 0); terminal.wait_for('Model:')
    terminal.navigate(3, '[ Actions ]')

    def new_schedule(title, instructions, kind, start_date='2099-01-02'):
        action(0); prompt('Existing local chat id or exact name:', source)
        prompt('Schedule title:', title); prompt('Instructions for the assistant:', instructions)
        choose('Schedule kind', kind)
        if kind == 2:
            prompt('Check interval in minutes:', '60')
        else:
            prompt('Start date YYYY-MM-DD:', start_date); prompt('Time HH:mm:', '09:30'); prompt('Timezone id', 'UTC')
        if kind == 1:
            choose('Repeat unit', 2); prompt('Repeat interval (positive integer):', '2')
        confirm('Save schedule', 'Save')
        terminal.until(lambda: len(rows('SELECT Id FROM CalendarTasks WHERE Title=?', (title,))) == 1, 'Calendar control schedule saves')
        return rows('SELECT Id FROM CalendarTasks WHERE Title=?', (title,))[0][0]

    recurring = new_schedule('Native repeating controls', 'Native recurring work', 1)
    check('native repeating editor saves the exact daily interval and UTC deadline',
          rows('SELECT Recurrence,RecurrenceInterval,NextRunAt FROM CalendarTasks WHERE Id=?', (recurring,))[0][:2] == ('Daily', 2)
          and rows('SELECT NextRunAt FROM CalendarTasks WHERE Id=?', (recurring,))[0][0].startswith('2099-01-02T09:30'))
    action(9); confirm('Skip next run', 'Cancel')
    check('native declined Skip preserves deadline and creates no run', rows('SELECT Id FROM CalendarRuns WHERE TaskId=?', (recurring,)) == [])
    action(9); confirm('Skip next run', 'Skip')
    terminal.until(lambda: rows('SELECT NextRunAt FROM CalendarTasks WHERE Id=?', (recurring,))[0][0].startswith('2099-01-04T09:30'), 'Recurring skip advances by its two-day cadence')
    check('native Skip records the selected occurrence and retains the series',
          rows('SELECT Outcome FROM CalendarRuns WHERE TaskId=?', (recurring,)) == [('Skipped',)]
          and rows('SELECT Status FROM CalendarTasks WHERE Id=?', (recurring,)) == [('Pending',)])
    action(10); choose('Complete recurring schedule', 0); prompt('Occurrence YYYY-MM-DD:', '2099-01-04')
    confirm('Complete schedule', 'Complete')
    terminal.until(lambda: rows('SELECT NextRunAt FROM CalendarTasks WHERE Id=?', (recurring,))[0][0].startswith('2099-01-06T09:30'), 'Completed occurrence is removed from pending execution')
    check('native Complete occurrence advances without executing an already completed date',
          rows('SELECT OccurrenceDate,Status FROM CalendarTaskOccurrences WHERE TaskId=?', (recurring,)) == [('2099-01-04', 'Completed')]
          and len(server.requests) == initial_requests)
    action(10); choose('Complete recurring schedule', 1); confirm('Complete schedule', 'Cancel')
    check('native declined whole-series completion preserves the recurring entry', rows('SELECT Status FROM CalendarTasks WHERE Id=?', (recurring,)) == [('Pending',)])
    action(10); choose('Complete recurring schedule', 1); confirm('Complete schedule', 'Complete')
    terminal.until(lambda: rows('SELECT Status FROM CalendarTasks WHERE Id=?', (recurring,)) == [('Completed',)], 'Whole series completes')
    check('native whole-series completion retains occurrence and skipped-run history', len(rows('SELECT Id FROM CalendarRuns WHERE TaskId=?', (recurring,))) == 1)

    expired = new_schedule('Native expired resume', 'Do not run after the series ends.', 1, '2000-01-01')
    action(8)
    terminal.until(lambda: rows('SELECT Status FROM CalendarTasks WHERE Id=?', (expired,)) == [('Paused',)], 'Expiry fixture pauses before editing')
    expiry_patch = workspace / 'calendar-expired-end.json'
    expiry_patch.write_text(json.dumps({'endMode': 'date', 'endDate': '2000-01-02'}), encoding='utf-8')
    action(3); prompt('Calendar draft JSON patch file:', str(expiry_patch)); confirm('Apply schedule patch', 'Save')
    terminal.until(lambda: rows('SELECT EndDate FROM CalendarTasks WHERE Id=?', (expired,)) == [('2000-01-02',)], 'Past series end saves while paused')
    action(8)
    terminal.until(lambda: rows('SELECT Status,NextRunAt FROM CalendarTasks WHERE Id=?', (expired,)) == [('Completed', None)], 'Resuming an expired series completes it')
    check('native Resume completes an expired series without creating a run or model request',
          rows('SELECT Id FROM CalendarRuns WHERE TaskId=?', (expired,)) == [] and len(server.requests) == initial_requests)

    watch = new_schedule('Native check controls', WATCH, 2)
    action(2); prompt('New check interval in minutes:', '120')
    terminal.until(lambda: rows('SELECT IntervalMinutes FROM CalendarTasks WHERE Id=?', (watch,)) == [(120,)], 'Periodic interval edits persist')
    patch = workspace / 'calendar-check-end.json'
    patch.write_text(json.dumps({'endMode': 'count', 'endCount': 1, 'notify': 'all'}), encoding='utf-8')
    action(3); prompt('Calendar draft JSON patch file:', str(patch)); confirm('Apply schedule patch', 'Save')
    check('native Check editor and reviewed patch retain the target and finite run limit',
          rows('SELECT IsWatch,IntervalMinutes,EndAfter,SourceSessionId FROM CalendarTasks WHERE Id=?', (watch,)) == [(1, 120, 1, source)])
    action(13); confirm('Run schedule now', 'Run now')
    terminal.until(lambda: rows('SELECT Outcome FROM CalendarRuns WHERE TaskId=?', (watch,)) == [('Succeeded',)], 'Periodic tool-driven check succeeds')
    terminal.until(lambda: rows('SELECT ClaimedRunId FROM CalendarTasks WHERE Id=?', (watch,)) == [(None,)], 'Periodic check releases its claim')
    check('native periodic model tool persists its observation and completes at the run limit',
          rows('SELECT LastObservation,RunCount,Status FROM CalendarTasks WHERE Id=?', (watch,)) == [('Native observed state α 😀', 1, 'Completed')]
          and len(server.calendar_controls_scenario.observation_results) == 1)
    check('native finite periodic check sends exactly one configured local inbox alert',
          rows('SELECT COUNT(*) FROM Inbox WHERE SourceTaskId=? AND SourceSessionId=?', (watch, source)) == [(1,)])

    def source_state():
        return json.loads(rows('SELECT State FROM ConversationState WHERE Id=?', (source,))[0][0])

    watch_messages = source_state()['messages']
    watch_revision = rows('SELECT Revision FROM ConversationState WHERE Id=?', (source,))[0][0]
    terminal.navigate(0, 'Model:')
    terminal.focus_button('Perm: ASK'); terminal.send(b'\r'); terminal.wait_for('Perm: FULL')
    terminal.until(lambda: source_state().get('fullPermissionMode') is True, 'Permission mode saves after the owned periodic run')
    check('native permission toggle after scheduled work retains all scheduled messages',
          source_state()['messages'] == watch_messages
          and rows('SELECT Revision FROM ConversationState WHERE Id=?', (source,))[0][0] > watch_revision)
    terminal.navigate(3, '[ Actions ]')

    slow = new_schedule('Native stopping controls', SLOW, 0)
    before_stop = len(server.requests)
    action(13); confirm('Run schedule now', 'Run now')
    terminal.until(server.calendar_controls_scenario.started.is_set, 'Owned calendar response starts streaming')
    terminal.wait_for('[RUNNING]')
    action(14)
    terminal.until(lambda: rows('SELECT Outcome FROM CalendarRuns WHERE TaskId=?', (slow,)) == [('Stopped',)], 'Stop run records an explicit stopped outcome')
    terminal.until(lambda: rows('SELECT Status,ClaimedRunId FROM CalendarTasks WHERE Id=?', (slow,)) == [('Paused', None)], 'Stopped schedule pauses and releases ownership')
    terminal.until(server.calendar_controls_scenario.disconnected.is_set, 'Stop run closes the actual provider stream')
    check('native Stop run closes the stream, pauses retry and records exactly one stopped run', len(server.requests) == before_stop + 1)
    check('native stopped run is not reported as success or failure notification', rows('SELECT Id FROM Inbox WHERE SourceTaskId=?', (slow,)) == [])
    action(5); terminal.wait_for('Run history'); terminal.wait_for('Stopped')
    terminal.capture('calendar-stopped-run-history'); terminal.focus_button('Close'); terminal.send(b'\r')
    terminal.navigate(0, 'Model:')
    stopped_messages = source_state()['messages']
    stopped_revision = rows('SELECT Revision FROM ConversationState WHERE Id=?', (source,))[0][0]
    terminal.navigate(14, 'Select model (Enter picks, Esc closes)')
    # Profiles also include the default local endpoint. Select the
    # advertised synthetic provider explicitly instead of accepting the first row.
    terminal.wait_for('fixture — ')
    terminal.send(b'\x1b[H'); terminal.settle(.2)
    for _ in range(20):
        display = terminal.screen.display
        top = next(y for y, row in enumerate(display) if 'Select model (Enter picks' in row)
        bottom = next(y for y, row in enumerate(display) if '[ Select ]' in row and '[ Cancel ]' in row)
        matches = [(y, row.index('fixture — ')) for y, row in enumerate(display)
                   if top < y < bottom and 'fixture — ' in row]
        assert len(matches) == 1, 'Expected one synthetic calendar model'
        y, x = matches[0]
        if terminal.screen.buffer[y][x].bg == '7c3aed':
            break
        terminal.send(b'\x1b[B'); terminal.settle(.2)
    else:
        raise AssertionError('Synthetic calendar model was not reachable with arrows')
    terminal.focus_button('Select'); terminal.send(b'\r')
    terminal.until(lambda: 'Select model (Enter picks' not in terminal.text(), 'Post-schedule model picker closes')
    terminal.until(lambda: rows('SELECT Revision FROM ConversationState WHERE Id=?', (source,))[0][0] > stopped_revision,
                   'Model selection saves without reopening the scheduled source chat')
    check('native model selection after a stopped schedule retains history and permission mode',
          source_state()['messages'] == stopped_messages and source_state().get('fullPermissionMode') is True
          and source_state().get('selectedProviderKey') == 'fixture')
    terminal.ready_composer()
    probe = 'Native after calendar stop verification'
    terminal.send(probe); terminal.wait_for(probe); terminal.send(b'\r')
    terminal.until(lambda: len(server.requests) == before_stop + 2, 'Post-stop source turn reaches the loopback provider')
    terminal.wait_for(completion)
    terminal.until(lambda: probe in rows('SELECT State FROM ConversationState WHERE Id=?', (source,))[0][0], 'Source chat remains usable after calendar stop')
    terminal.until(lambda: 'Turn running' not in terminal.text(), 'Post-stop source turn finishes')
    check('native stopping a schedule preserves the source conversation, folder and files',
          json.loads(rows('SELECT State FROM ConversationState WHERE Id=?', (source,))[0][0])['directory'] == str(folder) and sentinel.is_file())
    server.calendar_controls_scenario.readback = {
        'tasks': rows('SELECT Id,Status,IsWatch,RunCount,NextRunAt,ClaimedRunId,LastObservation FROM CalendarTasks'),
        'runs': rows('SELECT TaskId,Outcome,Summary FROM CalendarRuns'),
        'occurrences': rows('SELECT TaskId,OccurrenceDate,Status FROM CalendarTaskOccurrences')}
    terminal.capture('calendar-controls-complete')
    status = terminal.close()
    check('native extended calendar session quits normally', (terminal.status if status is None else status) == 0)
