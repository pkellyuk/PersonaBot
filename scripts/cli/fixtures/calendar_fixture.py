"""Native schedule execution and inbox actions using only a loopback provider."""
import json
import sqlite3
from contextlib import closing


def exercise_calendar(terminal, server, check, profile, workspace, model='conpty-model'):
    database = profile / 'configcli.db'
    folder = workspace / 'Native calendar folder α 😀'
    folder.mkdir()
    sentinel = folder / 'keep.txt'
    sentinel.write_text('Calendar actions preserve working files.', encoding='utf-8')
    request_count = len(server.requests)

    def rows(sql, parameters=()):
        with closing(sqlite3.connect(database)) as connection:
            return connection.execute(sql, parameters).fetchall()

    def action(page, index):
        terminal.focus_button('Actions'); terminal.send(b'\r'); terminal.wait_for(page + ' — Actions')
        terminal.send(b'\x1b[B' * index); terminal.settle(.2); terminal.send(b'\r')
        terminal.until(lambda: page + ' — Actions' not in terminal.text(), 'Calendar/inbox action menu closes')

    def prompt(label, value):
        terminal.wait_for(label)
        if value:
            terminal.send(value)
        terminal.settle(.2); terminal.focus_button('OK'); terminal.send(b'\r')
        terminal.until(lambda: label not in terminal.text(), 'Calendar prompt closes')

    def confirm(title, button):
        terminal.wait_for(title); terminal.focus_button(button); terminal.send(b'\r')
        terminal.until(lambda: title not in terminal.text(), 'Calendar confirmation closes')

    terminal.wait_for('Model: fixture')
    terminal.navigate(5, '[ Actions ]')
    action('Projects', 0); prompt('Existing project folder:', str(folder))
    terminal.until(lambda: len(rows('SELECT Id FROM Projects WHERE Path=?', (str(folder),))) == 1, 'Calendar project registers')
    project = rows('SELECT Id FROM Projects WHERE Path=?', (str(folder),))[0][0]
    action('Projects', 1); prompt('New chat name:', 'Native calendar chat α 😀')
    terminal.until(lambda: len(rows('SELECT StateFilePath FROM Threads WHERE ProjectId=?', (project,))) == 1, 'Calendar chat saves')
    state_id = rows('SELECT StateFilePath FROM Threads WHERE ProjectId=?', (project,))[0][0]
    action('Chats', 0); terminal.wait_for('Model:')
    terminal.navigate(14, 'Select model (Enter picks, Esc closes)')
    label = 'calendar-source — ' + model
    terminal.wait_for(label); terminal.send(b'\x1b[H'); terminal.settle(.2)
    for _ in range(20):
        matches = [(y, row.index(label)) for y, row in enumerate(terminal.screen.display)
                   if label in row and 'Model:' not in row]
        assert len(matches) == 1, 'Expected one loopback calendar model'
        y, x = matches[0]
        if terminal.screen.buffer[y][x].bg == '7c3aed':
            break
        terminal.send(b'\x1b[B'); terminal.settle(.2)
    else:
        raise AssertionError('Loopback calendar model was not reachable')
    terminal.focus_button('Select'); terminal.send(b'\r')
    def source_model_is_saved():
        state = json.loads(rows('SELECT State FROM ConversationState WHERE Id=?', (state_id,))[0][0])
        return state.get('selectedProviderKey') == 'calendar-source' and state.get('selectedModelId') == model
    terminal.until(source_model_is_saved, 'Calendar source pins the exact loopback provider and model')

    terminal.navigate(3, '[ Actions ]'); terminal.wait_for('CLI must stay running')
    action('Local calendar', 0); prompt('Existing local chat id or exact name:', state_id)
    prompt('Schedule title:', 'Native schedule α 😀')
    prompt('Instructions for the assistant:', 'Native scheduled loopback probe')
    terminal.wait_for('Schedule kind'); terminal.send(b'\r')  # Once, first choice.
    prompt('Start date YYYY-MM-DD:', '2099-01-02'); prompt('Time HH:mm:', '09:30')
    prompt('Timezone id', 'UTC'); confirm('Save schedule', 'Save')
    terminal.until(lambda: len(rows('SELECT Id FROM CalendarTasks WHERE SourceSessionId=?', (state_id,))) == 1, 'Schedule persists')
    task = rows('SELECT Id FROM CalendarTasks WHERE SourceSessionId=?', (state_id,))[0][0]
    schedule = json.loads(rows('SELECT ScheduleJson FROM CalendarTasks WHERE Id=?', (task,))[0][0])
    check('native New schedule saves explicit source chat, future date/time and UTC timezone',
          schedule['TargetSessionId'] == state_id and schedule['TimeZoneId'] == 'UTC'
          and rows('SELECT NextRunAt FROM CalendarTasks WHERE Id=?', (task,))[0][0].startswith('2099-01-02T09:30'))
    action('Local calendar', 1); prompt('New title (empty keeps current):', 'Native renamed schedule α 😀')
    prompt('New instructions (empty keeps current):', '')
    terminal.until(lambda: rows('SELECT Title FROM CalendarTasks WHERE Id=?', (task,)) == [('Native renamed schedule α 😀',)], 'Schedule edit persists')
    check('native Edit changes the title and preserves unsupplied instructions and source',
          rows('SELECT Description,SourceSessionId FROM CalendarTasks WHERE Id=?', (task,)) == [('Native scheduled loopback probe', state_id)])
    pending_run = rows('SELECT NextRunAt FROM CalendarTasks WHERE Id=?', (task,))
    action('Local calendar', 8)
    terminal.until(lambda: rows('SELECT Status FROM CalendarTasks WHERE Id=?', (task,)) == [('Paused',)], 'Schedule pauses')
    action('Local calendar', 8)
    terminal.until(lambda: rows('SELECT Status FROM CalendarTasks WHERE Id=?', (task,)) == [('Pending',)], 'Schedule resumes')
    check('native Pause and Resume preserve the schedule without executing it', len(server.requests) == request_count)
    assert rows('SELECT NextRunAt FROM CalendarTasks WHERE Id=?', (task,)) == pending_run, 'Resume moved the future one-off deadline'

    patch = workspace / 'calendar-notify-patch.json'
    patch.write_text(json.dumps({'notify': 'all'}), encoding='utf-8')
    action('Local calendar', 3); prompt('Calendar draft JSON patch file:', str(patch))
    confirm('Apply schedule patch', 'Save')
    terminal.until(lambda: json.loads(rows('SELECT ScheduleJson FROM CalendarTasks WHERE Id=?', (task,))[0][0])['NotificationPolicy'] == 'all', 'Notification policy saves')
    check('native reviewed advanced patch sets notification policy and retains chat ownership',
          rows('SELECT SourceSessionId FROM CalendarTasks WHERE Id=?', (task,)) == [(state_id,)])
    action('Local calendar', 15)  # Keep completed rows available after the run.
    action('Local calendar', 13); confirm('Run schedule now', 'Cancel')
    check('native cancelled Run now creates no run or model request',
          rows('SELECT Id FROM CalendarRuns WHERE TaskId=?', (task,)) == [] and len(server.requests) == request_count)
    action('Local calendar', 13); confirm('Run schedule now', 'Run now')
    try:
        terminal.until(lambda: len(rows("SELECT Id FROM CalendarRuns WHERE TaskId=? AND Outcome='Succeeded' AND FinishedAt IS NOT NULL", (task,))) == 1, 'Scheduled loopback turn succeeds')
    except TimeoutError as error:
        raise AssertionError(json.dumps({
            'runs': rows('SELECT Outcome,Summary FROM CalendarRuns WHERE TaskId=?', (task,)),
            'task': rows('SELECT Status,LastRunError,NextRunAt FROM CalendarTasks WHERE Id=?', (task,)),
            'modelsReceived': [request.get('model') for request in server.requests]}, ensure_ascii=False)) from error
    check('native Run now uses the saved source model and actual scheduled instructions',
          len(server.requests) == request_count + 1 and server.requests[-1]['model'] == model
          and 'Native scheduled loopback probe' in json.dumps(server.requests[-1]['messages']))
    terminal.until(lambda: rows('SELECT ClaimedRunId FROM CalendarTasks WHERE Id=?', (task,)) == [(None,)], 'Schedule releases its persisted run claim')
    check('native completed scheduled turn releases ownership and records one successful run',
          len(rows('SELECT Id FROM CalendarRuns WHERE TaskId=?', (task,))) == 1)
    action('Local calendar', 5); terminal.wait_for('Run history'); terminal.wait_for('Succeeded')
    terminal.capture('calendar-run-history'); terminal.focus_button('Close'); terminal.send(b'\r')
    terminal.until(lambda: 'Run history' not in terminal.text(), 'Run history closes')

    terminal.until(lambda: len(rows('SELECT Id FROM Inbox WHERE SourceTaskId=?', (task,))) == 1, 'Scheduled result reaches inbox')
    alert = rows('SELECT Id FROM Inbox WHERE SourceTaskId=?', (task,))[0][0]
    terminal.until(lambda: len(rows('SELECT DeviceId FROM CliInboxOrigins WHERE ItemId=?', (alert,))) == 1, 'Local alert origin is recorded')
    check('native scheduler delivers exactly one inbox alert with verified local origin and source chat',
          rows('SELECT SourceSessionId,Status FROM Inbox WHERE Id=?', (alert,)) == [(state_id, 'Unread')])
    terminal.navigate(2, '[ Actions ]'); terminal.wait_for('Native renamed schedule')
    action('Inbox', 0); terminal.wait_for('Alert and source'); terminal.capture('calendar-inbox-alert')
    terminal.focus_button('Close'); terminal.send(b'\r')
    terminal.until(lambda: 'Alert and source' not in terminal.text(), 'Inbox details close')
    action('Inbox', 2)
    terminal.until(lambda: rows('SELECT Status FROM Inbox WHERE Id=?', (alert,)) == [('Read',)], 'Alert is read')
    action('Inbox', 5); terminal.wait_for('No inbox alerts in this filter.')
    action('Inbox', 5); terminal.wait_for('Native renamed schedule')
    check('native Mark read and Unread only filtering reflect saved inbox status')
    action('Inbox', 1); terminal.wait_for('Model: calendar-source')
    check('native Open source chat returns to its configured local conversation without a new request', len(server.requests) == request_count + 1)
    probe = 'Native inbox source ownership probe'
    terminal.ready_composer(); terminal.send(probe); terminal.wait_for(probe); terminal.send(b'\r')
    terminal.until(lambda: len(server.requests) == request_count + 2, 'Source-chat verification reaches loopback model')
    terminal.until(lambda: probe in rows('SELECT State FROM ConversationState WHERE Id=?', (state_id,))[0][0], 'Opened source chat saves its own verification turn')
    terminal.until(lambda: 'Turn running' not in terminal.text(), 'Source-chat verification finishes')
    check('native inbox source navigation sends and persists only to the exact original chat',
          server.requests[-1]['model'] == model
          and json.loads(rows('SELECT State FROM ConversationState WHERE Id=?', (state_id,))[0][0])['directory'] == str(folder))
    terminal.navigate(2, '[ Actions ]'); terminal.wait_for('Native renamed schedule')
    action('Inbox', 3)
    terminal.until(lambda: rows('SELECT Status FROM Inbox WHERE Id=?', (alert,)) == [('Archived',)], 'Alert archives')
    terminal.wait_for('No inbox alerts in this filter.')
    action('Inbox', 4); terminal.wait_for('Native renamed schedule')
    check('native Archive and Include archived retain the same alert and run history',
          len(rows('SELECT Id FROM CalendarRuns WHERE TaskId=?', (task,))) == 1)

    terminal.navigate(3, '[ Actions ]'); action('Local calendar', 10)
    confirm('Complete schedule', 'Complete')
    terminal.until(lambda: rows('SELECT Status FROM CalendarTasks WHERE Id=?', (task,)) == [('Completed',)], 'Schedule completes')
    check('native explicit Complete retains the scheduled run history')
    action('Local calendar', 12); confirm('Delete schedule', 'Cancel')
    check('native cancelled Delete preserves schedule and history', len(rows('SELECT Id FROM CalendarTasks WHERE Id=?', (task,))) == 1)
    action('Local calendar', 12); confirm('Delete schedule', 'Delete')
    terminal.until(lambda: rows('SELECT Id FROM CalendarTasks WHERE Id=?', (task,)) == [], 'Schedule deletes')
    check('native confirmed Delete removes schedule/run metadata and preserves source chat and files',
          rows('SELECT Id FROM CalendarRuns WHERE TaskId=?', (task,)) == []
          and len(rows('SELECT Id FROM ConversationState WHERE Id=?', (state_id,))) == 1 and sentinel.is_file())
    terminal.capture('calendar-actions-complete')
    status = terminal.close()
    check('native calendar/inbox session quits normally', (terminal.status if status is None else status) == 0)
