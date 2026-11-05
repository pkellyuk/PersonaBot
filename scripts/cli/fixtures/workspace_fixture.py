"""Visible-menu workspace acceptance against a disposable native CLI profile."""
import json
import sqlite3
from contextlib import closing


def exercise_workspace(terminal, server, check, profile, workspace):
    database = profile / 'configcli.db'
    folder = workspace / 'Native project α 😀'
    folder.mkdir()
    sentinel = folder / 'keep.txt'
    sentinel.write_text('User project files survive catalogue operations.', encoding='utf-8')
    export = workspace / 'native-chat-export.json'
    request_count = len(server.requests)

    def rows(sql, parameters=()):
        with closing(sqlite3.connect(database)) as connection:
            return connection.execute(sql, parameters).fetchall()

    def action(page, index):
        terminal.focus_button('Actions'); terminal.send(b'\r')
        terminal.wait_for(page + ' — Actions')
        terminal.send(b'\x1b[B' * index); terminal.settle(.2); terminal.send(b'\r')
        terminal.until(lambda: page + ' — Actions' not in terminal.text(), 'Actions menu closes')

    def prompt(label, value):
        terminal.wait_for(label)
        terminal.send(value); terminal.settle(.3)
        terminal.focus_button('OK'); terminal.send(b'\r')
        terminal.until(lambda: label not in terminal.text(), 'Input prompt closes')

    def confirm(title, button):
        terminal.wait_for(title)
        terminal.focus_button(button); terminal.send(b'\r')
        terminal.until(lambda: title not in terminal.text(), 'Confirmation closes')

    terminal.wait_for('Model: fixture')
    assert rows('SELECT Id FROM Projects') == [], 'Use a fresh fixture profile without projects'
    terminal.navigate(5, '[ Actions ]')
    action('Projects', 0); prompt('Existing project folder:', str(folder))
    terminal.until(lambda: len(rows('SELECT Id FROM Projects WHERE Path=?', (str(folder),))) == 1, 'Project is registered')
    project_id = rows('SELECT Id FROM Projects WHERE Path=?', (str(folder),))[0][0]
    check('native Register folder records the selected existing Unicode path')

    action('Projects', 3); prompt('New project name:', 'Native renamed α 😀')
    terminal.until(lambda: rows('SELECT Name FROM Projects WHERE Id=?', (project_id,)) == [('Native renamed α 😀',)], 'Project rename persists')
    check('native project Rename persists Unicode through the visible prompt')

    action('Projects', 1); prompt('New chat name:', 'Native chat α 😀')
    terminal.until(lambda: len(rows('SELECT Id FROM Threads WHERE ProjectId=?', (project_id,))) == 1, 'New chat is saved')
    terminal.wait_for('Native chat α 😀')
    thread_id, state_id = rows('SELECT Id,StateFilePath FROM Threads WHERE ProjectId=?', (project_id,))[0]
    state = json.loads(rows('SELECT State FROM ConversationState WHERE Id=?', (state_id,))[0][0])
    check('native New chat creates matching project and saved working-directory ownership',
          state['projectId'] == project_id and state['directory'] == str(folder))

    action('Chats', 4); prompt('New chat name:', 'Native renamed chat α 😀')
    terminal.until(lambda: rows('SELECT Name FROM Threads WHERE Id=?', (thread_id,)) == [('Native renamed chat α 😀',)], 'Chat rename persists')
    action('Chats', 5)
    terminal.until(lambda: rows('SELECT IsArchived FROM Threads WHERE Id=?', (thread_id,)) == [(1,)], 'Chat is archived')
    terminal.wait_for('(empty)')
    check('native chat Rename and Archive update the exact selected chat')
    action('Chats', 6); terminal.wait_for('[archived] Native renamed chat')
    action('Chats', 5)
    terminal.until(lambda: rows('SELECT IsArchived FROM Threads WHERE Id=?', (thread_id,)) == [(0,)], 'Chat is restored')
    check('native Show archived and Restore recover the same chat identity')

    action('Chats', 8); prompt('New JSON export file:', str(export))
    terminal.wait_for('Exported to')
    terminal.until(export.is_file, 'Chat export exists')
    snapshot = json.loads(export.read_text(encoding='utf-8-sig'))
    check('native Export JSON retains the selected chat identity and Unicode name',
          snapshot['chat']['stateId'] == state_id and snapshot['chat']['name'] == 'Native renamed chat α 😀')
    action('Chats', 9); prompt('Chat JSON export file:', str(export))
    confirm('Review chat import', 'Import')
    terminal.until(lambda: len(rows('SELECT Id FROM Threads WHERE ProjectId=?', (project_id,))) == 2, 'Imported copy exists')
    check('native reviewed Import JSON creates a distinct chat without replaying tools', len(server.requests) == request_count)

    action('Chats', 16); confirm('Delete chat', 'Cancel')
    check('native Cancel leaves both chats intact', len(rows('SELECT Id FROM Threads WHERE ProjectId=?', (project_id,))) == 2)
    action('Chats', 16); confirm('Delete chat', 'Delete')
    terminal.until(lambda: len(rows('SELECT Id FROM Threads WHERE ProjectId=?', (project_id,))) == 1, 'Imported chat is deleted')
    check('native confirmed Delete removes only the selected imported copy',
          rows('SELECT Id FROM Threads WHERE ProjectId=?', (project_id,)) == [(thread_id,)])
    action('Chats', 16); confirm('Delete chat', 'Delete')
    terminal.until(lambda: rows('SELECT Id FROM Threads WHERE ProjectId=?', (project_id,)) == [], 'Original test chat is deleted')
    check('native chat deletion preserves project files and exported history', sentinel.is_file() and export.is_file())

    terminal.navigate(5, '[ Actions ]')
    action('Projects', 5); confirm('Unregister project', 'Cancel')
    check('native Cancel preserves project registration', rows('SELECT Id FROM Projects WHERE Id=?', (project_id,)) == [(project_id,)])
    action('Projects', 5); confirm('Unregister project', 'Unregister')
    terminal.until(lambda: rows('SELECT Id FROM Projects WHERE Id=?', (project_id,)) == [], 'Empty project is unregistered')
    check('native Unregister removes only catalogue ownership and preserves the folder', folder.is_dir() and sentinel.is_file())
    terminal.capture('workspace-actions-complete')
    check('native workspace actions make no additional model request', len(server.requests) == request_count)
    status = terminal.close()
    check('native workspace action session quits normally', (terminal.status if status is None else status) == 0)
