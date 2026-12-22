#!/usr/bin/env python3
"""Comprueba HTTP, autenticacion, arranque, continuacion y parada usando PostgreSQL de pruebas y Pi falso."""
import json
import shutil
import os
from pathlib import Path
import signal
import subprocess
import tempfile
import time
import urllib.error
import urllib.request

ROOT=Path(__file__).resolve().parents[1]
PROJECT=ROOT/'API/OwlAgents.Api'
config=json.loads((Path.home()/'.microsoft/usersecrets/owlagents-api-development/secrets.json').read_text(encoding='utf-8-sig'))
connection=os.environ.get('OWLAGENTS_POSTGRES_TEST_CONNECTION') or config.get('ConnectionStrings:OwlAgentsTests')
if not connection or 'Database=owlagents_macos_tests;' not in connection:
    raise SystemExit('Smoke requiere la base aislada owlagents_macos_tests.')
subprocess.run(['dotnet','build',str(PROJECT),'-v','quiet'],check=True)
env=os.environ.copy()
env.update({'ASPNETCORE_ENVIRONMENT':'Development','ConnectionStrings__OwlAgents':connection,
    'Agents__PiExePath':str(ROOT/'API/OwlAgents.Tests/Fixtures/Runtime/fake-pi.py'),'Agents__WorkspaceRoot':str(ROOT)})
import secrets
key=secrets.token_urlsafe(32)
port=15181
base=f'http://127.0.0.1:{port}'

def request(path,body=None,authorized=True):
    data=json.dumps(body).encode() if body is not None else None
    headers={'Content-Type':'application/json'}
    if authorized: headers['Authorization']='Bearer '+key
    req=urllib.request.Request(base+path,data,headers)
    with urllib.request.urlopen(req,timeout=10) as r:
        data=r.read()
        return json.loads(data) if data else None

session_id=None
workspace_id=None
with tempfile.TemporaryDirectory(prefix='owlagents-smoke-') as temp:
    env['Agents__DataDirectory']=temp
    (Path(temp)/'api-key.txt').write_text(key)
    with open(Path(temp)/'api.log','w+') as log:
        process=subprocess.Popen(['dotnet',str(PROJECT/'bin/Debug/net10.0/OwlAgents.Api.dll'),
            '--postgres','--contentRoot',str(PROJECT),'--urls',base],cwd=ROOT,env=env,stdout=log,stderr=subprocess.STDOUT,start_new_session=True)
        try:
            for attempt in range(100):
                try:
                    if request('/health')['service']=='OwlAgents': break
                except (OSError,ValueError):
                    if process.poll() is not None: raise RuntimeError('La API de pruebas no arranca: '+Path(temp,'api.log').read_text()[-4000:])
                    time.sleep(.1)
            else: raise RuntimeError('Timeout arrancando la API de pruebas.')
            try: request('/api/v1/agents/identity',authorized=False)
            except urllib.error.HTTPError as error: assert error.code==401
            else: raise AssertionError('La API acepta una peticion sin clave.')
            for attempt in range(100):
                machines=request('/api/v1/agents/machines')['machines']
                if any(m['machineId']=='macos-local' and m['isOnline'] for m in machines): break
                time.sleep(.1)
            else: raise AssertionError('El runtime local no registra presencia.')
            identity=request('/api/v1/agents/identity')
            assert identity['service']=='OwlAgents'
            try: request('/hubs/agent-bridge/negotiate',{},authorized=False)
            except urllib.error.HTTPError as error: assert error.code==404
            else: raise AssertionError('El perfil local publica el bridge.')
            workspace=request('/api/v1/agents/workspaces',{'name':'Smoke local','rootPath':temp})['data']
            workspace_id=workspace['workspaceId']
            start={'machineId':'macos-local','provider':'pi','workspaceId':workspace_id,'prompt':'hola','title':'SMOKE (runtime falso)',
                'idempotencyKey':'smoke-'+workspace_id}
            session=request('/api/v1/agents/sessions/start',start)['session']
            assert session['machineId']=='macos-local'
            session_id=session['internalSessionId']
            assert request('/api/v1/agents/sessions/start',start)['session']['internalSessionId']==session_id

            def wait_text(text):
                for attempt in range(100):
                    output=request('/api/v1/agents/sessions/output',{'internalSessionId':session_id,'afterSeq':0,'maxLines':1000})
                    if any(text in row['chunk'] for row in output['output']): return output
                    time.sleep(.1)
                raise AssertionError('No se recibio la salida del runtime falso.')

            wait_text('Fake echo: hola')
            message={'internalSessionId':session_id,'message':'segundo','idempotencyKey':'send-smoke','kind':'auto'}
            request('/api/v1/agents/sessions/send',message)
            request('/api/v1/agents/sessions/send',message)
            output=wait_text('Fake echo: segundo')
            assert sum(row['stream']=='user' and row['chunk']=='segundo' for row in output['output'])==1
            resumed=request('/api/v1/agents/sessions/output',{'internalSessionId':session_id,'afterSeq':output['lastSeq']})
            assert all(row['seq']>output['lastSeq'] for row in resumed['output'])
            # Un bash que nombra /dev/console no debe detener el turno (instantaneas solo de regulares).
            device="stat -f '%Sp %N' /dev/console; ls -ld /dev/console /dev/null"
            request('/api/v1/agents/sessions/send',{'internalSessionId':session_id,'message':device,'idempotencyKey':'send-smoke-dev','kind':'auto'})
            output=wait_text('Fake echo: '+device)
            assert any(row['messageId']=='call_dev' and row['phase']=='final' for row in output['output'])
            request('/api/v1/agents/sessions/stop',{'internalSessionId':session_id,'idempotencyKey':'stop-smoke'})
            for attempt in range(50):
                current=request('/api/v1/agents/sessions/output',{'internalSessionId':session_id})
                if current['session']['status']==6: break
                time.sleep(.1)
            else: raise AssertionError('La sesion no se detuvo.')
            try:
                request('/api/v1/agents/sessions/start',{'machineId':'PC-remoto','provider':'pi','prompt':'nunca se ejecuta'})
            except urllib.error.HTTPError as error: assert error.code==400
            else: raise AssertionError('La API Mac acepta una maquina remota.')
            print('SMOKE OK: identidad Mac, autenticacion, start/send/stop, cursores, idempotencia y bash con /dev/console. Sin llamadas a modelos.')
        finally:
            try: os.killpg(process.pid,signal.SIGTERM)
            except ProcessLookupError: pass
            try: process.wait(timeout=10)
            except subprocess.TimeoutExpired: os.killpg(process.pid,signal.SIGKILL); process.wait()
            log.flush(); shutil.copyfile(Path(temp)/'api.log','/tmp/owlagents-smoke-latest.log')
            # Solo se borran los recursos de esta prueba en su base exclusiva.
            if workspace_id:
                assert all(c in '0123456789abcdef' for c in workspace_id)
                sql=f"DELETE FROM owl.AgentSession WHERE WorkspaceId='{workspace_id}'; DELETE FROM owl.AgentWorkspace WHERE WorkspaceId='{workspace_id}';"
                subprocess.run(['psql','-d','owlagents_macos_tests','-v','ON_ERROR_STOP=1','-c',sql],stdout=subprocess.DEVNULL,check=True)
