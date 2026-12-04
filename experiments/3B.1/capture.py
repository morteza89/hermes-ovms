"""Capture data only from the pinned, supervised development OVMS."""
import http.client
import json
import os
from pathlib import Path
import sys

HERE = Path(__file__).resolve().parent
os.environ['OVMS_TRIAL_PROFILE'] = 'qwen35'
sys.path.insert(0, str(HERE.parent/'3A'))
import direct

SCHEMA = {'type':'function', 'function':{'name':'get_fixture_value', 'description':'Look up a synthetic fixture by key and index.', 'parameters':{'type':'object', 'properties':{'key':{'type':'string'}, 'index':{'type':'integer'}}, 'required':['key','index'], 'additionalProperties':False}}}


def capture(choice, stream):
    body = dict(model=direct.policy['alias'], messages=[{'role':'user','content':'Call get_fixture_value for key amber and integer index 7. Do not invent a result.'}], tools=[SCHEMA], tool_choice=choice, stream=stream, temperature=0, max_tokens=192, chat_template_kwargs={'enable_thinking':False})
    conn = http.client.HTTPConnection('127.0.0.1',direct.PORT,timeout=direct.policy['request_timeout_seconds'])
    try:
        conn.request('POST','/v1/chat/completions',json.dumps(body),{'Content-Type':'application/json'})
        response = conn.getresponse()
        row = dict(choice=choice, stream=stream, status=response.status, frames=[], done=False)
        if response.status != 200:
            row['error'] = response.read(8192).decode()
        elif not stream:
            row['frames'] = [json.load(response)]
            row['done'] = True
        else:
            for line in response:
                if not line.startswith(b'data:'): continue
                data = line[5:].strip()
                if data == b'[DONE]':
                    row['done'] = True
                    break
                row['frames'].append(json.loads(data))
        return row
    finally:
        conn.close()


if __name__ == '__main__':
    if not direct.MODEL.is_dir(): raise SystemExit('Required offline snapshot absent')
    direct.HERE = HERE
    (HERE/'obj').mkdir(exist_ok=True)
    rows = []
    with direct.service():
        for choice in ('auto','required'):
            for stream in (False,True):
                row = capture(choice,stream)
                rows.append(row)
                (HERE/'obj/captures.json').write_text(json.dumps(rows))
                print(choice, stream, row['status'], len(row['frames']), row['done'], row.get('error',''), flush=True)