"""Development controller; invoke from repo root with the installed Hermes CLI path."""
import json
import os
from pathlib import Path
import queue
import shutil
import subprocess
import sys
import threading
import time

import yaml

HERE = Path(__file__).resolve().parent
os.environ['OVMS_TRIAL_PROFILE'] = 'qwen35'
sys.path.insert(0,str(HERE.parent/'3A'))
import direct


def chat(cli, env, server, outage):
    args = [cli,'ovms-fixture-check'] + (['--outage'] if outage else [])
    with subprocess.Popen(args,stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=subprocess.STDOUT,env=env,cwd=HERE/'obj',encoding='utf-8',errors='replace') as child:
        lines = queue.Queue()
        def read():
            for line in child.stdout: lines.put(line.rstrip())
            lines.put(None)
        threading.Thread(target=read,daemon=True).start()
        deadline = time.monotonic()+120
        evidence = None
        result = None
        diagnostics = []
        try:
            while True:
                line = lines.get(timeout=max(.01,deadline-time.monotonic()))
                if line is None: break
                if line == 'FIXTURE_STOP_SERVER':
                    assert outage and server.poll() is None
                    server.terminate(); server.wait(timeout=8)
                    child.stdin.write('stopped\n'); child.stdin.flush()
                elif line.startswith('FIXTURE_EVIDENCE '): evidence=json.loads(line.split(' ',1)[1])
                elif line.startswith('{'):
                    row=json.loads(line)
                    if row.get('type')=='result': result=row
                else: diagnostics.append(line)
            code=child.wait(timeout=3)
        finally:
            if child.poll() is None: child.kill()
        if not evidence or not result:
            for line in diagnostics[-15:]:
                if not any(term in line.lower() for term in ('bearer','token','api_key')): print(line[:300])
        assert evidence, 'No evidence from stock CLI'
        print('COUNTS',evidence['counts'],'IDS',evidence['admitted'],'requests',len(evidence['wire']),flush=True)
        assert evidence['counts']=={'entries':1,'lookups':1} and len(evidence['admitted'])==1
        identifier=evidence['admitted'][0]; marker='LUMEN-93DA6148'
        assert len(evidence['wire'])>=2
        messages=evidence['wire'][1]['messages']
        calls=[call for msg in messages for call in msg.get('tool_calls',[])]
        results=[msg for msg in messages if msg['role']=='tool']
        assert len(calls)==len(results)==1 and calls[0]['id']==results[0]['tool_call_id']==identifier
        assert calls[0]['function']['name']=='get_fixture_value' and json.loads(calls[0]['function']['arguments'])=={'key':'amber','index':7} and marker in results[0]['content']
        print('CORRELATED',json.dumps([calls[0],results[0]]),flush=True)
        assert result
        print('FINAL',code,result.get('text','')[:400],flush=True)
        if outage: assert code!=0 and marker not in result['text'] and server.poll() is not None
        else: assert code==0 and result['text'].strip()==marker and len(evidence['wire'])==2


def trial(cli):
    direct.HERE=HERE
    assert direct.MODEL.is_dir()
    (HERE/'obj').mkdir(exist_ok=True)
    home=(HERE.parent/'2C.1/obj/home-01').resolve(); config=home/'config.yaml'; original=config.read_bytes(); plugin=home/'plugins/ovms-fixture'
    env={key:value for key,value in os.environ.items() if not any(term in key.upper() for term in ('API_KEY','TOKEN','PROXY','BASE_URL','HERMES','OPENAI','OPENROUTER','ANTHROPIC'))}
    env.update(HERMES_HOME=str(home),NO_PROXY='127.0.0.1',HF_HUB_OFFLINE='1',HERMES_STREAM_RETRIES='0',PYTHONDONTWRITEBYTECODE='1',PYTHONUTF8='1')
    def invoke(*args): return subprocess.check_output([cli,*args],env=env,cwd=HERE/'obj',encoding='utf-8',timeout=40)
    assert Path(invoke('config','path').strip())==config and not plugin.exists() and 'Hermes Agent v0.22.0' in invoke('--version')
    shutil.copytree(HERE/'ovms-fixture',plugin)
    try:
        invoke('plugins','enable','ovms-fixture')
        cfg=yaml.safe_load(config.read_bytes()); providers=cfg.setdefault('providers',{}); assert 'ovms-dev' not in providers
        providers['ovms-dev']=dict(base_url=f'http://127.0.0.1:{direct.PORT}/v1',default_model=direct.policy['alias'],api_mode='chat_completions',api_key='no-key-required')
        cfg.setdefault('model',{}).update(provider='custom:ovms-dev',default=direct.policy['alias']); cfg['fallback_model']=[]
        cfg.setdefault('agent',{}).update(api_max_retries=1,auto_recovery_cycles=0)
        cfg.setdefault('tools',{}).setdefault('tool_search',{})['enabled']='off'
        config.write_text(yaml.safe_dump(cfg,sort_keys=False),encoding='utf-8')
        with direct.service() as server:
            chat(cli,env,server,False)
            chat(cli,env,server,True)
    finally:
        try: invoke('plugins','disable','ovms-fixture')
        finally: config.write_bytes(original); shutil.rmtree(plugin)


if __name__=='__main__': trial(sys.argv[1])