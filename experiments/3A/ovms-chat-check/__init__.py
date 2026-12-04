import json
import os
from pathlib import Path
import sys


def run(args):
    from hermes_constants import get_hermes_home
    from hermes_cli.config import load_config_readonly
    from hermes_cli.main import main
    home = get_hermes_home().resolve()
    assert home == Path(args.home).resolve() and home.name == 'home-01'
    config = load_config_readonly()
    alias = config['model']['default']; selected = config['model']['provider']
    endpoint = config['providers']['ovms-dev']['base_url']
    port = args.port
    assert selected == 'custom:ovms-dev' and endpoint == f'http://127.0.0.1:{port}/v1'
    counts = {'local':0,'blocked':{}}
    def audit(event, params):
        if event == 'socket.getaddrinfo' and params[0] in ('127.0.0.1',b'127.0.0.1') and params[1] in (port,str(port)): return
        if event == 'socket.connect' and params[1] == ('127.0.0.1',port):
            counts['local'] += 1; return
        if event in ('socket.connect','socket.sendto','socket.getaddrinfo','subprocess.Popen','os.system'):
            if event=='socket.connect': event+=':'+str(params[0].family)+':'+('loopback' if isinstance(params[1],tuple) and params[1][0] in ('127.0.0.1','::1') else 'other')
            if event=='subprocess.Popen': event+=':'+Path(str(params[0])).name[:40]
            counts['blocked'][event] = counts['blocked'].get(event,0)+1
            raise PermissionError('Nonlocal operation denied in qualification')
    sys.addaudithook(audit)
    def diagnose(frame,event,arg):
        if event=='call' and frame.f_code.co_name=='_enforce_minimum_context':
            counts['discovered_context']=frame.f_locals['agent'].context_compressor.context_length
        if event=='call' and frame.f_code.co_name=='agent_init_failure_message':
            for exc in frame.f_locals.values():
                if isinstance(exc,Exception):
                    import traceback
                    counts['initialization']=[type(exc).__name__,[(Path(item.filename).name,item.name,item.lineno) for item in traceback.extract_tb(exc.__traceback__)[-5:]],str(exc)[:160] if isinstance(exc,(ValueError,PermissionError)) else '']
    sys.setprofile(diagnose)
    sys.argv = ['hermes','chat','--oneshot','--format','stream-json','--ignore-rules','--toolsets','none','--max-turns','1','--reasoning','none','-q',args.query]
    if args.resume: sys.argv.extend(['--resume',args.resume,'--no-restore-cwd'])
    try: main()
    finally: print('OVMS_AUDIT '+json.dumps({'provider':selected,'model':alias,**counts}),flush=True)


def setup(parser):
    parser.add_argument('--port',type=int,choices=(18081,18082),default=18081)
    parser.add_argument('--home',required=True); parser.add_argument('--query',required=True); parser.add_argument('--resume')


def register(ctx): ctx.register_cli_command('ovms-chat-check','Run guarded stock chat',setup,run)