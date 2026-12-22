#!/usr/bin/env python3
"""Pruebas de compatibilidad de nombres heredados; solo temporales y claves falsas."""
import importlib.util
import tempfile
import unittest
from pathlib import Path

def load_service():
    path=Path(__file__).resolve().parent/'service-macos.py'
    spec=importlib.util.spec_from_file_location('service_macos', path)
    mod=importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod

class ServiceMacosCompatTests(unittest.TestCase):
    def setUp(self):
        self.mod=load_service()
        self.home=Path(tempfile.mkdtemp(prefix='owl-service-compat-'))
        self.addCleanup(self._cleanup)

    def _cleanup(self):
        import shutil
        shutil.rmtree(self.home, ignore_errors=True)

    def _write(self, path, text):
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text)
        return path

    def test_import_does_not_run_cli(self):
        self.assertEqual(self.mod.CURRENT_LABEL, 'com.owl.owlagents')
        self.assertEqual(self.mod.LEGACY_LABEL, 'com.owl.owlagents-macos')
        self.assertEqual(self.mod.CURRENT_APP, 'OwlAgents')
        self.assertEqual(self.mod.LEGACY_APP, 'OwlAgentsMacos')

    def test_prefers_current_key_without_reading_legacy(self):
        current=self._write(self.mod.current_data_dir(self.home)/'api-key.txt', 'current-fake-key')
        legacy=self._write(self.mod.legacy_data_dir(self.home)/'api-key.txt', 'legacy-fake-key')
        resolved=self.mod.resolve_api_key_path(self.home)
        self.assertEqual(resolved, current)
        seen=[]
        self.mod.ensure_idle(self.home, search_sessions=lambda key: seen.append(key) or [])
        self.assertEqual(seen, ['current-fake-key'])
        self.assertEqual(current.read_text(), 'current-fake-key')
        self.assertEqual(legacy.read_text(), 'legacy-fake-key')

    def test_falls_back_to_legacy_in_place_without_copy(self):
        legacy=self._write(self.mod.legacy_data_dir(self.home)/'api-key.txt', 'legacy-only-fake-key')
        preferred=self.mod.current_data_dir(self.home)/'api-key.txt'
        resolved=self.mod.resolve_api_key_path(self.home)
        self.assertEqual(resolved, legacy)
        self.assertFalse(preferred.exists())
        seen=[]
        self.mod.ensure_idle(self.home, search_sessions=lambda key: seen.append(key) or [])
        self.assertEqual(seen, ['legacy-only-fake-key'])
        self.assertFalse(preferred.exists())
        self.assertEqual(legacy.read_text(), 'legacy-only-fake-key')

    def test_detects_legacy_launch_agent_without_bootout(self):
        plist=self._write(self.mod.launch_agent_plist(self.mod.LEGACY_LABEL, self.home), 'fake-plist')
        loaded={'com.owl.owlagents-macos': True}
        calls=[]
        def is_loaded(label):
            calls.append(label)
            return loaded.get(label, False)
        found=self.mod.detect_legacy_launch_agent(self.home, is_loaded)
        self.assertEqual(found['plist'], plist)
        self.assertTrue(found['loaded'])
        self.assertTrue(found['present'])
        self.assertEqual(calls, [self.mod.LEGACY_LABEL])
        plan=self.mod.legacy_transition_plan(current_loaded=False, legacy=found)
        self.assertTrue(plan['blocked'])
        self.assertFalse(plan['bootout_legacy'])
        self.assertEqual(plist.read_text(), 'fake-plist')

    def test_archives_leftover_plist_when_current_service_is_live(self):
        plist=self._write(self.mod.launch_agent_plist(self.mod.LEGACY_LABEL, self.home), 'leftover')
        found=self.mod.detect_legacy_launch_agent(self.home, lambda label: False)
        plan=self.mod.legacy_transition_plan(current_loaded=True, legacy=found)
        self.assertFalse(plan['blocked'])
        self.assertFalse(plan['bootout_legacy'])
        backups=self.home/'backups'
        backups.mkdir()
        archived=self.mod.archive_legacy_plist(self.home, backups)
        self.assertEqual(archived, backups/plist.name)
        self.assertFalse(plist.exists())
        self.assertEqual(archived.read_text(), 'leftover')
        self.assertIn('proximo install', self.mod.format_legacy_status(found))

    def test_ensure_idle_refuses_active_sessions_with_fake_key(self):
        self._write(self.mod.current_data_dir(self.home)/'api-key.txt', 'idle-fake-key')
        with self.assertRaises(SystemExit) as raised:
            self.mod.ensure_idle(self.home, search_sessions=lambda key: [{'status':2}])
        self.assertIn('no se interrumpe', str(raised.exception))

    def test_ensure_idle_fail_closed_when_loaded_without_credential(self):
        http=[]
        for payload in (None, '   '):
            if payload is None:
                key_path=self.mod.current_data_dir(self.home)/'api-key.txt'
                if key_path.exists(): key_path.unlink()
            else:
                self._write(self.mod.current_data_dir(self.home)/'api-key.txt', payload)
            with self.assertRaises(SystemExit) as raised:
                self.mod.ensure_idle(self.home, search_sessions=lambda key: http.append(key),
                                     is_loaded=lambda label: True)
            self.assertIn('no se detiene', str(raised.exception))
        self.assertEqual(http, [])

    def test_stop_does_not_bootout_when_loaded_without_credential(self):
        booted=[]
        http=[]
        for payload in (None, ''):
            if payload is None:
                key_path=self.mod.current_data_dir(self.home)/'api-key.txt'
                if key_path.exists(): key_path.unlink()
            else:
                self._write(self.mod.current_data_dir(self.home)/'api-key.txt', payload)
            with self.assertRaises(SystemExit) as raised:
                self.mod.run('stop', home=self.home, is_loaded=lambda label: True,
                             search_sessions=lambda key: http.append(key),
                             bootout_fn=lambda label: booted.append(label))
            self.assertIn('no se detiene', str(raised.exception))
        self.assertEqual(http, [])
        self.assertEqual(booted, [])

    def test_unknown_action_does_not_touch_launchctl(self):
        with self.assertRaises(SystemExit):
            self.mod.run('not-an-action', home=self.home, is_loaded=lambda label: False)

if __name__=='__main__':
    unittest.main()
