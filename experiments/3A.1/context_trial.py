import json
import os
from pathlib import Path
import secrets
import sys
import time

from jinja2.sandbox import ImmutableSandboxedEnvironment

os.environ['OVMS_TRIAL_PROFILE']='qwen35'
sys.path.insert(0,str(Path(__file__).resolve().parents[1]/'3A'))
from direct import HERE, MODEL, call, policy, service


def trial():
    with service():
        alias=policy['alias']; template=ImmutableSandboxedEnvironment(trim_blocks=True,lstrip_blocks=True).from_string((MODEL/'chat_template.jinja').read_text(encoding='utf-8'))
        for size in (0,512,8192,42000,60000,policy['minimum_test_tokens']):
            marker='SILVER-'+secrets.token_hex(4).upper()
            prompt=('Archive entries follow. Return only the verification code.\n'+' amber'*(size*2//3)+'\nThe verification code is '+marker+'.\n'+' blue'*(size-size*2//3)+'\nWhat is the verification code?')
            messages=[{'role':'user','content':prompt}]; rendered=template.render(messages=messages,add_generation_prompt=True,enable_thinking=False)
            status,tokenized=call('POST','/v1/tokenize',{'model':alias,'text':rendered,'add_special_tokens':False})
            if status!=200: raise RuntimeError(f'Tokenizer {status}: {str(tokenized)[:300]}')
            ids=tokenized.get('tokens',tokenized.get('input_ids')); ids=ids[0] if ids and isinstance(ids[0],list) else ids
            if not isinstance(ids,list): raise ValueError(f'Tokenizer response keys: {list(tokenized)}')
            streaming=bool(size); body={'model':alias,'stream':streaming,'temperature':0,'max_tokens':64,'chat_template_kwargs':{'enable_thinking':False},'messages':messages}
            if streaming: body['stream_options']={'include_usage':True}
            started=time.perf_counter(); status,result=call('POST','/v1/chat/completions',body,streaming); elapsed=time.perf_counter()-started
            if status!=200: raise RuntimeError(f'Chat {status}: {str(result)[:300]}')
            text=result['content'] if streaming else result['choices'][0]['message']['content']; usage=result['usage']; row={'requested_filler':size,'tokenized':len(ids),'usage':usage,'marker':marker,'answer':text,'seconds':elapsed,'ttft':result['first']-started if streaming else None,'output_tokens_s':usage['completion_tokens']/elapsed}
            print(json.dumps(row),flush=True)
            if usage['prompt_tokens']!=len(ids) or marker not in text: raise RuntimeError('Token accounting or marker retrieval failed')
            if size==policy['minimum_test_tokens'] and len(ids)<size: raise RuntimeError('Insufficient input tokens')


if __name__=='__main__': trial()