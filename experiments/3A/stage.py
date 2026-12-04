"""Stage one reviewed development snapshot without executing downloaded code."""
import hashlib
import json
import os
from pathlib import Path
import requests

HERE = Path(__file__).resolve().parent
selection = os.environ.get('OVMS_TRIAL_PROFILE','8b')
if selection not in ('8b','qwen35'): raise ValueError('Unknown development profile')
if selection == 'qwen35': HERE = HERE.parent/'3A.1'
PROFILE = json.loads((HERE/(selection+'.json')).read_text())
INVENTORY = json.loads((HERE/'publisher-inventory.json').read_text(encoding='utf-8-sig'))
MODEL = HERE/'obj'/PROFILE['revision']


def stage():
    assert PROFILE['version'] == 1 and all(PROFILE[key] == INVENTORY[key] for key in ('repository', 'revision'))
    assert INVENTORY['license'] == 'apache-2.0'
    staging = MODEL.with_suffix('.partial') if not MODEL.exists() else MODEL
    staging.mkdir(parents=True, exist_ok=True)
    with requests.Session() as session:
        session.trust_env = False
        for entry in INVENTORY['files']:
            name = entry['name']
            assert Path(name).name == name and name not in ('.', '..')
            target = staging/name
            if not target.exists():
                if staging == MODEL: raise ValueError('Incomplete published snapshot')
                url = f"https://huggingface.co/{PROFILE['repository']}/resolve/{PROFILE['revision']}/{name}"
                with session.get(url, stream=True, timeout=(15, 90)) as response:
                    response.raise_for_status()
                    with target.with_suffix(target.suffix+'.download').open('wb') as output:
                        for block in response.iter_content(1024*1024):
                            output.write(block)
                            if output.tell() > entry['bytes']: raise ValueError(name)
                target.with_suffix(target.suffix+'.download').rename(target)
            verify = hashlib.sha256() if entry['algorithm'] == 'sha256' else hashlib.sha1(f"blob {entry['bytes']}\0".encode())
            with target.open('rb') as stream:
                for block in iter(lambda: stream.read(1024*1024), b''): verify.update(block)
            if target.stat().st_size != entry['bytes'] or verify.hexdigest() != entry['digest']: raise ValueError('Integrity mismatch: '+name)
            print('verified', name, flush=True)
    actual = {path.name for path in staging.iterdir()}
    if staging == MODEL and 'graph.pbtxt' in actual:
        if hashlib.sha256((MODEL/'graph.pbtxt').read_bytes()).hexdigest().upper() != PROFILE['graph_sha256']: raise ValueError('Graph mismatch')
        actual.remove('graph.pbtxt')
    if actual != {entry['name'] for entry in INVENTORY['files']}: raise ValueError('Inventory mismatch')
    if staging != MODEL: staging.rename(MODEL)


if __name__ == '__main__': stage()