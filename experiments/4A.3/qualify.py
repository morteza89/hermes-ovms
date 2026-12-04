"""Development only. Five fresh sessions per launch, four launches in ABBA order."""
import hashlib
import json
import queue
import shutil
import sys
import tempfile
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent / '3B.2'))
import trial
from trial import direct
from stage import INVENTORY

PUBLISHER = direct.MODEL
CANDIDATE = HERE.parent / '4A.2/qwen35-eos-v1/generation_config.json'
CONFIG_HASH = {'A':'0c35bb39fbaed1ac0656baabc4f4e9bda20214e12336d0e4e8755aac1f487c2e',
               'B':'da3d924dc66d183425e82c89bf43ecbddae398689f11d67c5a72c723f6a1c62e'}


def admission():
    commit, ram = direct.budget()
    print('ADMISSION commit/ram GiB',commit,ram,flush=True)
    if commit < direct.policy['min_start_commit_gib'] or ram < direct.policy['min_start_available_gib']:
        raise RuntimeError('Resource admission blocked; no retry')


def verify(view, arm):
    assert PUBLISHER.name == INVENTORY['revision'] == 'f2377291372c62c0114ee20a094261fa3b193b0b'
    assert len(INVENTORY['files']) == 27 and {path.name for path in view.iterdir()} == {'graph.pbtxt', *(entry['name'] for entry in INVENTORY['files'])}
    for entry in INVENTORY['files']:
        path = view / entry['name']
        if path.name == 'generation_config.json':
            assert hashlib.sha256(path.read_bytes()).hexdigest() == CONFIG_HASH[arm]
        else:
            assert path.stat().st_size == entry['bytes']
            digest = hashlib.sha256() if entry['algorithm']=='sha256' else hashlib.sha1(f"blob {entry['bytes']}\0".encode())
            with path.open('rb') as stream:
                for block in iter(lambda:stream.read(1<<20),b''): digest.update(block)
            assert digest.hexdigest() == entry['digest']
    assert hashlib.sha256((view/'graph.pbtxt').read_bytes()).hexdigest().upper()==direct.policy['graph_sha256']


def workflow(cli, env):
    output = HERE/'obj'
    run = Path(tempfile.mkdtemp(dir=output,prefix='run-'))
    with tempfile.TemporaryDirectory(dir=output,prefix='model-') as temporary:
        derivative = Path(temporary)/'B'
        try:
            for index,arm in enumerate('ABBA',1):
                admission()
                if arm=='B' and not derivative.exists():
                    shutil.copytree(PUBLISHER,derivative)
                    shutil.copyfile(CANDIDATE,derivative/'generation_config.json')
                direct.MODEL=PUBLISHER if arm=='A' else derivative
                verify(direct.MODEL,arm)
                folder=run/f'{index}-{arm}'
                folder.mkdir()
                print('BLOCK',folder.name,'view',direct.MODEL,'generation SHA256',CONFIG_HASH[arm],flush=True)
                try:
                    with direct.service() as server:
                        for number in range(1,6):
                            if server.poll() is not None: raise RuntimeError('Supervised service exited')
                            start=time.monotonic()
                            print('ATTEMPT',index,arm,number,flush=True)
                            outcome='PASS'
                            try: trial.chat(cli,env,server,False)
                            except (AssertionError,queue.Empty,ValueError) as error: outcome=type(error).__name__
                            print('RESULT',index,arm,number,outcome,'elapsed',time.monotonic()-start,flush=True)
                            for trace in output.glob('*-trace.json'): trace.rename(folder/f'{number}-{trace.name}')
                finally:
                    for name in ('llm.log','service.json','telemetry.json'):
                        if (output/name).is_file(): (output/name).rename(folder/name)
                telemetry=json.loads((folder/'telemetry.json').read_bytes())
                if telemetry['guard'] or telemetry['monitor_errors']: raise RuntimeError('Resource guard interrupted run')
        finally: direct.MODEL=PUBLISHER


if __name__=='__main__':
    admission()
    trial.trial(sys.argv[1],workflow)