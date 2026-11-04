"""Visible goal actions, human proof and persistence in a disposable project."""
import json
import sqlite3
from contextlib import closing


def exercise_goals(terminal, server, check, profile, workspace):
    database = profile / 'configcli.db'
    folder = workspace / 'Native goal folder α 😀'
    folder.mkdir()
    sentinel = folder / 'keep.txt'
    sentinel.write_text('Goal actions preserve working files.', encoding='utf-8')
    requests = len(server.requests)

    def rows(sql, parameters=()):
        with closing(sqlite3.connect(database)) as connection:
            return connection.execute(sql, parameters).fetchall()

    def action(page, index):
        terminal.focus_button('Actions'); terminal.send(b'\r')
        terminal.wait_for(page + ' — Actions')
        terminal.send(b'\x1b[B' * index); terminal.settle(.2); terminal.send(b'\r')
        terminal.until(lambda: page + ' — Actions' not in terminal.text(), 'Goal action menu closes')

    def prompt(label, value):
        terminal.wait_for(label)
        if value:
            terminal.send(value)
        terminal.settle(.2); terminal.focus_button('OK'); terminal.send(b'\r')
        terminal.until(lambda: label not in terminal.text(), 'Goal prompt closes')

    def choose(title, index):
        terminal.wait_for(title)
        terminal.send(b'\x1b[H'); terminal.settle(.2)
        terminal.send(b'\x1b[B' * index); terminal.settle(.2)
        terminal.focus_button('Select'); terminal.send(b'\r')
        terminal.until(lambda: title not in terminal.text(), 'Goal choice closes')

    def confirm(title, button):
        terminal.wait_for(title); terminal.focus_button(button); terminal.send(b'\r')
        terminal.until(lambda: title not in terminal.text(), 'Goal confirmation closes')

    terminal.wait_for('Model: fixture')
    terminal.navigate(5, '[ Actions ]')
    action('Projects', 0); prompt('Existing project folder:', str(folder))
    terminal.until(lambda: len(rows('SELECT Id FROM Projects WHERE Path=?', (str(folder),))) == 1, 'Goal project registers')
    project = rows('SELECT Id FROM Projects WHERE Path=?', (str(folder),))[0][0]
    terminal.navigate(10, '[ Actions ]')
    action('Local goals', 0)
    prompt('Project id or exact name:', project)
    prompt('New goal in', 'Native goal α 😀')
    prompt('Explicit existing working folder:', str(folder))
    terminal.until(lambda: len(rows('SELECT Id FROM Goals WHERE ProjectId=?', (project,))) == 1, 'Goal persists')
    goal = rows('SELECT Id FROM Goals WHERE ProjectId=?', (project,))[0][0]
    terminal.wait_for('Native goal α 😀')
    check('native New goal retains its exact project, Unicode description and explicit working folder',
          rows('SELECT Description,WorkingFolder FROM Goals WHERE Id=?', (goal,)) == [('Native goal α 😀', str(folder))])

    terminal.navigate(5, '[ Actions ]')
    action('Projects', 1); prompt('New chat name:', 'Native goal chat α 😀')
    terminal.until(lambda: len(rows('SELECT StateFilePath FROM Threads WHERE ProjectId=?', (project,))) == 1, 'Goal chat persists')
    state_id = rows('SELECT StateFilePath FROM Threads WHERE ProjectId=?', (project,))[0][0]
    action('Chats', 0); terminal.wait_for('Model:')
    terminal.navigate(10, '[ Actions ]'); action('Local goals', 10)
    terminal.until(lambda: len(rows('SELECT StateId FROM GoalBindings WHERE GoalId=?', (goal,))) == 1, 'Goal binds to the active project chat')
    saved = json.loads(rows('SELECT State FROM ConversationState WHERE Id=?', (state_id,))[0][0])
    check('native Focus goal binds the saved project chat session with human provenance',
          rows('SELECT StateId,BoundBy FROM GoalBindings WHERE GoalId=?', (goal,)) == [(saved['sessionId'], 'Human')])

    action('Local goals', 3); prompt('Task description:', 'Native task α 😀')
    prompt('Depends on task ids', '')
    terminal.until(lambda: len(rows('SELECT Id FROM GoalTasks WHERE GoalId=?', (goal,))) == 1, 'Goal task persists')
    check('native Add task creates T1 on the selected goal',
          rows('SELECT ShortId,Description,Status FROM GoalTasks WHERE GoalId=?', (goal,)) == [('T1', 'Native task α 😀', 'Todo')])
    action('Local goals', 4); prompt('Task id (e.g. T1):', 'T1')
    choose('Task status', 2); prompt('Evidence / note:', 'Native task evidence α 😀')
    terminal.until(lambda: rows('SELECT Status FROM GoalTasks WHERE GoalId=?', (goal,)) == [('Done',)], 'Task completes')
    check('native Task status saves Done and exact evidence',
          rows('SELECT Evidence FROM GoalTasks WHERE GoalId=?', (goal,)) == [('Native task evidence α 😀',)])

    action('Local goals', 5); prompt('Success criterion:', 'Native human criterion α 😀')
    choose('Required proof', 2); prompt('Check command', '')
    terminal.until(lambda: len(rows('SELECT Id FROM GoalCriteria WHERE GoalId=?', (goal,))) == 1, 'Criterion persists')
    check('native Add criterion retains required Human proof',
          rows('SELECT ShortId,RequiredProof,Status FROM GoalCriteria WHERE GoalId=?', (goal,)) == [('C1', 'Human', 'Unverified')])
    action('Local goals', 5); prompt('Success criterion:', 'Native executable criterion')
    choose('Required proof', 1); prompt('Check command', 'echo native-goal-check')
    terminal.until(lambda: len(rows('SELECT Id FROM GoalCriteria WHERE GoalId=?', (goal,))) == 2, 'Executable criterion persists')
    action('Local goals', 7); confirm('Run goal check', 'Cancel')
    terminal.wait_for('Checks cancelled.')
    check('native declined check starts no command and reports cancellation without failure',
          rows('SELECT Id FROM GoalCheckRuns WHERE GoalId=?', (goal,)) == [])
    action('Local goals', 7); confirm('Run goal check', 'Run check')
    terminal.wait_for('Check results')
    terminal.until(lambda: rows('SELECT Result FROM GoalCheckRuns WHERE GoalId=?', (goal,)) == [('Met',)], 'Approved check succeeds')
    execution = rows('SELECT ExitCode,WorkingFolder,EvidenceTail,StartedBy FROM GoalCheckRuns WHERE GoalId=?', (goal,))[0]
    check('native approved check runs in the exact goal folder and records real command evidence',
          execution[0] == 0 and execution[1] == str(folder) and 'native-goal-check' in execution[2] and execution[3] == 'human'
          and rows("SELECT Status,MetBy FROM GoalCriteria WHERE GoalId=? AND ShortId='C2'", (goal,)) == [('Met', 'Check')])
    terminal.capture('goal-check-results'); terminal.focus_button('Close'); terminal.send(b'\r')
    terminal.until(lambda: 'Check results' not in terminal.text(), 'Check results close')
    action('Local goals', 6); prompt('Criterion id to confirm as HUMAN', 'C1')
    prompt('Human evidence:', 'Native human evidence α 😀')
    confirm('Confirm human evidence', 'Confirm')
    terminal.until(lambda: rows("SELECT Status FROM GoalCriteria WHERE GoalId=? AND ShortId='C1'", (goal,)) == [('Met',)], 'Human proof persists')
    check('native Record proof preserves explicit human attribution and evidence',
          rows("SELECT MetBy,Evidence FROM GoalCriteria WHERE GoalId=? AND ShortId='C1'", (goal,)) == [('Human', 'Native human evidence α 😀')])

    action('Local goals', 8); prompt('Journal note:', 'Native journal α 😀')
    terminal.until(lambda: len(rows('SELECT Id FROM GoalJournal WHERE GoalId=? AND Content=?', (goal, 'Native journal α 😀'))) == 1, 'Goal note persists')
    action('Local goals', 9); terminal.wait_for('Goal journal')
    for _ in range(20):
        if 'Native journal' in terminal.text():
            break
        terminal.send(b'\x1b[6~'); terminal.settle(.2)
    terminal.wait_for('Native journal')
    terminal.capture('goal-journal'); terminal.focus_button('Close'); terminal.send(b'\r')
    terminal.until(lambda: 'Goal journal' not in terminal.text(), 'Goal journal closes')
    check('native Journal displays the saved Unicode note')

    original = rows('SELECT Status FROM Goals WHERE Id=?', (goal,))
    action('Local goals', 11); confirm('Complete goal as human', 'Cancel')
    check('native cancelled completion preserves goal status', rows('SELECT Status FROM Goals WHERE Id=?', (goal,)) == original)
    action('Local goals', 11); confirm('Complete goal as human', 'Complete')
    terminal.until(lambda: rows('SELECT Status FROM Goals WHERE Id=?', (goal,)) == [(2,)], 'Goal completes')
    check('native Complete satisfies the saved task and human-proof gate')
    action('Local goals', 14)
    terminal.until(lambda: rows('SELECT Status FROM Goals WHERE Id=?', (goal,)) == [(1,)], 'Goal reopens')
    check('native Reopen restores the same goal to Active')
    action('Local goals', 15); prompt('Cancellation reason:', 'Native cancellation α 😀')
    terminal.until(lambda: rows('SELECT Status FROM Goals WHERE Id=?', (goal,)) == [(4,)], 'Goal cancels')
    check('native Cancel goal records the selected goal as Cancelled')

    action('Local goals', 16); confirm('Delete goal', 'Cancel')
    check('native cancelled Delete retains the goal and its tracking records', len(rows('SELECT Id FROM Goals WHERE Id=?', (goal,))) == 1)
    action('Local goals', 16); confirm('Delete goal', 'Delete')
    terminal.until(lambda: rows('SELECT Id FROM Goals WHERE Id=?', (goal,)) == [], 'Goal deletes')
    check('native confirmed Delete removes only goal tracking and preserves working files',
          rows('SELECT Id FROM GoalTasks WHERE GoalId=?', (goal,)) == []
          and rows('SELECT Id FROM GoalCriteria WHERE GoalId=?', (goal,)) == []
          and rows('SELECT StateId FROM GoalBindings WHERE GoalId=?', (goal,)) == []
          and len(rows('SELECT Id FROM ConversationState WHERE Id=?', (state_id,))) == 1 and sentinel.is_file())
    terminal.capture('goal-actions-complete')
    check('native goal actions make no model request', len(server.requests) == requests)
    status = terminal.close()
    check('native goal action session quits normally', (terminal.status if status is None else status) == 0)
