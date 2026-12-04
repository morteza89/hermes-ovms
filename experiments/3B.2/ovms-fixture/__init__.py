"""Development-only stock Hermes tool. No I/O in the handler."""
NAME = 'get_fixture_value'
TOOLSET = 'ovms_fixture_only'
VALUES = {('amber', 7): 'LUMEN-93DA6148'}
COUNTS = {'entries': 0, 'lookups': 0}
SCHEMA = {'name': NAME, 'description': 'Return the fixture value for a key and index.',
          'parameters': {'type': 'object', 'properties': {'key': {'type': 'string'},
                         'index': {'type': 'integer'}}, 'required': ['key', 'index'],
                         'additionalProperties': False}}


def lookup(args, **metadata):
    COUNTS['entries'] += 1
    if type(args) is not dict or set(args) != {'key', 'index'} or type(args['key']) is not str or type(args['index']) is not int or args['key'] != 'amber' or args['index'] != 7:
        return '{"error":"invalid fixture arguments"}'
    COUNTS['lookups'] += 1
    return VALUES[(args['key'], args['index'])]


def register(ctx):
    if not ctx.register_tool(name=NAME, toolset=TOOLSET, schema=SCHEMA, handler=lookup):
        raise RuntimeError('Fixture registration rejected')
    ctx.register_hook('pre_tool_call', gate)
    ctx.register_cli_command('ovms-fixture-check', 'Isolated stock tool qualification', setup, run)


ADMITTED = []


def gate(tool_name, args, tool_call_id='', **metadata):
    if tool_name != NAME or not tool_call_id or ADMITTED or type(args) is not dict or set(args) != {'key', 'index'} or type(args['index']) is not int or args != {'key':'amber','index':7}:
        return {'action':'block','message':'Outside fixture scope'}
    ADMITTED.append(tool_call_id)


def setup(parser):
    parser.add_argument('--outage', action='store_true')


def run(options):
    import base64
    import hashlib
    import json
    from pathlib import Path
    import sys
    import threading
    from hermes_constants import get_hermes_home
    from hermes_cli.config import load_config_readonly
    from hermes_cli.main import main
    from model_tools import get_tool_definitions
    home = Path(__file__).resolve().parents[2]
    assert get_hermes_home().resolve() == home and home.name == 'home-01'
    cfg = load_config_readonly()
    url = 'http://127.0.0.1:18082/v1'
    assert cfg['model']['provider'] == 'custom:ovms-dev' and cfg['providers']['ovms-dev']['base_url'] == url and cfg['fallback_model'] == []
    from hermes_cli.plugins import discover_plugins
    discover_plugins()
    selected = [tool['function']['name'] for tool in get_tool_definitions(enabled_toolsets=[TOOLSET])]
    assert selected == [NAME], f'Stock toolset is not a singleton: {selected}'
    def audit(event, params):
        if event == 'socket.getaddrinfo' and params[:2] == ('127.0.0.1',18082): return
        if event == 'socket.connect' and params[1] == ('127.0.0.1',18082): return
        if event in ('socket.connect','socket.sendto','socket.getaddrinfo','subprocess.Popen','os.system','os.startfile'):
            raise PermissionError('Operation outside isolated test')
    sys.addaudithook(audit)
    wire = []
    def observe(frame,event,value):
        if wire and event == 'return' and frame.f_code.co_name == '_receive_event' and frame.f_globals.get('__name__') == 'httpcore._sync.http11':
            if type(value).__name__ == 'Data':
                wire[-1]['data'].append(base64.b64encode(value.data).decode('ascii'))
            elif type(value).__name__ == 'EndOfMessage': wire[-1]['end'] = True
        if event != 'return' or frame.f_code.co_name != '_build_request' or frame.f_globals.get('__name__') != 'openai._base_client' or value is None: return
        if str(value.url) != url+'/chat/completions': return
        body = json.loads(value.content)
        tools = [tool['function']['name'] for tool in body.get('tools',[])]
        if tools != [NAME]: raise SystemExit('Unexpected wire tool scope')
        messages = [{key:msg[key] for key in ('role','content','tool_calls','tool_call_id') if key in msg} for msg in body['messages'] if msg['role'] != 'system']
        if not wire and VALUES[('amber',7)] in str(body): raise SystemExit('Marker leaked into first request')
        wire.append({'tools':tools,'messages':messages,'system_sha256':hashlib.sha256(json.dumps([m for m in body['messages'] if m['role']=='system']).encode()).hexdigest(),'params':{k:v for k,v in body.items() if k not in ('tools','messages')},'data':[],'end':False})
        if options.outage and len(wire) == 2:
            print('FIXTURE_STOP_SERVER',flush=True)
            if sys.stdin.readline().strip() != 'stopped': raise SystemExit('Outage barrier failed')
    threading.setprofile(observe)
    sys.setprofile(observe)
    sys.argv = ['hermes','chat','--oneshot','--format','stream-json','--ignore-rules','--toolsets',TOOLSET,'--max-turns','3','--reasoning','none','-q','Call get_fixture_value once with key amber and integer index 7. Reply with only the exact returned value.']
    try: main()
    finally:
        sys.setprofile(None)
        threading.setprofile(None)
        print('FIXTURE_EVIDENCE '+json.dumps({'counts':COUNTS,'admitted':ADMITTED,'wire':wire}),flush=True)