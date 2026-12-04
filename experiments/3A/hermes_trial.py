import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import time
import uuid

import psutil
import yaml
from direct import HERE, PORT, policy, service


def trial(cli):
    home=(HERE.parent/'2C.1/obj/home-01').resolve(); config=home/'config.yaml'; original=config.read_bytes(); plugin=home/'plugins/ovms-chat-check'
    cwd=HERE/'obj/empty-workspace'; cwd.mkdir(exist_ok=True)
    env={key:value for key,value in os.environ.items() if not any(term in key.upper() for term in ('API_KEY','TOKEN','PROXY','BASE_URL','HERMES','OPENAI','OPENROUTER','ANTHROPIC'))}
    env.update(HERMES_HOME=str(home),NO_PROXY='127.0.0.1',HF_HUB_OFFLINE='1',PYTHONDONTWRITEBYTECODE='1',PYTHONUTF8='1')
    def invoke(*args,timeout=100):
        return subprocess.run([cli,*args],capture_output=True,env=env,cwd=cwd,stdin=subprocess.DEVNULL,encoding='utf-8',errors='replace',timeout=timeout)
    assert Path(invoke('config','path').stdout.strip())==config and not plugin.exists()
    assert 'Hermes Agent v0.22.0' in invoke('--version').stdout
    def chat(query,resume=None):
        start=time.perf_counter(); result=invoke('ovms-chat-check','--home',str(home),'--port',str(PORT),'--query',query,*(['--resume',resume] if resume else []))
        rows=[]; audit=None
        for line in result.stdout.splitlines():
            if line.startswith('OVMS_AUDIT '): audit=json.loads(line[11:]); continue
            try: row=json.loads(line)
            except ValueError: continue
            if isinstance(row,dict): rows.append(row)
        print('chat seconds',round(time.perf_counter()-start,3),'exit',result.returncode,'audit',audit,'events',[(r.get('type'),list(r)) for r in rows[:3]],flush=True)
        if result.returncode:
            for line in (result.stdout+'\n'+result.stderr).splitlines():
                if not line.startswith('{') and any(term in line.lower() for term in ('failed','error','invalid','denied','unknown','missing','toolset','credential')) and not any(term in line.lower() for term in ('api_key','bearer','authorization','sk-')): print(line[:300])
        assert audit and audit['local']>0, 'No guarded local connection'
        return rows,result.returncode
    shutil.copytree(Path(__file__).resolve().parent/'ovms-chat-check',plugin)
    try:
        assert invoke('plugins','enable','ovms-chat-check').returncode==0
        cfg=yaml.safe_load(config.read_bytes()); providers=cfg.setdefault('providers',{}); assert 'ovms-dev' not in providers
        providers['ovms-dev']={'base_url':f'http://127.0.0.1:{PORT}/v1','default_model':policy['alias'],'api_mode':'chat_completions','api_key':'no-key-required'}
        cfg.setdefault('model',{}).update(provider='custom:ovms-dev',default=policy['alias']); cfg['fallback_model']=[]
        cfg.setdefault('agent',{}).update(api_max_retries=1,auto_recovery_cycles=0)
        env['HERMES_STREAM_RETRIES']='0'
        config.write_text(yaml.safe_dump(cfg,sort_keys=False),encoding='utf-8')
        with service() as proc:
            def owner(): return {row.pid for row in psutil.net_connections('tcp') if row.status=='LISTEN' and row.laddr.port==PORT}=={proc.pid} and proc.poll() is None
            word='ORBIT'+uuid.uuid4().hex[:6].upper(); assert owner()
            first,code=chat('Remember this synthetic label for my next question: '+word+'. Reply with just the label.'); assert owner()
            print('first synthetic response',json.dumps(first,ensure_ascii=True)[-3200:],flush=True)
            assert code==0 and any(row.get('type')=='result' and word in row.get('text','') for row in first)
            session=next(row['session_id'] for row in first if row.get('session_id'))
            second,code=chat('What was my synthetic label? Reply with just that label.',session); assert owner()
            print('resumed synthetic response',json.dumps(second,ensure_ascii=True)[-3200:],flush=True)
            assert code==0 and any(row.get('type')=='result' and row.get('session_id')==session and word in row.get('text','') for row in second)
        assert not any(row.status=='LISTEN' and row.laddr.port==PORT for row in psutil.net_connections('tcp'))
        rows,code=chat('Say hello.'); print('outage',code,json.dumps(rows,ensure_ascii=True)[-1200:],flush=True)
        assert code!=0 or any(row.get('type')=='error' for row in rows)
    finally:
        try: invoke('plugins','disable','ovms-chat-check'); invoke('plugins','remove','ovms-chat-check')
        finally:
            config.write_bytes(original)
            if plugin.exists(): shutil.rmtree(plugin)


if __name__=='__main__': trial(sys.argv[1])