"""Development-only supervised direct measurement. Never discovers or selects a model."""
import hashlib
import http.client
import json
import os
import runpy
import socket
import subprocess
import threading
import time
from contextlib import contextmanager

import psutil
import win32pdh as pdh
from stage import HERE, MODEL, PROFILE as policy, stage

EXE = HERE.parent/'2C.2/obj/verified-runtime/ovms/ovms.exe'
PORT = policy['rest']
clock = time.perf_counter


def budget():
    query = pdh.OpenQuery()
    try:
        counters = [pdh.AddCounter(query, '\\Memory\\'+name) for name in ('Commit Limit','Committed Bytes')]
        pdh.CollectQueryData(query)
        limit, used = [pdh.GetFormattedCounterValue(counter, pdh.PDH_FMT_LARGE)[1] for counter in counters]
        return (limit-used)/2**30, psutil.virtual_memory().available/2**30
    finally: pdh.CloseQuery(query)


@contextmanager
def service():
    stage()
    if hashlib.sha256(EXE.read_bytes()).hexdigest() != 'd5db76d49a35371b5a36549177db7b41e220b0bde68163da6b18a61466e2bae6': raise ValueError('Executable mismatch')
    if not (MODEL/'graph.pbtxt').is_file(): raise ValueError('Generate pinned graph first')
    cfg = HERE/'obj/service.json'
    cfg.write_text(json.dumps({'model_config_list':[], 'mediapipe_config_list':[{'name':policy['alias'],'base_path':str(MODEL)}]}))
    for port in (PORT,policy['grpc']):
        with socket.socket() as test:
            test.setsockopt(socket.SOL_SOCKET,socket.SO_EXCLUSIVEADDRUSE,1); test.bind(('127.0.0.1',port))
    args = [str(EXE),'--config_path',str(cfg),'--rest_bind_address','127.0.0.1','--rest_port',str(PORT),'--grpc_bind_address','127.0.0.1','--port',str(policy['grpc']),'--log_level','DEBUG']
    first = budget()
    if first[0]<policy['min_start_commit_gib'] or first[1]<policy['min_start_available_gib']: raise RuntimeError(f'Admission blocked: {first}')
    start = clock(); stop = threading.Event(); pressure = []; samples = []; gpu = []; errors = []
    metrics = runpy.run_path(str(HERE.parent/'2B/trial.py'))['metrics']
    with (HERE/'obj/llm.log').open('wb') as log:
        proc = subprocess.Popen(args,cwd=HERE/'obj',stdout=log,stderr=subprocess.STDOUT,stdin=subprocess.DEVNULL,env={**os.environ,'PYTHONDONTWRITEBYTECODE':'1'})
        child = psutil.Process(proc.pid)
        def watch():
            try:
                while not stop.is_set() and proc.poll() is None:
                    commit, available = budget(); memory = child.memory_info(); samples.append((commit,available,memory.rss,memory.private))
                    if commit < policy['abort_commit_gib'] or available < policy['abort_available_gib'] or clock()-start>600:
                        pressure.append((commit,available)); proc.terminate(); return
                    stop.wait(.25)
            except Exception as exc:
                if proc.poll() is None and not stop.is_set(): errors.append(type(exc).__name__); proc.terminate()
        monitor = threading.Thread(target=watch,daemon=True); monitor.start()
        sampler = threading.Thread(target=metrics,args=(proc.pid,stop,gpu),daemon=True); sampler.start()
        try:
            assert os.path.samefile(child.exe(),EXE)
            while clock()-start<180 and proc.poll() is None:
                try:
                    if sorted((row.laddr.ip,row.laddr.port) for row in psutil.net_connections('tcp') if row.pid==proc.pid and row.status=='LISTEN') == [('127.0.0.1',PORT),('127.0.0.1',policy['grpc'])]:
                        status, catalog = call('GET','/v1/models');
                        if status==200 and [item['id'] for item in catalog['data']]==[policy['alias']]: break
                except (OSError,ValueError,KeyError): pass
                stop.wait(.2)
            else: raise RuntimeError(f'Not ready; exit={proc.poll()}, guard={pressure}, errors={errors}')
            print('READY',round(clock()-start,3),'pid',proc.pid,'model',catalog,flush=True)
            yield proc
        finally:
            stop.set(); monitor.join(2); sampler.join(2)
            if proc.poll() is None: proc.terminate()
            proc.wait(timeout=8)
            report={'policy':policy,'args':args,'pid':proc.pid,'initial':first,'memory':samples,'gpu':gpu,'guard':pressure,'monitor_errors':errors}
            (HERE/'obj/telemetry.json').write_text(json.dumps(report))
            if samples: print('min commit/available GiB, peak rss/private bytes',min(x[0] for x in samples),min(x[1] for x in samples),max(x[2] for x in samples),max(x[3] for x in samples),flush=True)


def call(method,path,body=None,stream=False):
    conn=http.client.HTTPConnection('127.0.0.1',PORT,timeout=policy.get('request_timeout_seconds',60))
    try:
        conn.request(method,path,json.dumps(body) if body else None,{'Content-Type':'application/json'})
        res=conn.getresponse()
        if not stream or res.status!=200: return res.status,json.loads(res.read())
        tokens=[]; text=''; done=False; usage=None; alias=None; reason=None
        for line in res:
            if not line.startswith(b'data:'): continue
            data=line[5:].strip()
            if data==b'[DONE]': done=True; break
            obj=json.loads(data); alias=obj['model']; usage=obj.get('usage') or usage
            for choice in obj['choices']:
                word=choice['delta'].get('content'); reason=choice.get('finish_reason') or reason
                if word: text+=word; tokens.append(clock())
        assert done and text and reason and alias==policy['alias']
        return res.status,dict(content=text,first=tokens[0],last=tokens[-1],events=len(tokens),usage=usage,finish=reason)
    finally: conn.close()


def direct():
    with service():
        for kind in ('cold','stream','warm','bad-alias'):
            streaming=kind=='stream'; start=clock(); body={'model':policy['alias'] if kind!='bad-alias' else 'not-served','stream':streaming,'temperature':0,'max_tokens':48,'chat_template_kwargs':{'enable_thinking':False},'messages':[{'role':'user','content':'List the first five positive whole numbers, in order.'}]}
            if streaming: body['stream_options']={'include_usage':True}
            status,result=call('POST','/v1/chat/completions',body,streaming); elapsed=clock()-start
            if kind=='bad-alias': assert 400<=status<500
            else:
                assert status==200
                if streaming: result['ttft']=result.pop('first')-start; result['last_seconds']=result.pop('last')-start
                else: assert result['model']==policy['alias'] and result['choices'][0]['message']['content']
            print(kind,status,round(elapsed,3),json.dumps(result,ensure_ascii=True),flush=True)
    try: call('GET','/v1/models')
    except ConnectionRefusedError: print('PASS stopped connection refused'); return
    raise RuntimeError('Unexpected listener after shutdown')


if __name__=='__main__': direct()