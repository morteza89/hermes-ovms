"""Opt-in development controller. Run from repository root with the verified package CLI."""
import argparse
import ctypes
from contextlib import contextmanager, ExitStack
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import queue
import shutil
import socket
import struct
import subprocess
import threading
import time
import uuid
import zipfile

import psutil
import win32api
import win32job
import win32process
import win32file
import win32pipe
import pywintypes

HERE = Path(__file__).resolve().parent
HOME = HERE.parent/'2C.1/obj/home-01'
RECORD = HOME/'ovms-worker-enrollment.json'
DEV = HERE.parent/'2B/obj/v2026.5.0'
WAV = DEV/'media/known.wav'
BUILD = HERE/'host/bin/Debug/net10.0-windows'
PINS = json.loads((HERE/'dev-pins.json').read_text())
TEXT = 'The quick brown fox jumped over the lazy dog.'


def digest(path):
    with path.open('rb') as stream: return hashlib.file_digest(stream,'sha256').hexdigest()


def check(ok, label):
    if not ok: raise RuntimeError(label)
    print('PASS',label,flush=True)


def stamp(handle):
    fields = [ctypes.c_ulonglong() for _ in range(4)]
    if not ctypes.windll.kernel32.GetProcessTimes(ctypes.c_void_p(int(handle)), *(ctypes.byref(field) for field in fields)):
        raise ctypes.WinError()
    return fields[0].value


def write(path, data):
    temp = path.with_suffix('.tmp'); temp.write_text(data); temp.replace(path)


def wait(test, seconds=30):
    deadline = time.monotonic()+seconds
    while time.monotonic()<deadline:
        result = test()
        if result: return result
        time.sleep(.025)
    raise TimeoutError('Development checkpoint deadline')


def verify():
    check(all(digest(BUILD/name)==value for name,value in PINS.items()),'explicit manager build pins')
    check(not RECORD.exists(), 'no pre-existing enrollment')
    check(digest(DEV/'ovms_windows.zip')=='94744157f0a6a82185b16a8682a859e0ccba0a5b424a1f39cef3ccd8d7a4b846','release zip pin')
    with zipfile.ZipFile(DEV/'ovms_windows.zip') as archive:
        entries = [entry for entry in archive.infolist() if not entry.is_dir()]
        runtime = HERE/'obj/verified-runtime'
        if not runtime.exists():
            runtime.mkdir(parents=True)
            for entry in entries:
                target = runtime/entry.filename
                if not target.resolve().is_relative_to(runtime) or target.is_reserved(): raise ValueError('Unsafe archive path')
                target.parent.mkdir(parents=True,exist_ok=True)
                with archive.open(entry) as source, target.open('xb') as destination: shutil.copyfileobj(source,destination)
        files = {path.relative_to(runtime).as_posix() for path in runtime.rglob('*') if path.is_file()}
        check(files=={entry.filename for entry in entries},'exact extracted runtime file set')
        for entry in entries:
            with archive.open(entry) as stream:
                if hashlib.file_digest(stream,'sha256').hexdigest()!=digest(runtime/entry.filename): raise ValueError('Runtime mismatch')
    manifest = json.loads((HERE.parent/'2B/verified-model.json').read_text())
    snapshot = DEV/'models'/next(iter(manifest.values()))['revision']
    check({path.name for path in snapshot.iterdir()}==set(manifest)|{'graph.pbtxt'},'complete model snapshot')
    check(all(digest(snapshot/name)==entry['sha256'] for name,entry in manifest.items()),'all pinned model hashes')


@contextmanager
def manager(image):
    env = {key:value for key,value in os.environ.items() if not key.upper().startswith(('COMPLUS_','CORECLR_','COR_','DOTNET_'))}
    env.update(DOTNET_EnableDiagnostics='0',DOTNET_GENERATE_ASPNET_CERTIFICATE='false',DOTNET_CLI_TELEMETRY_OPTOUT='1',PYTHONDONTWRITEBYTECODE='1')
    proc = subprocess.Popen([BUILD/'Host.exe',image], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, env=env)
    lines = queue.Queue()
    def consume():
        for line in proc.stdout: lines.put(line.decode('ascii').strip())
        lines.put('EOF')
    threading.Thread(target=consume,daemon=True).start()
    def command(message, expected):
        if message: proc.stdin.write((message+'\n').encode()); proc.stdin.flush()
        response = lines.get(timeout=135)
        if not (response==expected or response.startswith(expected+' ')): raise RuntimeError(f'Expected {expected}, got {response}')
        return response.split()[-1]
    try:
        command('', 'CONTROL'); yield proc,command
    finally:
        if proc.poll() is None:
            proc.stdin.close()
            try: proc.wait(timeout=12)
            except subprocess.TimeoutExpired: proc.kill(); proc.wait(timeout=5)


@contextmanager
def worker(cli, image):
    folder = HOME/('ipc-trial-'+uuid.uuid4().hex); folder.mkdir()
    create = ctypes.WinDLL('kernel32',use_last_error=True).CreateJobObjectW
    create.argtypes = [ctypes.c_void_p,ctypes.c_wchar_p]; create.restype = ctypes.c_void_p
    raw = create(None,None)
    if not raw: raise ctypes.WinError(ctypes.get_last_error())
    job = pywintypes.HANDLE(raw)
    info = win32job.QueryInformationJobObject(job,win32job.JobObjectExtendedLimitInformation)
    info['BasicLimitInformation']['LimitFlags'] |= win32job.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
    win32job.SetInformationJobObject(job,win32job.JobObjectExtendedLimitInformation,info)
    launch = thread = admitted = None
    try:
        args = [str(cli),'ovms-ipc-trial','--control',str(folder),'--wav',str(WAV)]
        launch,thread,_,_ = win32process.CreateProcess(str(cli),subprocess.list2cmdline(args),None,None,False,
            win32process.CREATE_SUSPENDED, {**os.environ,'HERMES_HOME':str(HOME)},str(HERE),win32process.STARTUPINFO())
        win32job.AssignProcessToJobObject(job,launch); win32process.ResumeThread(thread)
        def ready():
            if win32process.GetExitCodeProcess(launch)!=259: raise RuntimeError('CLI exited before enrollment')
            return (folder/'ready').exists()
        wait(ready)
        candidates=[]
        for proc in psutil.process_iter(['pid','name']):
            if (proc.info['name'] or '').lower() != 'python.exe': continue
            try: handle=win32api.OpenProcess(0x101000,False,proc.pid)
            except pywintypes.error: continue
            try:
                if win32job.IsProcessInJob(handle,job):
                    candidates.append((proc.pid,Path(proc.exe())))
                    if Path(proc.exe())==image:
                        if admitted: raise RuntimeError('Ambiguous worker')
                        admitted=handle; handle=None; pid=proc.pid
            finally:
                if handle: handle.Close()
        if not admitted: raise RuntimeError(f'No enrolled package worker: {candidates}')
        index=0
        def action(name):
            nonlocal index
            current=index; index+=1; write(folder/f'{current}.request',name)
            if name=='exit': return
            result=folder/f'{current}.result'
            def completed():
                try: return (json.loads(result.read_text()),)
                except (FileNotFoundError,PermissionError): pass
                if win32process.GetExitCodeProcess(launch)!=259: raise RuntimeError('Hermes diagnostic exited during '+name)
            return wait(completed,45)[0]
        yield pid, stamp(admitted), action
        action('exit')
        wait(lambda: win32process.GetExitCodeProcess(launch)!=259)
    finally:
        if launch and win32process.GetExitCodeProcess(launch)==259: win32job.TerminateJobObject(job,1)
        for handle in (admitted,thread,launch,job):
            if handle: handle.Close()
        shutil.rmtree(folder)


def foreign_request(instance):
    name=r'\\.\pipe\HermesOvms-'+instance
    win32pipe.WaitNamedPipe(name,2000)
    pipe=win32file.CreateFile(name,0xc0000000,0,None,3,0x00110000,None)
    try:
        try:
            win32file.WriteFile(pipe,b'\1\1'+uuid.UUID(instance).bytes_le)
            return not win32file.ReadFile(pipe,149)[1]
        except pywintypes.error as exc: return exc.winerror in (109,232,233)
    finally: pipe.Close()


def good(response):
    print(json.dumps(response),flush=True)
    return response['result']=={'success':True,'transcript':TEXT,'provider':'intel-ovms-stt'} and 'transcribe' in response['calls']


def substitute(policy, action):
    tag = uuid.uuid4().hex
    name = r'\\.\pipe\HermesOvms-'+tag
    fake = win32pipe.CreateNamedPipe(name,3|0x80000,0x0f,1,512,512,1000,None)
    try:
        write(RECORD,json.dumps({**policy,'instance':tag}))
        check(not action('available'),'substitute pipe server rejected')
        try:
            data = win32file.ReadFile(fake,64)[1]
            rejected = not data
        except pywintypes.error as exc:
            rejected = exc.winerror in (109,232,233)
        check(rejected,'no protocol bytes to substitute manager')
    finally:
        fake.Close(); write(RECORD,json.dumps(policy))


def trial(cli):
    image = cli.parents[1]/'tools/python-3.14.7+20260901-win32-x64/python.exe'
    verify()
    check(cli.is_file() and image.is_file(),'installed launcher and worker image')
    spec=importlib.util.spec_from_file_location('measured',HERE.parent/'2B/trial.py'); measured=importlib.util.module_from_spec(spec); spec.loader.exec_module(measured)
    with manager(image) as (proc,command):
        try:
            first=command('start','READY'); print('generation',first,flush=True)
            for attempt in range(2):
                with worker(cli,image) as (pid,birth,action):
                    check(not action('available'),'fresh worker denied before enrollment')
                    instance=command(f'worker {pid} {birth}','INSTANCE')
                    policy=dict(version=1,worker=pid,pid=proc.pid,created=stamp(proc._handle),image=str(BUILD/'Host.exe'),sha256=PINS['Host.exe'],instance=instance)
                    write(RECORD,json.dumps(policy)); check(action('available'),'OS-authenticated worker and manager')
                    check(foreign_request(instance),'unrelated same-user python denied by manager')
                    substitute(policy,action)
                    write(RECORD,json.dumps({**policy,'sha256':'0'*64})); check(not action('available'),'unapproved manager digest denied'); write(RECORD,json.dumps(policy))
                    check(action('malformed')==[True,True],'malformed and oversized messages denied')
                    check(action('save'),'descriptor recovered after rejection')
                    if attempt==0:
                        check(good(action('dispatch')),'Hermes WAV before OVMS restart')
                        command('stop','STOPPED')
                        with socket.socket() as listener:
                            listener.setsockopt(socket.SOL_SOCKET,socket.SO_EXCLUSIVEADDRUSE,1); listener.bind(('127.0.0.1',18080)); listener.listen(1); listener.settimeout(3)
                            check(action('foreign') is True,'foreign upload denied'); foreign,_=listener.accept()
                            with foreign:
                                foreign.settimeout(2); check(foreign.recv(1)==b'','foreign listener received zero bytes')
                        second=command('start','READY'); check(first!=second and action('old') is False,'restart rejects old generation on new socket')
                    children=[child for child in psutil.Process(proc.pid).children() if child.name().lower()=='ovms.exe']; assert len(children)==1
                    done=threading.Event(); samples=[]; monitor=threading.Thread(target=measured.metrics,args=(children[0].pid,done,samples),daemon=True); monitor.start()
                    try:
                        check(good(action('dispatch')),'Hermes WAV after worker enrollment')
                        for _ in range(3): check(all(good(row) for row in action('pair')),'independent concurrent WAV requests')
                    finally: done.set(); monitor.join(5)
                    values=[(name,round(value,2)) for sample in samples for field,name,value in sample.get('values',[]) if field=='Utilization Percentage' and value>0]
                    print('OVMS PID and active GPU engines:',children[0].pid,values[:8],flush=True); check(bool(values),'GPU execution interval')
                    if attempt:
                        command('stop','STOPPED'); proc.stdin.write(b'quit\n'); proc.stdin.flush(); proc.wait(timeout=10)
                        failure=action('dispatch'); print(json.dumps(failure),flush=True); check(not failure['result']['success'] and 'transcribe' not in failure['calls'],'manager exit fails closed')
                if not attempt: check(foreign_request(instance),'old worker enrollment denies unrelated caller after exit')
        finally:
            RECORD.unlink(missing_ok=True)


if __name__=='__main__':
    parser=argparse.ArgumentParser(); parser.add_argument('verified_cli',type=Path); trial(parser.parse_args().verified_cli)