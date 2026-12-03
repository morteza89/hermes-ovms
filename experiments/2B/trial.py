"""One opt-in LNL trial; no installation, discovery, downloads, or profile edits."""
import argparse
import http.client
import importlib
import json
import os
from pathlib import Path
import re
import socket
import subprocess
import sys
import threading
import time
import types
import wave

import psutil
from urllib3.filepost import encode_multipart_formdata


HERE = Path(__file__).resolve().parent
DEV = HERE / 'obj/v2026.5.0'
EXE = DEV / 'runtime/ovms/ovms.exe'
ALIAS = 'whisper-large-v3-turbo-fp16-ov'
BASE = 'http://127.0.0.1:18080/v1'
EXPECTED = 'the quick brown fox jumped over the lazy dog'.split()


def metrics(pid, done, samples):
    import win32pdh as pdh
    while not done.is_set():
        query = pdh.OpenQuery()
        try:
            counters = []
            for category, field in [('GPU Engine', 'Utilization Percentage'), ('GPU Process Memory', 'Shared Usage')]:
                instances = pdh.EnumObjectItems(None, None, category, pdh.PERF_DETAIL_WIZARD)[1]
                for instance in set(instances):
                    if instance.startswith(f'pid_{pid}_'):
                        path = pdh.MakeCounterPath((None, category, instance, None, 0, field))
                        counters.append((field, instance, pdh.AddCounter(query, path)))
            pdh.CollectQueryData(query)
            if done.wait(.35): return
            pdh.CollectQueryData(query)
            values = [(field, name, pdh.GetFormattedCounterValue(counter, pdh.PDH_FMT_DOUBLE)[1])
                      for field, name, counter in counters]
            samples.append({'time': time.perf_counter(), 'values': values})
        except Exception as exc:
            samples.append({'error': type(exc).__name__})
            done.wait(.5)
        finally:
            pdh.CloseQuery(query)


def trial():
    for port in (18080, 19000):
        with socket.socket() as check:
            check.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
            check.bind(('127.0.0.1', port))
    args = [str(EXE), '--config_path', str(HERE / 'whisper.json'), '--rest_bind_address', '127.0.0.1',
            '--rest_port', '18080', '--grpc_bind_address', '127.0.0.1', '--port', '19000', '--log_level', 'DEBUG']
    media = DEV / 'media'
    with wave.open(str(media / 'known.wav')) as wav:
        duration = wav.getnframes() / wav.getframerate()
    report = {'args': args, 'duration': duration, 'requests': []}
    started = time.perf_counter()
    done = threading.Event()
    samples = []
    with (DEV / 'ovms.log').open('ab') as log:
        proc = subprocess.Popen(args, cwd=DEV, stdin=subprocess.DEVNULL, stdout=log, stderr=subprocess.STDOUT)
        try:
            owned = psutil.Process(proc.pid)
            birth = owned.create_time()
            assert os.path.samefile(owned.exe(), EXE)
            report.update(pid=proc.pid, created=birth)

            def approves(peer):
                if proc.poll() is not None or not owned.is_running() or owned.create_time() != birth: return False
                local, remote = peer.getsockname(), peer.getpeername()
                if remote != ('127.0.0.1', 18080) or local[0] != '127.0.0.1': return False
                rows = psutil.net_connections(kind='tcp4')
                def matches(pid, source, target):
                    return any(row.pid == pid and row.status == 'ESTABLISHED' and row.laddr == source and row.raddr == target for row in rows)
                return matches(os.getpid(), local, remote) and matches(proc.pid, remote, local) and proc.poll() is None

            def request(method, path, body=None, headers=None):
                connection = http.client.HTTPConnection('127.0.0.1', 18080, timeout=30)
                try:
                    connection.connect()
                    connection.auto_open = False
                    if not approves(connection.sock): raise RuntimeError('Connected peer not approved')
                    connection.request(method, path, body, headers or {})
                    with connection.getresponse() as response:
                        return response.status, response.read(65537).decode()
                finally:
                    connection.close()

            while time.perf_counter() - started < 150 and proc.poll() is None:
                try:
                    status, payload = request('GET', '/v1/models')
                    if status == 200 and any(item['id'] == ALIAS for item in json.loads(payload)['data']): break
                except (ConnectionRefusedError, ConnectionResetError, TimeoutError): pass
                time.sleep(.2)
            else: raise RuntimeError(f'No ready model; child exit={proc.poll()}')
            report['launch_to_ready_s'] = time.perf_counter() - started
            report['catalog'] = json.loads(payload)
            listens = sorted((row.laddr.ip, row.laddr.port) for row in psutil.net_connections('tcp')
                             if row.pid == proc.pid and row.status == 'LISTEN')
            report['listeners'] = listens
            assert listens == [('127.0.0.1', 18080), ('127.0.0.1', 19000)]
            def usage():
                cpu = owned.cpu_times()
                return cpu.user + cpu.system

            def run(label, perform, success=True):
                cpu = usage(); before = time.perf_counter()
                result, text = perform(); after = time.perf_counter(); seconds = after - before
                row = dict(label=label, result=result, seconds=seconds, rtf=seconds/duration,
                           cpu_core_percent=100*(usage()-cpu)/seconds, working_set=owned.memory_info().rss,
                           begin=before, end=after)
                if success: row['correct'] = re.findall('[a-z]+', text.lower()) == EXPECTED
                report['requests'].append(row)
                print(json.dumps(row), flush=True)

            def standalone(name, model=ALIAS, language=None, bad=False):
                data = {'file': (name, b'invalid' if bad else (media/name).read_bytes(), 'audio/wav' if name.endswith('.wav') else 'audio/mpeg'), 'model': model}
                if language: data['language'] = language
                body, mime = encode_multipart_formdata(data)
                status, raw = request('POST', '/v1/audio/transcriptions', body, {'Content-Type': mime})
                return {'status': status, 'body': raw}, json.loads(raw)['text'] if status == 200 else ''

            monitor = threading.Thread(target=metrics, args=(proc.pid, done, samples), daemon=True); monitor.start()
            try:
                run('cold-wav-en', lambda: standalone('known.wav', language='en'))
                for index in range(3): run(f'warm-wav-en-{index+1}', lambda: standalone('known.wav', language='en'))
                run('wav-auto', lambda: standalone('known.wav'))
                run('mp3-en', lambda: standalone('known.mp3', language='en'))
                run('wrong-alias', lambda: standalone('known.wav', 'missing-fixture-alias'), False)
                run('invalid-audio', lambda: standalone('known.wav', bad=True), False)
                api = types.ModuleType('agent.transcription_provider'); api.TranscriptionProvider = object
                sys.modules[api.__name__] = api
                sys.path.insert(0, str(HERE.parents[1] / 'plugins'))
                plugin = importlib.import_module('intel-ovms-stt.provider')
                endpoint = plugin.Endpoint(BASE, ALIAS, approves)
                provider = plugin.OvmsProvider(lambda: endpoint if proc.poll() is None else None, timeout=30)
                def via_plugin(name):
                    result = provider.transcribe(str(media/name), language='en')
                    return result, result['transcript']
                for name in ('known.wav', 'known.mp3'): run('plugin-'+name, lambda: via_plugin(name))
            finally:
                done.set(); monitor.join(5)
        finally:
            if proc.poll() is None: proc.terminate()
            proc.wait(timeout=10)
            report['samples'] = samples
            (DEV/'measurements.json').write_text(json.dumps(report, indent=2))
    result = provider.transcribe(str(media/'known.wav'))
    report['stopped_plugin'] = result
    try: request('GET', '/v1/models')
    except ConnectionRefusedError: report['stopped_connection'] = 'refused'
    (DEV/'measurements.json').write_text(json.dumps(report, indent=2))
    assert not result['success'] and report.get('stopped_connection') == 'refused'
    assert all(row.get('correct', True) for row in report['requests'])
    assert all(row['result']['status'] >= 400 for row in report['requests'] if row['label'] in ('invalid-audio','wrong-alias'))


if __name__ == '__main__':
    parser = argparse.ArgumentParser(); parser.add_argument('--approved-lnl', action='store_true', required=True)
    parser.parse_args(); trial()