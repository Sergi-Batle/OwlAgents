#!/usr/bin/env python3
"""Resolucion vigente/heredada de clave MCP; HOME temporal y fakes, sin copiar secretos."""
import importlib.util
import os
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path

SCRIPTS=Path(__file__).resolve().parent
LAUNCHER=SCRIPTS/'owlagents-mcp'

def load_register():
    spec=importlib.util.spec_from_file_location('register_mcp_macos', SCRIPTS/'register-mcp-macos.py')
    mod=importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod

class McpPathCompatTests(unittest.TestCase):
    def setUp(self):
        self.home=Path(tempfile.mkdtemp(prefix='owl-mcp-compat-'))
        self.addCleanup(lambda: shutil.rmtree(self.home, ignore_errors=True))
        self.reg=load_register()
        self.current=self.home/'Library'/'Application Support'/'OwlAgents'
        self.legacy=self.home/'Library'/'Application Support'/'OwlAgentsMacos'
        dll=self.current/'mcp'/'OwlAgents.Mcp.dll'
        dll.parent.mkdir(parents=True)
        dll.write_bytes(b'fake-dll')

    def _write(self, path, text):
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text)
        return path

    def _resolve_launcher(self):
        bash=shutil.which('bash')
        if not bash or (os.name == 'nt' and not shutil.which('cygpath')):
            self.skipTest('Requires Bash (Git Bash on Windows).')
        env=os.environ.copy()
        env['HOME']=str(self.home)
        env['OWL_MCP_RESOLVE_ONLY']='1'
        return subprocess.run([bash,str(LAUNCHER)], env=env, capture_output=True, text=True)

    def _launcher_path(self, result):
        path=result.stdout.strip()
        if os.name == 'nt':
            path=subprocess.check_output(['cygpath','-w',path],text=True).strip()
        return Path(path)

    def test_import_register_does_not_run_cli(self):
        self.assertTrue(callable(self.reg.resolve_api_key_path))
        self.assertTrue(callable(self.reg.require_api_key))
        self.assertNotEqual(self.reg.resolve_api_key_path(self.home), Path.home()/'Library'/'Application Support'/'OwlAgents'/'api-key.txt')

    def test_launcher_prefers_current_without_copy(self):
        current=self._write(self.current/'api-key.txt', 'current-fake-key')
        legacy=self._write(self.legacy/'api-key.txt', 'legacy-fake-key')
        result=self._resolve_launcher()
        self.assertEqual(result.returncode, 0)
        self.assertEqual(self._launcher_path(result), current)
        self.assertEqual(current.read_text(), 'current-fake-key')
        self.assertEqual(legacy.read_text(), 'legacy-fake-key')
        self.assertEqual(self.reg.resolve_api_key_path(self.home), current)
        self.assertEqual(self.reg.require_api_key(self.home), current)

    def test_launcher_falls_back_to_legacy_in_place(self):
        legacy=self._write(self.legacy/'api-key.txt', 'legacy-only-fake-key')
        preferred=self.current/'api-key.txt'
        result=self._resolve_launcher()
        self.assertEqual(result.returncode, 0)
        self.assertEqual(self._launcher_path(result), legacy)
        self.assertFalse(preferred.exists())
        self.assertEqual(legacy.read_text(), 'legacy-only-fake-key')
        self.assertEqual(self.reg.resolve_api_key_path(self.home), legacy)
        self.assertEqual(self.reg.require_api_key(self.home), legacy)
        self.assertFalse(preferred.exists())

    def test_missing_key_does_not_copy_or_read(self):
        preferred=self.current/'api-key.txt'
        legacy=self.legacy/'api-key.txt'
        result=self._resolve_launcher()
        self.assertEqual(result.returncode, 1)
        self.assertIn('Falta la instalacion local', result.stderr)
        self.assertFalse(preferred.exists())
        self.assertFalse(legacy.exists())
        with self.assertRaises(SystemExit):
            self.reg.require_api_key(self.home)

if __name__=='__main__':
    unittest.main()
