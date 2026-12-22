#!/usr/bin/env python3
"""Publica y registra el MCP local en Claude, Codex y Pi sin guardar la API key en sus configs."""
import datetime
import json
import os
import re
from pathlib import Path
import shutil
import subprocess

ROOT=Path(__file__).resolve().parents[1]
NAME='owl-agents'

def user_home(home=None):
    return Path(home) if home else Path.home()

def current_data_dir(home=None):
    return user_home(home)/'Library'/'Application Support'/'OwlAgents'

def legacy_data_dir(home=None):
    return user_home(home)/'Library'/'Application Support'/'OwlAgentsMacos'

def resolve_api_key_path(home=None, data=None):
    preferred=(Path(data) if data else current_data_dir(home))/'api-key.txt'
    if preferred.exists(): return preferred
    legacy=legacy_data_dir(home)/'api-key.txt'
    if legacy.exists(): return legacy
    return preferred

def require_api_key(home=None, data=None):
    path=resolve_api_key_path(home, data)
    if not path.is_file(): raise SystemExit('Primero instala el servidor API local y su clave.')
    return path

def main(home=None):
    home=user_home(home)
    data=current_data_dir(home)
    require_api_key(home, data)
    dotnet=shutil.which('dotnet') or str(Path.home()/'.dotnet/dotnet')
    claude=shutil.which('claude') or str(Path.home()/'.local/bin/claude')
    codex=shutil.which('codex') or '/Applications/ChatGPT.app/Contents/Resources/codex-cli/CodexCLI.app/Contents/MacOS/codex'
    for executable in [dotnet,claude,codex]:
        if not Path(executable).is_file(): raise SystemExit('No se encuentra el ejecutable requerido: '+executable)
    backup=data/'backups'/('mcp-registration-'+datetime.datetime.now().strftime('%Y%m%d-%H%M%S'))
    backup.mkdir(parents=True);os.chmod(backup,0o700)
    files={'codex-config.toml':home/'.codex/config.toml','claude.json':home/'.claude.json',
           'pi-settings.json':home/'.pi/agent/settings.json','pi-mcp-adapter.json':home/'.pi/agent/mcp-adapter.json',
           'pi-project-mcp-adapter.json':ROOT.parent/'.pi/mcp-adapter.json'}
    for label,path in files.items():
        if path.exists(): shutil.copy2(path,backup/label);os.chmod(backup/label,0o600)
    subprocess.run([dotnet,'publish',str(ROOT/'MCP/OwlAgents.Mcp'),'-c','Release','--self-contained','false','-o',str(data/'mcp')],check=True,cwd=ROOT)
    launcher=data/'bin/owlagents-mcp';launcher.parent.mkdir(parents=True,exist_ok=True)
    shutil.copy2(ROOT/'scripts/owlagents-mcp',launcher);os.chmod(launcher,0o700)
    # CLI oficiales: conservan las demas entradas de configuracion.
    subprocess.run([codex,'mcp','add',NAME,'--',str(launcher)],check=True,cwd=ROOT.parent)
    existing=json.loads(files['claude.json'].read_text(encoding='utf-8-sig')) if files['claude.json'].exists() else {}
    entry=existing.get('mcpServers',{}).get(NAME)
    if entry is not None and entry.get('command')!=str(launcher):
        subprocess.run([claude,'mcp','remove','--scope','user',NAME],check=True,cwd=ROOT.parent)
    if entry is None or entry.get('command')!=str(launcher):
        subprocess.run([claude,'mcp','add','--scope','user','--transport','stdio',NAME,'--',str(launcher)],check=True,cwd=ROOT.parent)
    path=files['pi-mcp-adapter.json'];config=json.loads(path.read_text(encoding='utf-8-sig')) if path.exists() else {}
    config.setdefault('mcpServers',{})[NAME]={'command':str(launcher),'args':[],'directTools':'search','lifecycle':'keep-alive'}
    path.parent.mkdir(parents=True,exist_ok=True)
    temp=path.with_suffix('.json.tmp');temp.write_text(json.dumps(config,indent=2)+'\n');os.chmod(temp,0o600);temp.replace(path)
    # Un override solo de exposicion reclasifica el servidor global como proyecto y exige
    # otra aprobacion. Su mismo directTools ya esta en la entrada global: retirar solo esa redundancia.
    project=files['pi-project-mcp-adapter.json']
    if project.exists():
        text=project.read_text()
        pattern=r',?\n[ \t]*"owl-agents"\s*:\s*\{\s*"directTools"\s*:\s*"search"\s*\}\s*(?=\n[ \t]*\})'
        updated,count=re.subn(pattern,'',text)
        if count: project.write_text(updated)
    print('Registrado owl-agents en Claude, Codex y Pi. URL local fija: http://127.0.0.1:5181. Clave fuera de las configuraciones.')
    print('Copia de configuraciones anteriores: '+str(backup))

if __name__=='__main__':
    main()
