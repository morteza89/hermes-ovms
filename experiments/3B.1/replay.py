"""Offline parsing only. Run with the installed Hermes venv; no agent or handlers."""
import json
import os
from pathlib import Path
import sys
from types import SimpleNamespace

HERE = Path(__file__).resolve().parent
os.environ['HERMES_HOME'] = str(HERE.parent / '2C.1/obj/home-01')
payload = Path(sys.executable).resolve().parents[2]
sys.path.insert(0, str(payload / 'venv/Lib/site-packages'))
sys.path.insert(0, str(payload / 'hermes-agent'))


def offline(event, args):
    if event.startswith(('socket.connect', 'socket.getaddrinfo', 'subprocess.', 'os.system', 'os.startfile', 'os.spawn')):
        raise PermissionError(event)


sys.addaudithook(offline)
import httpx
from openai import OpenAI
from agent.chat_completion_helpers import _StreamingCall
from agent.chat_completion_helpers_tool_calls import _ToolCallAccumulator
from agent.transports.chat_completions import ChatCompletionsTransport
from agent.turn_tool_validation import _append_tool_error_results

transport = ChatCompletionsTransport()


def parse(frames, stream, done):
    def replay(request):
        if stream:
            data = ''.join('data: '+json.dumps(frame)+'\n\n' for frame in frames)
            return httpx.Response(200, text=data+('data: [DONE]\n\n' if done else ''), headers={'content-type':'text/event-stream'})
        return httpx.Response(200, json=frames[0])
    with OpenAI(api_key='fixture', base_url='http://127.0.0.1/v1', max_retries=0, http_client=httpx.Client(transport=httpx.MockTransport(replay), trust_env=False)) as client:
        decoded = client.chat.completions.create(model='fixture', messages=[], stream=stream)
        if stream: decoded = list(decoded)
    partial = False
    if not stream:
        response = decoded
    else:
        accumulator = _ToolCallAccumulator()
        reason = None
        reasoning, content = [], []
        for frame in decoded:
            for choice in frame.choices:
                reason = choice.finish_reason or reason
                delta = choice.delta
                for call in delta.tool_calls or []:
                    accumulator.feed(call)
                if getattr(delta, 'reasoning_content', None): reasoning.append(delta.reasoning_content)
                if delta.content: content.append(delta.content)
        receiver = SimpleNamespace(_assemble_tool_calls=_StreamingCall._assemble_tool_calls)
        response = _StreamingCall._finish_chat_stream(receiver, None, 'assistant', content, reasoning, accumulator.materialize(), reason, 'fixture', None, flush_pending=lambda: None)
        partial = reason is None
    result = transport.normalize_response(response)
    calls = [(call.id, call.name, call.arguments) for call in result.tool_calls or []]
    return calls, result, partial or (stream and not done)


def acceptable(calls, reason, incomplete):
    if incomplete or reason != ('tool_calls' if calls else 'stop'):
        return False
    ids = set()
    for identifier, name, raw in calls:
        if not identifier or identifier in ids or name != 'get_fixture_value':
            return False
        ids.add(identifier)
        try:
            args = json.loads(raw)
        except ValueError:
            return False
        if not isinstance(args, dict) or set(args) != {'key', 'index'} or type(args['index']) is not int or not isinstance(args['key'], str):
            return False
    return True


def fixture(stream, pieces, finish='tool_calls'):
    frames = []
    for pos, part in enumerate(pieces):
        frames.append(dict(id='chatcmpl-fixture', created=0, model='fixture', object='chat.completion.chunk' if stream else 'chat.completion', choices=[{'index':0, 'finish_reason':finish if pos == len(pieces)-1 else None, 'delta' if stream else 'message':dict(role='assistant', **part)}]))
    return frames


def call(raw, name='get_fixture_value', identifier='call-A', slot=None):
    entry = dict(type='function', function=dict(arguments=raw))
    if name: entry['function']['name'] = name
    if identifier: entry['id'] = identifier
    if slot is not None: entry['index'] = slot
    return entry


def fixtures():
    raw = '{"key":"amber","index":7}'
    split = [dict(tool_calls=[call(raw[:9], slot=0)]), dict(tool_calls=[call(raw[9:], None, None, 0)])]
    cases = [
        ('complete + typed JSON', False, [dict(tool_calls=[call(raw)])], True),
        ('fragmented', True, split, True),
        ('two slots', True, [dict(tool_calls=[call(raw[:9], slot=0), call(raw, identifier='call-B', slot=1)]), split[1]], True),
        ('malformed', False, [dict(tool_calls=[call('not-json')])], False),
        ('missing ID', True, [dict(tool_calls=[call(raw, identifier=None, slot=0)])], False),
        ('duplicate ID', False, [dict(tool_calls=[call(raw), call(raw)])], False),
        ('unknown name', False, [dict(tool_calls=[call(raw, 'other')])], False),
        ('reasoning', True, [dict(reasoning_content='private fixture text'), *split], True),
        ('interrupted', True, split[:1], False),
        ('ordinary', False, [dict(content='plain fixture')], True),
    ]
    for label, stream, pieces, valid in cases:
        reason = None if label == 'interrupted' else 'stop' if label == 'ordinary' else 'tool_calls'
        calls, result, incomplete = parse(fixture(stream, pieces, reason), stream, reason is not None)
        assert acceptable(calls, result.finish_reason, incomplete) == valid, label
        if valid and label != 'ordinary':
            expected = ['call-A','call-B'] if label == 'two slots' else ['call-A']
            assert calls == [(identifier, 'get_fixture_value', raw) for identifier in expected]
        if label == 'ordinary': assert not calls and result.content == 'plain fixture'
        if label == 'reasoning': assert result.provider_data['reasoning_content'] == 'private fixture text'
        if label == 'interrupted': assert incomplete and not calls
        if label == 'two slots':
            messages = []
            _append_tool_error_results(messages, [SimpleNamespace(id=identifier,function=SimpleNamespace(name=name)) for identifier,name,_ in calls], lambda _: 'inert fixture')
            assert [(msg['role'],msg['tool_call_id']) for msg in messages] == [('tool','call-A'),('tool','call-B')]
        print('PASS', label, 'contract accepted' if valid else 'withheld', calls)


if __name__ == '__main__':
    fixtures()
    if '--captures' in sys.argv:
        failures = []
        rows = json.loads((HERE/'obj/captures.json').read_text())
        assert [(row['choice'],row['stream']) for row in rows] == [(choice,stream) for choice in ('auto','required') for stream in (False,True)]
        for row in rows:
            label = (row['choice'], row['stream'])
            if row['status'] != 200:
                print('HTTP', label, row['status'], row['error']); failures.append(label); continue
            calls, result, incomplete = parse(row['frames'], row['stream'], row['done'])
            wire = [call for frame in row['frames'] for choice in frame['choices'] for call in choice.get('delta',choice.get('message',{})).get('tool_calls',[]) if call.get('id')]
            valid = acceptable(calls, result.finish_reason, incomplete) and len(calls) == len(wire) == 1 and calls[0][0] == wire[0]['id'] and json.loads(calls[0][2]) == {'key':'amber','index':7}
            print('PASS' if valid else 'FAIL', label, result.finish_reason, json.dumps(calls))
            if not valid: failures.append(label)
        assert not failures, failures