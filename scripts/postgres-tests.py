#!/usr/bin/env python3
"""Ejecuta PostgreSQL real exclusivamente contra la base dedicada de pruebas."""
import json
import os
from pathlib import Path
import subprocess
import sys

root=Path(__file__).resolve().parents[1]
store=Path.home()/'.microsoft/usersecrets/owlagents-api-development/secrets.json'
config=json.loads(store.read_text(encoding='utf-8-sig')) if store.exists() else {}
connection=os.environ.get('OWLAGENTS_POSTGRES_TEST_CONNECTION') or config.get('ConnectionStrings:OwlAgentsTests')
if not connection: raise SystemExit('Configura ConnectionStrings:OwlAgentsTests en user-secrets owlagents-api-development.')
env=os.environ.copy();env['OWLAGENTS_POSTGRES_TEST_CONNECTION']=connection
env['TMPDIR']=str(Path(env.get('TMPDIR','/tmp')).resolve())
raise SystemExit(subprocess.run(['dotnet','test',str(root/'API/OwlAgents.Tests'),'--filter','Category=Postgres',*sys.argv[1:]],cwd=root,env=env).returncode)
