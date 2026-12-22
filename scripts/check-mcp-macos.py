#!/usr/bin/env python3
"""Handshake MCP, catalogo y maquinas reales: no inicia agentes ni consume modelos."""
import json
from pathlib import Path
import queue
import subprocess
import threading

launcher=Path.home()/'Library/Application Support/OwlAgents/bin/owlagents-mcp'
process=subprocess.Popen([str(launcher)],stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,bufsize=1)
messages=queue.Queue()
def read_stdout():
    for line in process.stdout:
        try: messages.put(json.loads(line))
        except ValueError: messages.put({'parseError':True})
    messages.put({'exited':True})
threading.Thread(target=read_stdout,daemon=True).start()
threading.Thread(target=lambda:list(process.stderr),daemon=True).start()
def send(value): process.stdin.write(json.dumps(value)+'\n');process.stdin.flush()
def request(identifier,method,params):
    send({'jsonrpc':'2.0','id':identifier,'method':method,'params':params})
    while True:
        item=messages.get(timeout=20)
        if item.get('exited') or item.get('parseError'):raise RuntimeError('El MCP no mantiene JSON-RPC valido.')
        if item.get('id')!=identifier:continue
        if 'error' in item:raise RuntimeError('Fallo MCP en '+method)
        result=item['result']
        if result.get('isError'):raise RuntimeError('Fallo del backend en '+method)
        return result
def payload(result):
    if isinstance(result.get('structuredContent'),dict):return result['structuredContent']
    for item in result.get('content',[]):
        if item.get('type')=='text':
            try:return json.loads(item['text'])
            except ValueError:pass
    return result
try:
    init=request(1,'initialize',{'protocolVersion':'2025-11-25','capabilities':{},'clientInfo':{'name':'owl-macos-registration-check','version':'1.0'}})
    send({'jsonrpc':'2.0','method':'notifications/initialized'})
    tools=request(2,'tools/list',{})['tools'];names={t['name'] for t in tools}
    assert {'owl_agent_list','owl_agent_machines','owl_agent_start'}.issubset(names)
    catalog=payload(request(3,'tools/call',{'name':'owl_agent_list','arguments':{'includePrompts':False}}))
    machines=payload(request(4,'tools/call',{'name':'owl_agent_machines','arguments':{}}))
    print('MCP: handshake y '+str(len(tools))+' herramientas correctos.')
    print('Catalogo: '+', '.join(k+'='+str(len(v)) for k,v in catalog.items() if isinstance(v,list)))
    print('Maquinas: '+', '.join(k+'='+str(len(v)) for k,v in machines.items() if isinstance(v,list)))
    text=json.dumps(machines)
    assert 'macos-local' in text, 'El MCP no muestra la maquina local esperada.'
    print('Conexion con la API local confirmada, sin ejecutar agentes.')
finally:
    process.stdin.close()
    try:process.wait(timeout=5)
    except subprocess.TimeoutExpired:process.terminate();process.wait(timeout=5)
