"""Offline fixtures using installed Hermes; run under the packaged base Python."""
from pathlib import Path
import json
import runpy
from types import SimpleNamespace

HERE = Path(__file__).resolve().parent
replay = runpy.run_path(str(HERE.parent/'3B.1/replay.py'))
replay['fixtures']()
from agent.agent_runtime_helpers import repair_tool_call
from agent.message_sanitization import uniquify_tool_call_ids
from agent.turn_tool_validation import _append_tool_error_results

fixture = runpy.run_path(str(HERE/'ovms-fixture/__init__.py'))
name = fixture['NAME']
scope = SimpleNamespace(valid_tool_names={name})
assert repair_tool_call(scope,'GetFixtureValue') == name
assert repair_tool_call(scope,'unrelated_operation') is None
print('PASS stock name repair restricted to allowed names')


def correlate():
    history = [{'role':'assistant','tool_calls':[{'id':'prior'}]}]
    before = json.dumps(history)
    taken = {call['id'] for msg in history for call in msg['tool_calls']}
    calls = [SimpleNamespace(id=identifier,function=SimpleNamespace(name=name)) for identifier in ('prior','fresh','fresh')]
    uniquify_tool_call_ids(calls,taken=taken)
    sentinels = {id(call):f'fixture-result-{ordinal}' for ordinal,call in enumerate(calls)}
    messages = []
    _append_tool_error_results(messages,calls,lambda call:sentinels[id(call)])
    assert json.dumps(history)==before
    return [(msg['tool_call_id'],msg['content']) for msg in messages]


expected = [('prior_d2','fixture-result-0'),('fresh','fixture-result-1'),('fresh_d2','fixture-result-2')]
assert correlate()==correlate()==expected
print('PASS history unchanged; normalized pairs',expected)
for invalid in ({}, {'key':'amber'}, {'key':'amber','index':'7'}, {'key':'amber','index':True}, {'key':'wrong','index':7}, {'key':'amber','index':7,'extra':True}):
    assert json.loads(fixture['lookup'](invalid)) == {'error':'invalid fixture arguments'}
assert fixture['COUNTS']=={'entries':6,'lookups':0}
print('PASS handler errors: six refusals, zero operations; normalization fixtures dispatch no handler')