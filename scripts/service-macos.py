#!/usr/bin/env python3
"""Publica y controla unicamente el perfil local PostgreSQL de OwlAgents."""
import datetime
import json
import os
from pathlib import Path
import plistlib
import shutil
import subprocess
import sys
import urllib.error
import urllib.request

ROOT=Path(__file__).resolve().parents[1]
CURRENT_LABEL='com.owl.owlagents'
LEGACY_LABEL='com.owl.owlagents-macos'
CURRENT_APP='OwlAgents'
LEGACY_APP='OwlAgentsMacos'
LABEL=CURRENT_LABEL
DOMAIN='gui/'+str(os.getuid()) if sys.platform == 'darwin' else None

def user_home(home=None):
    return Path(home) if home else Path.home()

def current_data_dir(home=None):
    return user_home(home)/'Library'/'Application Support'/CURRENT_APP

def legacy_data_dir(home=None):
    return user_home(home)/'Library'/'Application Support'/LEGACY_APP

def launch_agent_plist(label, home=None):
    return user_home(home)/'Library'/'LaunchAgents'/f'{label}.plist'

def resolve_api_key_path(home=None, data=None):
    preferred=(Path(data) if data else current_data_dir(home))/'api-key.txt'
    if preferred.exists(): return preferred
    legacy=legacy_data_dir(home)/'api-key.txt'
    if legacy.exists(): return legacy
    return preferred

def detect_legacy_launch_agent(home, is_loaded):
    plist=launch_agent_plist(LEGACY_LABEL, home)
    loaded=bool(is_loaded(LEGACY_LABEL))
    present=plist.is_file()
    if not loaded and not present: return None
    return {'label':LEGACY_LABEL,'plist':plist,'present':present,'loaded':loaded}

def legacy_transition_plan(current_loaded, legacy):
    if not legacy: return {'action':'none','blocked':False,'bootout_legacy':False}
    if legacy['loaded'] and not current_loaded:
        return {'action':'defer','blocked':True,'bootout_legacy':False,
                'reason':'LaunchAgent heredado activo; no se interrumpe el servicio.'}
    return {'action':'archive','blocked':False,'bootout_legacy':bool(legacy['loaded'])}

def archive_legacy_plist(home, backups):
    plist=launch_agent_plist(LEGACY_LABEL, home)
    if not plist.is_file(): return None
    dest=Path(backups)/plist.name
    shutil.move(str(plist), dest)
    return dest

def launchctl_is_loaded(label, domain=DOMAIN):
    return subprocess.run(['launchctl','print',domain+'/'+label],stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL).returncode==0

def search_sessions_http(key):
    req=urllib.request.Request('http://127.0.0.1:5181/api/v1/agents/sessions/search',data=json.dumps({'includeCompleted':False}).encode(),headers={'Authorization':'Bearer '+key,'Content-Type':'application/json'})
    try:
        with urllib.request.urlopen(req,timeout=5) as response: return json.load(response)['sessions']
    except urllib.error.URLError as error:
        if isinstance(error.reason,ConnectionRefusedError): return None
        raise SystemExit('No se puede verificar que el servicio este libre; no se detiene.') from None

def ensure_idle(home=None, data=None, search_sessions=None, is_loaded=None):
    path=resolve_api_key_path(home, data)
    key=path.read_text().strip() if path.exists() else ''
    if not key:
        if (is_loaded or launchctl_is_loaded)(CURRENT_LABEL):
            raise SystemExit('No se puede verificar que el servicio este libre; no se detiene.')
        return
    sessions=(search_sessions or search_sessions_http)(key)
    if sessions is None: return
    if any(s.get('status') in (1,2,3,4) for s in sessions): raise SystemExit('Hay sesiones activas; no se interrumpe el servicio.')

def bootout(label):
    subprocess.run(['launchctl','bootout',DOMAIN+'/'+label],stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)

def format_legacy_status(legacy):
    if not legacy: return None
    if legacy['loaded']:
        return 'LaunchAgent heredado %s cargado; transicion pendiente sin interrumpir.' % LEGACY_LABEL
    return 'Plist heredado %s presente; se archivara en el proximo install si el servicio vigente esta activo.' % legacy['plist']

def run(action=None, home=None, argv=None, is_loaded=None, search_sessions=None, bootout_fn=None):
    home=user_home(home)
    data=current_data_dir(home)
    plist=launch_agent_plist(CURRENT_LABEL, home)
    loaded=is_loaded or launchctl_is_loaded
    action=action if action is not None else ((argv or sys.argv)[1] if len(argv or sys.argv)>1 else 'status')
    if action=='install':
        legacy=detect_legacy_launch_agent(home, loaded)
        plan=legacy_transition_plan(loaded(CURRENT_LABEL), legacy)
        if plan['blocked']: raise SystemExit(plan['reason'])
        dotnet=shutil.which('dotnet') or str(Path.home()/'.dotnet/dotnet')
        data.mkdir(parents=True,exist_ok=True);os.chmod(data,0o700)
        logs=data/'logs';logs.mkdir(exist_ok=True)
        publish=data/'app-next'
        subprocess.run([dotnet,'publish',str(ROOT/'API/OwlAgents.Api'),'-c','Release','--self-contained','false','-o',str(publish)],check=True)
        if not (publish/'pi-runtime/owl-pi-runtime-guard.ts').exists(): raise SystemExit('Falta el guard de Pi.')
        ensure_idle(home, data, search_sessions, is_loaded=loaded)
        stamp=datetime.datetime.now().strftime('%Y%m%d-%H%M%S')
        backups=data/'backups'/stamp;backups.mkdir(parents=True)
        # Copia coherente de la base antes de aplicar migraciones, sin extraer secretos.
        psql=shutil.which('psql');pgdump=shutil.which('pg_dump')
        if not psql or not pgdump: raise SystemExit('Se requieren las herramientas locales de PostgreSQL para crear la copia.')
        store=json.loads((Path.home()/'.microsoft/usersecrets/owlagents-api-development/secrets.json').read_text(encoding='utf-8-sig'))
        parts=dict(part.split('=',1) for part in store['ConnectionStrings:OwlAgents'].split(';') if '=' in part)
        database=parts.get('Database')
        if not database or not all(c.isalnum() or c=='_' for c in database): raise SystemExit('Base local no valida.')
        subprocess.run([pgdump,'-d',database,'-Fc','-f',str(backups/'database.dump')],check=True)
        if plan.get('bootout_legacy'): bootout(LEGACY_LABEL)
        bootout(CURRENT_LABEL)
        archive_legacy_plist(home, backups)
        if (data/'app').exists(): shutil.move(str(data/'app'),backups/'app')
        shutil.move(str(publish),data/'app');publish=data/'app'
        config={'Label':CURRENT_LABEL,'ProgramArguments':[dotnet,str(publish/'OwlAgents.Api.dll'),'--postgres','--contentRoot',str(publish)],
            'WorkingDirectory':str(ROOT),'RunAtLoad':True,'KeepAlive':True,'ThrottleInterval':10,'ProcessType':'Background',
            'EnvironmentVariables':{'ASPNETCORE_ENVIRONMENT':'Development','Agents__DataDirectory':str(data),
              'PATH':os.environ.get('PATH','')+':'+str(Path.home()/'.local/bin')+':/opt/homebrew/opt/node@24/bin:/opt/homebrew/bin:/usr/local/bin',
              'DOTNET_ROOT':str(Path(dotnet).resolve().parent)},
            'StandardOutPath':str(logs/'api.log'),'StandardErrorPath':str(logs/'api-error.log')}
        plist.parent.mkdir(parents=True,exist_ok=True)
        with plist.open('wb') as handle: plistlib.dump(config,handle)
        os.chmod(plist,0o600)
        subprocess.run(['launchctl','bootstrap',DOMAIN,str(plist)],check=True)
        print('OwlAgents instalado en http://127.0.0.1:5181. Copia previa: '+str(backups))
    elif action=='start':
        if not plist.exists(): raise SystemExit('Ejecuta service install.')
        state=subprocess.run(['launchctl','print',DOMAIN+'/'+CURRENT_LABEL],capture_output=True)
        if state.returncode: subprocess.run(['launchctl','bootstrap',DOMAIN,str(plist)],check=True)
        else: subprocess.run(['launchctl','kickstart',DOMAIN+'/'+CURRENT_LABEL],check=True)
    elif action=='stop':
        ensure_idle(home, data, search_sessions, is_loaded=loaded)
        if bootout_fn is not None: bootout_fn(CURRENT_LABEL)
        else: subprocess.run(['launchctl','bootout',DOMAIN+'/'+CURRENT_LABEL],check=True)
    elif action=='status':
        legacy=detect_legacy_launch_agent(home, loaded)
        note=format_legacy_status(legacy)
        state=subprocess.run(['launchctl','print',DOMAIN+'/'+CURRENT_LABEL],capture_output=True,text=True)
        if state.returncode:
            print('OwlAgents no cargado.')
            if note: print(note)
            raise SystemExit(1)
        for line in state.stdout.splitlines():
            if line.strip().startswith(('state =','pid =','last exit code =')): print(line.strip())
        if note: print(note)
    elif action=='logs': print(data/'logs/api.log')
    else: raise SystemExit('Uso: service-macos.py install|start|stop|status|logs')

if __name__=='__main__':
    if DOMAIN is None: raise SystemExit('This service launcher requires macOS.')
    run()
