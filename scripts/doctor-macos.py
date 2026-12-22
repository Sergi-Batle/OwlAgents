#!/usr/bin/env python3
import os
from pathlib import Path
import shutil
import subprocess

extra=[Path.home()/'.local/bin',Path('/opt/homebrew/bin'),Path('/opt/homebrew/opt/node@24/bin')]
env=os.environ.copy();env['PATH']=os.pathsep.join([env.get('PATH',''),*[str(p) for p in extra]])
for name in ('pi','codex','claude'):
    executable=shutil.which(name,path=env['PATH'])
    if name=='codex' and not executable:
        candidate=Path('/Applications/ChatGPT.app/Contents/Resources/codex-cli/CodexCLI.app/Contents/MacOS/codex')
        if candidate.exists(): executable=str(candidate)
    if not executable: print(name+': no instalado');continue
    version=subprocess.run([executable,'--version'],env=env,text=True,capture_output=True,timeout=15)
    print(name+': '+version.stdout.strip().split('\n')[0])
print('Versiones comprobadas. La autenticacion de cada proveedor se gestiona en su propio CLI.')
