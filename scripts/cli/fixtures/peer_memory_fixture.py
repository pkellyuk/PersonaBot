"""Bounded read-only peer search/history, exercised through the native CLI UI."""
import json


class PeerMemoryScenario:
    def __init__(self, peer):
        self.peer = peer
        self.requests = []
        self.supported = True
        self.contents = ['nativepeerquery row %02d α 😀' % i for i in range(25)]
        self.contents[0] = self.contents[0].ljust(4000, '.') + 'PEER_CHUNK_TWO_MARKER α 😀'

    def reply(self, kind, body):
        self.requests.append({'type': kind, 'body': body})
        request = body['page']
        assert request['version'] == 1 and body['maxResults' if kind == 'remember_search' else 'maxMessages'] == 1
        if kind == 'remember_search':
            assert body['source'] == 'chats' and body['global'] is True
            if not self.supported:
                assert request['probe'] is True, 'Unsupported host must receive only a safe capability probe'
                return {'hits': []}
            page = {'request': request, 'query': body['query'], 'supportsSearch': True, 'supportsHistory': True,
                    'freshness': 'current', 'hasMore': False, 'hits': [], 'chats': {}}
            if request['probe']:
                assert body['query'].startswith('__memory_page_capability_') and request['limit'] == 1
                return {'page': page}
            assert request['limit'] == 20 and request.get('project') in [None, self.peer.project, 'Remote project']
            assert body['query'].startswith('nativepeerquery')
            if request['archive'] == 'archived' or request['origin'] == 'compressed':
                return {'page': page}
            start = request['offset']
            for i in range(start, min(start + 20, len(self.contents))):
                page['hits'].append({'stateId': self.peer.state, 'conversationId': self.peer.state,
                    'messageId': 'memory-%02d' % i, 'messageIndex': i, 'role': 'assistant', 'source': 'chat',
                    'origin': 'raw', 'markedSnippet': 'nativepeerquery result %02d α 😀' % i,
                    'projectId': '/peer/legacy-working-folder', 'timestamp': '2026-11-04T00:00:00Z', 'rank': 1.0})
            page['hasMore'] = start + 20 < len(self.contents)
            if page['hits']:
                page['chats'][self.peer.state] = {'name': 'Native peer saved search', 'archived': False}
                if 'oversize-project' in body['query']:
                    page['hits'][0]['projectId'] = 'x' * 4097
                if 'null-timestamp' in body['query']:
                    page['hits'][0]['timestamp'] = None
                    page['hits'][0]['markedSnippet'] = 'NULL_TIMESTAMP_RESULT nativepeerquery 00'
            return {'page': page}
        assert kind == 'remember_get' and not body['transcript'] and body['conversationId'] == '__bounded_history__'
        assert request['stateId'] == self.peer.state and request['limit'] == 20 and request['maxChars'] == 4000
        index = int(request['messageId'].removeprefix('memory-'))
        content = self.contents[index]
        offset = request['contentOffset']
        return {'found': True, 'page': {'request': request, 'data': {
            'stateId': self.peer.state, 'revision': 1, 'store': 'full', 'offset': request['offset'], 'limit': 20,
            'hasMore': False, 'messages': [{'messageId': request['messageId'], 'position': index, 'role': 'assistant',
                'content': content[offset:offset + 4000], 'contentOffset': offset, 'contentLength': len(content),
                'hasMoreContent': offset + 4000 < len(content), 'hasParts': False, 'hasAttachments': False}]}}}


def exercise_peer_memory(terminal, server, relay, check):
    count = len(server.requests)
    scenario = relay.memory

    def selected(label):
        return any(label in row and terminal.screen.buffer[y][row.index(label)].bg == '7c3aed'
                   for y, row in enumerate(terminal.screen.display))

    def search_page():
        terminal.focus_button('Menu'); terminal.send(b'\r'); terminal.wait_for('Automaton — Menu')
        # The peer-only menu omits local chat/project entries; use its visible label.
        labels = ['Chat', 'Workers', 'Inbox', 'Calendar', 'Models', 'Projects',
                  'Devices', 'Settings / themes', 'All chats', 'Search chats']
        for _ in range(30):
            terminal.until(lambda: any(selected(label) for label in labels),
                           'Peer navigation has a decoded selection')
            if selected('Search chats'):
                break
            previous = next(label for label in labels if selected(label))
            terminal.send(b'\x1b[B')
            terminal.until(lambda: not selected(previous),
                           'Peer navigation acknowledges the arrow key')
        terminal.until(lambda: selected('Search chats'), 'Peer search navigation is visibly selected')
        terminal.send(b'\r'); terminal.wait_for('[ Actions ]')
        terminal.until(lambda: 'Automaton — Menu' not in terminal.text(), 'Peer search navigation closes')

    def action(page, index):
        terminal.focus_button('Actions'); terminal.send(b'\r'); terminal.wait_for(page + ' — Actions')
        labels = ['Search query', 'Choose peer', 'Local chats', 'Project filter', 'Archive filter', 'Message origin',
                  'Next page', 'Previous page', 'Read result', 'Resume chat'] if page == 'Search chats' else [
                  'Read message', 'Next content chunk', 'Previous content chunk', 'Next page', 'Previous page',
                  'Chapters / messages', 'Whole history', 'Resume chat']
        terminal.send(b'\x1b[B' * index)
        terminal.until(lambda: selected(labels[index]), 'Peer memory action is visibly selected')
        terminal.send(b'\r')
        terminal.until(lambda: page + ' — Actions' not in terminal.text(), 'Peer memory action menu closes')

    def prompt(label, value):
        terminal.wait_for(label); terminal.send(value); terminal.settle(.2)
        terminal.focus_button('OK'); terminal.send(b'\r')
        terminal.until(lambda: label not in terminal.text(), 'Peer memory prompt closes')

    terminal.wait_for('Native peer transcript ready.')
    search_page()
    action('Search chats', 1); prompt('Peer device id/name:', relay.peer)
    action('Search chats', 0); prompt('Search peer chats:', 'nativepeerquery')
    terminal.wait_for('Native peer saved search'); terminal.wait_for('offset:0 more:True')
    check('native peer search negotiates bounded pages without a local model request', len(server.requests) == count)
    action('Search chats', 0); prompt('Search peer chats:', 'nativepeerquery null-timestamp')
    terminal.wait_for('NULL_TIMESTAMP_RESULT')
    check('native peer search accepts explicit null optional timestamps without changing its owner or calling a model',
          'Native peer saved search' in terminal.text() and len(server.requests) == count
          and any(item['body'].get('query') == 'nativepeerquery null-timestamp' for item in scenario.requests))
    action('Search chats', 0); prompt('Search peer chats:', 'nativepeerquery')
    terminal.wait_for('nativepeerquery result 00')
    action('Search chats', 3); prompt('Project id/name, * for all:', 'Remote project')
    terminal.wait_for('project:Remote project'); terminal.wait_for('nativepeerquery result 00')
    check('native peer project-name filter accepts legacy working-folder metadata',
          any(item['body'].get('page', {}).get('project') == 'Remote project' for item in scenario.requests))
    action('Search chats', 6); terminal.wait_for('offset:20 more:False'); terminal.wait_for('nativepeerquery result 20')
    check('native peer Next page keeps the selected peer and bounded offset')
    action('Search chats', 7); terminal.wait_for('offset:0 more:True')
    action('Search chats', 8); terminal.wait_for('PEER Selected peer full'); terminal.wait_for('nativepeerquery row 00')
    check('native peer Read result opens its exact saved state and message',
          scenario.requests[-1]['body']['page']['messageId'] == 'memory-00')
    action('Saved history', 1); terminal.wait_for('PEER_CHUNK_TWO_MARKER'); terminal.wait_for('content:4000')
    check('native peer history reads Unicode content in bounded scalar-offset chunks',
          scenario.requests[-1]['body']['page']['contentOffset'] == 4000)
    action('Saved history', 7); terminal.wait_for('Native peer transcript ready.'); terminal.wait_for('peer-fixture-model')
    check('native peer history resumes its owning chat without replay or local model fallback',
          not relay.turns and len(server.requests) == count)
    search_page()
    action('Search chats', 0); prompt('Search peer chats:', 'nativepeerquery oversize-project')
    terminal.wait_for('invalid identities, filters or content bounds')
    check('native peer search refuses oversized project metadata with an explicit page error')
    scenario.supported = False
    before = len(scenario.requests)
    action('Search chats', 0); prompt('Search peer chats:', 'nativepeerquery legacy-host')
    terminal.wait_for('does not advertise bounded search/history version 1')
    check('native legacy peer is refused after capability probes without a full-history fallback',
          len(scenario.requests) > before and all(item['type'] == 'remember_search' and item['body']['page']['probe']
                                                for item in scenario.requests[before:]))
    terminal.capture('peer-memory-complete'); status = terminal.close()
    check('native peer memory UI quits normally without model or unselected-peer traffic',
          (getattr(terminal, 'status', None) if status is None else status) == 0 and not relay.failures and len(server.requests) == count)
