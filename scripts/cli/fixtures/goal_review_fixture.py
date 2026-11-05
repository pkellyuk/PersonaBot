"""Native human review after a real loopback goal_complete tool call."""
import json
import re
import sqlite3
from contextlib import closing


class GoalReviewScenario:
    def __init__(self):
        self.goal_id = None
        self.project_id = None
        self.results = []

    def reply(self, request):
        users = [str(message.get('content', '')) for message in request['messages'] if message['role'] == 'user']
        latest = users[-1] if users else ''
        probe = re.search(r'Native goal review submit ([12])', latest)
        if not probe:
            return None
        identity = 'native-review-' + probe.group(1)
        completed = {message.get('tool_call_id'): message.get('content') for message in request['messages'] if message['role'] == 'tool'}
        if identity in completed:
            self.results.append(completed[identity])
            return 'Native goal review ready.'
        assert self.goal_id and self.project_id
        return [{'id': identity, 'type': 'function', 'function': {
            'name': 'goal_complete', 'arguments': json.dumps({
                'goalId': self.goal_id, 'projectId': self.project_id,
                'summary': 'Native loopback work submitted for human review α 😀'})}}]


def exercise_goal_review(terminal, server, check, profile, workspace):
    database = profile / 'configcli.db'
    folder = workspace / 'Native review folder α 😀'
    folder.mkdir()
    sentinel = folder / 'keep.txt'
    sentinel.write_text('Human review preserves project files.', encoding='utf-8')

    def rows(sql, parameters=()):
        with closing(sqlite3.connect(database)) as connection:
            return connection.execute(sql, parameters).fetchall()

    def action(page, index):
        terminal.focus_button('Actions'); terminal.send(b'\r'); terminal.wait_for(page + ' — Actions')
        terminal.send(b'\x1b[B' * index); terminal.settle(.2); terminal.send(b'\r')
        terminal.until(lambda: page + ' — Actions' not in terminal.text(), 'Goal review action menu closes')

    def prompt(label, value):
        terminal.wait_for(label); terminal.send(value); terminal.settle(.2)
        terminal.focus_button('OK'); terminal.send(b'\r')
        terminal.until(lambda: label not in terminal.text(), 'Goal review prompt closes')

    def confirm(button):
        terminal.wait_for('Accept goal review'); terminal.focus_button(button); terminal.send(b'\r')
        terminal.until(lambda: 'Accept goal review' not in terminal.text(), 'Goal review confirmation closes')

    terminal.wait_for('Model: fixture'); terminal.navigate(5, '[ Actions ]')
    action('Projects', 0); prompt('Existing project folder:', str(folder))
    terminal.until(lambda: len(rows('SELECT Id FROM Projects WHERE Path=?', (str(folder),))) == 1, 'Review project registers')
    project = rows('SELECT Id FROM Projects WHERE Path=?', (str(folder),))[0][0]
    action('Projects', 1); prompt('New chat name:', 'Native review chat α 😀')
    terminal.until(lambda: len(rows('SELECT StateFilePath FROM Threads WHERE ProjectId=?', (project,))) == 1, 'Review chat saves')
    state_id = rows('SELECT StateFilePath FROM Threads WHERE ProjectId=?', (project,))[0][0]
    action('Chats', 0); terminal.wait_for('Model:')
    terminal.navigate(10, '[ Actions ]'); action('Local goals', 0)
    prompt('Project id or exact name:', project); prompt('New goal in', 'Native review goal α 😀')
    prompt('Explicit existing working folder:', str(folder))
    terminal.until(lambda: len(rows('SELECT Id FROM Goals WHERE ProjectId=?', (project,))) == 1, 'Review goal saves')
    goal = rows('SELECT Id FROM Goals WHERE ProjectId=?', (project,))[0][0]
    server.goal_review_scenario.goal_id = goal
    server.goal_review_scenario.project_id = project
    action('Local goals', 10)
    terminal.until(lambda: len(rows('SELECT StateId FROM GoalBindings WHERE GoalId=?', (goal,))) == 1, 'Review goal focuses in project chat')

    def submit(number):
        terminal.navigate(0, 'Model:'); terminal.ready_composer()
        text = 'Native goal review submit ' + str(number)
        terminal.send(text); terminal.wait_for(text); terminal.send(b'\r')
        terminal.wait_for('Native goal review ready.')
        terminal.until(lambda: rows('SELECT Status FROM Goals WHERE Id=?', (goal,)) == [(5,)], 'Model hands goal to human review')
        terminal.navigate(10, '[ Actions ]')

    submit(1)
    print('GOAL_REVIEW_JOURNAL ' + json.dumps(rows('SELECT Kind,Author,Content FROM GoalJournal WHERE GoalId=?', (goal,)), ensure_ascii=False), flush=True)
    check('native goal_complete tool hands the focused project goal to human review',
          len(server.goal_review_scenario.results) == 1 and rows('SELECT CompletedAt FROM Goals WHERE Id=?', (goal,)) == [(None,)]
          and rows("SELECT Author FROM GoalJournal WHERE GoalId=? AND Kind='Review'", (goal,)) == [('Model',)])
    action('Local goals', 12); confirm('Cancel')
    check('native cancelled Accept review preserves AwaitingReview', rows('SELECT Status FROM Goals WHERE Id=?', (goal,)) == [(5,)])
    comment = 'Native review requires a follow-up α 😀'
    action('Local goals', 13); prompt('Send back for more work, with comment:', comment)
    terminal.until(lambda: rows('SELECT Status FROM Goals WHERE Id=?', (goal,)) == [(1,)], 'Returned review reactivates goal')
    check('native Return review creates actionable work and preserves the human comment',
          rows('SELECT ShortId,Description,Status FROM GoalTasks WHERE GoalId=?', (goal,)) == [('T1', 'Address review: ' + comment, 'Todo')]
          and any(comment in row[0] for row in rows("SELECT Content FROM GoalJournal WHERE GoalId=? AND Author='Human'", (goal,))))
    action('Local goals', 4); prompt('Task id (e.g. T1):', 'T1')
    terminal.wait_for('Task status'); terminal.send(b'\x1b[H'); terminal.send(b'\x1b[B' * 2)
    terminal.focus_button('Select'); terminal.send(b'\r'); prompt('Evidence / note:', 'Native review follow-up addressed')
    terminal.until(lambda: rows('SELECT Status FROM GoalTasks WHERE GoalId=?', (goal,)) == [('Done',)], 'Review follow-up completes')
    submit(2)
    check('native addressed review can be resubmitted by the actual model tool', len(server.goal_review_scenario.results) == 2)
    action('Local goals', 12); confirm('Accept')
    terminal.until(lambda: rows('SELECT Status FROM Goals WHERE Id=?', (goal,)) == [(2,)], 'Accepted review completes goal')
    check('native Accept review completes the exact goal with a human review journal',
          any('human accepted the goal' in row[0] for row in rows("SELECT Content FROM GoalJournal WHERE GoalId=? AND Author='Human'", (goal,)))
          and rows('SELECT ReviewRequestedAt IS NULL,CompletedAt IS NOT NULL FROM Goals WHERE Id=?', (goal,)) == [(1, 1)])
    check('native review preserves the source chat, project folder and working files',
          len(rows('SELECT Id FROM ConversationState WHERE Id=?', (state_id,))) == 1 and sentinel.is_file())
    terminal.capture('goal-review-complete')
    status = terminal.close()
    check('native goal review session quits normally', (terminal.status if status is None else status) == 0)
