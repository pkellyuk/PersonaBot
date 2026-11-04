"""Visible search/history navigation over imported synthetic saved conversations."""
import json
import sqlite3
from contextlib import closing


def exercise_search(terminal, server, check, profile, workspace, completion='Windows fixture complete.'):
    database = profile / 'configcli.db'
    folder = workspace / 'Native search folder α 😀'
    folder.mkdir()
    sentinel = folder / 'keep.txt'
    sentinel.write_text('Search and resume preserve project files.', encoding='utf-8')
    export = workspace / 'native-search-history.json'
    request_count = len(server.requests)

    def rows(sql, parameters=()):
        with closing(sqlite3.connect(database)) as connection:
            return connection.execute(sql, parameters).fetchall()

    def action(page, index):
        terminal.focus_button('Actions'); terminal.send(b'\r')
        terminal.wait_for(page + ' — Actions')
        terminal.send(b'\x1b[B' * index); terminal.settle(.2); terminal.send(b'\r')
        terminal.until(lambda: page + ' — Actions' not in terminal.text(), 'Search/history action menu closes')

    def prompt(label, value):
        terminal.wait_for(label); terminal.send(value); terminal.settle(.2)
        terminal.focus_button('OK'); terminal.send(b'\r')
        terminal.until(lambda: label not in terminal.text(), 'Search/history prompt closes')

    terminal.wait_for('Model: fixture')
    terminal.navigate(5, '[ Actions ]')
    action('Projects', 0); prompt('Existing project folder:', str(folder))
    terminal.until(lambda: len(rows('SELECT Id FROM Projects WHERE Path=?', (str(folder),))) == 1, 'Search project registers')
    project = rows('SELECT Id FROM Projects WHERE Path=?', (str(folder),))[0][0]
    action('Projects', 1); prompt('New chat name:', 'Native search source α 😀')
    terminal.until(lambda: len(rows('SELECT StateFilePath FROM Threads WHERE ProjectId=?', (project,))) == 1, 'Search source saves')
    source = rows('SELECT StateFilePath FROM Threads WHERE ProjectId=?', (project,))[0][0]
    action('Chats', 8); prompt('New JSON export file:', str(export))
    terminal.until(export.is_file, 'Search source export exists')
    snapshot = json.loads(export.read_text(encoding='utf-8-sig'))
    snapshot['chat']['name'] = 'Native search imported α 😀'
    messages = []
    for index in range(25):
        text = 'nativequerytoken row %02d α 😀' % index
        if index == 0:
            text = text.ljust(4000, '.') + 'CHUNK_TWO_MARKER'.ljust(4000, '.') + 'FINAL_CHUNK_MARKER'
        messages.append({'id': 'search-message-%02d' % index, 'role': 'user' if index % 2 == 0 else 'assistant',
                         'content': text, 'parts': [], 'attachments': []})
    snapshot['state']['messages'] = messages
    snapshot['projection'] = []
    snapshot['rawHistory'] = None
    snapshot['summaries'] = []
    snapshot['memoryTags'] = []
    snapshot['fullTranscript'] = [dict(Origin='raw', MessageId=m['id'], Role=m['role'], Content=m['content']) for m in messages]
    snapshot['fullTranscript'].append(dict(Origin='compressed', MessageId='native-chapter', Role='system',
                                           Content='nativequerytoken CHAPTER_MARKER α 😀'))
    export.write_text(json.dumps(snapshot, ensure_ascii=False), encoding='utf-8')
    action('Chats', 9); prompt('Chat JSON export file:', str(export))
    terminal.wait_for('Review chat import'); terminal.focus_button('Import'); terminal.send(b'\r')
    terminal.until(lambda: len(rows('SELECT StateFilePath FROM Threads WHERE ProjectId=?', (project,))) == 2, 'Search history imports')
    target = rows('SELECT StateFilePath FROM Threads WHERE ProjectId=? AND StateFilePath<>?', (project, source))[0][0]
    check('native search fixture imports 25 raw messages and a chapter through reviewed JSON',
          rows('SELECT COUNT(*) FROM ConversationMessagesFull WHERE StateId=?', (target,)) == [(25,)]
          and rows('SELECT COUNT(*) FROM ConversationSummaries WHERE StateId=?', (target,)) == [(1,)])
    action('Chats', 9); prompt('Chat JSON export file:', str(export))
    terminal.wait_for('Review chat import'); terminal.focus_button('Import'); terminal.send(b'\r')
    terminal.until(lambda: len(rows('SELECT StateFilePath FROM Threads WHERE ProjectId=?', (project,))) == 3, 'Same-name archive copy imports')
    archived = rows('SELECT StateFilePath FROM Threads WHERE ProjectId=? AND StateFilePath NOT IN (?,?)', (project, source, target))[0][0]
    action('Chats', 5)
    terminal.until(lambda: rows('SELECT IsArchived FROM Threads WHERE StateFilePath=?', (archived,)) == [(1,)], 'Same-name copy archives')

    terminal.navigate(9, '[ Actions ]')
    action('Search chats', 0); prompt('Search local chats:', 'nativequerytoken')
    terminal.wait_for('Native search imported')
    terminal.wait_for('offset:0 more:True')
    check('native lexical search finds imported Unicode history without a model request', len(server.requests) == request_count)
    action('Search chats', 4); terminal.wait_for('all/all')
    action('Search chats', 4); terminal.wait_for('archived/all')
    terminal.wait_for('[archived] Native search imported')
    action('Search chats', 4); terminal.wait_for('active/all')
    terminal.until(lambda: '[archived] Native search imported' not in terminal.text(), 'Active search excludes archived same-name copy')
    check('native Archive filter distinguishes active and archived same-name chats')
    action('Search chats', 6); terminal.wait_for('offset:20 more:False')
    check('native search Next page reaches remaining saved results')
    action('Search chats', 7); terminal.wait_for('offset:0 more:True')
    action('Search chats', 3); prompt('Project id/name, * for all:', project)
    terminal.wait_for('project:' + project)
    action('Search chats', 5); terminal.wait_for('active/raw')
    action('Search chats', 5); terminal.wait_for('active/compressed')
    terminal.wait_for('CHAPTER_MARKER')
    check('native project and origin filters select the saved compressed chapter')
    action('Search chats', 8); terminal.wait_for('LOCAL chapters')
    terminal.wait_for('CHAPTER_MARKER')
    check('native Read result opens the exact chapter in saved history')
    action('Saved history', 5); terminal.wait_for('LOCAL full offset:0 content:0 more:True')
    terminal.wait_for('row 00')
    action('Saved history', 1); terminal.wait_for('content:4000')
    terminal.wait_for('CHUNK_TWO_MARKER')
    action('Saved history', 1); terminal.wait_for('content:8000')
    terminal.wait_for('FINAL_CHUNK_MARKER')
    action('Saved history', 2); terminal.wait_for('content:4000')
    check('native history Next/Previous content chunk exposes long-message boundaries')
    action('Saved history', 6); terminal.wait_for('offset:0 content:0 more:True')
    action('Saved history', 3); terminal.wait_for('offset:20 content:0 more:False')
    terminal.wait_for('row 24')
    action('Saved history', 4); terminal.wait_for('offset:0 content:0 more:True')
    check('native Whole history and page navigation retain the selected conversation')
    action('Saved history', 0); terminal.wait_for('Local saved message')
    terminal.wait_for('search-message-00')
    terminal.focus_button('Close'); terminal.send(b'\r')
    check('native saved-message details retain the exact source message identity', len(server.requests) == request_count)
    terminal.capture('search-history-before-resume')
    action('Saved history', 7); terminal.wait_for('Model:')
    probe = 'Native search resume verification'
    terminal.ready_composer(); terminal.send(probe); terminal.wait_for(probe); terminal.send(b'\r')
    terminal.until(lambda: len(server.requests) == request_count + 1, 'Resumed search chat reaches loopback provider')
    terminal.until(lambda: probe in rows('SELECT State FROM ConversationState WHERE Id=?', (target,))[0][0], 'Resumed turn saves to selected imported chat')
    saved = json.loads(rows('SELECT State FROM ConversationState WHERE Id=?', (target,))[0][0])
    check('native history Resume sends and persists only in the selected chat and project folder',
          saved['directory'] == str(folder) and saved['projectId'] == project
          and probe not in rows('SELECT State FROM ConversationState WHERE Id=?', (source,))[0][0]
          and probe not in rows('SELECT State FROM ConversationState WHERE Id=?', (archived,))[0][0]
          and sentinel.is_file())
    terminal.wait_for(completion)
    terminal.capture('search-history-complete')
    status = terminal.close()
    check('native search/history session quits normally', (terminal.status if status is None else status) == 0)

