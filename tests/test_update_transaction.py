import hashlib
from contextlib import closing
import json
from pathlib import Path
import sqlite3
import sys
import tempfile
import unittest
import zipfile
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'data'))

import server
import task_run
import update_worker
from platform_lock import LockTimeout


class UpdateTransactionTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)
        self.data = self.root / 'state'
        self.data.mkdir()

    def test_scheduled_work_and_updater_cannot_enter_together(self):
        with update_worker.maintenance_lock(self.data):
            with self.assertRaises(LockTimeout):
                with update_worker.maintenance_lock(self.data):
                    self.fail('A scheduled run entered during maintenance')
        with update_worker.maintenance_lock(self.data):
            pass

    def test_installed_mutations_reject_during_recovery(self):
        handler = server.Handler.__new__(server.Handler)
        handler.path = '/api/manual'
        with patch.object(server, 'UPDATE_USER_DATA', self.data), patch.object(server, 'UPDATE_INSTALLED', True), \
                patch.object(handler, '_do_POST') as mutate, patch.object(handler, '_send') as send:
            marker = update_worker.active_path(self.data)
            marker.parent.mkdir(parents=True)
            marker.write_text('{}', encoding='utf-8')
            handler.do_POST()
            mutate.assert_not_called()
            self.assertEqual(send.call_args.args[0], 409)

    def test_scheduled_invocation_defers_when_recovery_marker_remains(self):
        marker = update_worker.active_path(self.data)
        marker.parent.mkdir(parents=True)
        marker.write_text('{}', encoding='utf-8')
        with patch.object(task_run, 'INSTALLED', True), patch.object(task_run, 'USER_DATA', self.data), \
                patch.object(task_run, '_run') as run, patch.object(task_run, 'log_line'), patch.object(task_run, 'log_task'):
            self.assertEqual(task_run.main(), 75)
            run.assert_not_called()

    def test_snapshot_includes_committed_wal_and_probe_has_own_files(self):
        source = self.data / 'cache' / 'homework.sqlite3'
        source.parent.mkdir()
        with closing(sqlite3.connect(source)) as writer:
            writer.execute('PRAGMA journal_mode = WAL')
            writer.execute('CREATE TABLE homework (title)')
            writer.execute("INSERT INTO homework VALUES ('手动作业')")
            writer.commit()
            backup = self.root / 'backup'
            (self.data / 'manual.json').write_text('[]', encoding='utf-8')
            update_worker.snapshot(self.data, backup)
            with closing(sqlite3.connect(backup / 'cache' / 'homework.sqlite3')) as saved:
                self.assertEqual(saved.execute('SELECT title FROM homework').fetchall(), [('手动作业',)])
            (backup / 'manual.json').write_text('[1]', encoding='utf-8')
            self.assertEqual((self.data / 'manual.json').read_text(encoding='utf-8'), '[]')

    def test_worker_rechecks_the_candidate_before_use(self):
        cached = self.root / 'cached.nupkg'
        staged = self.root / 'staged.nupkg'
        cached.write_bytes(b'signed package')
        expected = hashlib.sha256(cached.read_bytes()).hexdigest()
        update_worker.stage_package(cached, staged, 14, expected)
        self.assertEqual(staged.read_bytes(), cached.read_bytes())
        cached.write_bytes(b'altered bytes!')
        with self.assertRaisesRegex(ValueError, 'SHA-256'):
            update_worker.stage_package(cached, self.root / 'damaged.nupkg', 14, expected)

    def test_staging_uses_the_original_runtime_without_stopping_it(self):
        work = self.data / 'updates' / 'transaction'
        work.mkdir(parents=True)
        current = self.root / 'install' / 'current'
        current.mkdir(parents=True)
        runtime = current / 'python' / 'vcruntime140.dll'
        runtime.parent.mkdir()
        runtime.write_bytes(b'installed')
        original = runtime.stat().st_ino
        archive = self.root / 'signed.nupkg'
        archive.write_bytes(b'signed')
        request = {'userData': str(self.data), 'program': str(current), 'version': 'B',
                   'sha256': hashlib.sha256(b'signed').hexdigest(), 'size': 6, 'package': str(archive)}
        with patch.object(update_worker, 'prepare_candidate') as stage, patch.object(update_worker, 'stop_backend') as stop, \
                patch.object(update_worker.shutil, 'copytree', side_effect=AssertionError('old tree was copied')):
            update_worker.run_step(work, request, 'stage')
        stage.assert_called_once_with(current, current.with_name('stage-transaction'), work, work / 'candidate.nupkg', 'B')
        stop.assert_not_called()
        self.assertEqual(runtime.stat().st_ino, original)
        self.assertFalse((work / 'python').exists())

    def test_staged_package_contents_are_validated(self):
        current = self.root / 'program'
        current.mkdir()
        package = self.root / 'full.nupkg'
        files = {'installed-runtime.json': b'{"version":"B","architecture":"win-x64","python_layout":"shared"}',
                 'sq.version': b'package manifest', 'HomeworkReminder.Desktop.exe': b'desktop',
                 'HomeworkReminder.UpdateWorker.exe': b'worker',
                 'data/server.py': b'backend'}
        with zipfile.ZipFile(package, 'w') as archive:
            for name, contents in files.items():
                archive.writestr(f'lib/app/{name}', contents)
                target = current / name
                target.parent.mkdir(exist_ok=True)
                target.write_bytes(contents)
            archive.writestr('lib/app/Squirrel.exe', b'Velopack legacy updater alias')
            archive.writestr('lib/app/Desktop_ExecutionStub.exe', b'Velopack root launcher')
        update_worker.validate_candidate(current, package, 'B')
        (current / 'data/server.py').write_bytes(b'changed')
        with self.assertRaisesRegex(update_worker.UpdateFailed, 'server.py'):
            update_worker.validate_candidate(current, package, 'B')

    def test_update_checks_runtime_compatibility_before_extraction(self):
        package = self.root / 'release.nupkg'
        installed = {'python_runtime_id': 'a' * 64, 'python': '3.14.11', 'architecture': 'win-x64'}
        candidate = dict(installed, version='B', python_layout='shared')

        def make_release(metadata, *, include_crt=False):
            with zipfile.ZipFile(package, 'w') as archive:
                archive.writestr('lib/app/installed-runtime.json', json.dumps(metadata))
                if include_crt:
                    archive.writestr('lib/app/python/vcruntime140.dll', b'fixture')

        make_release(candidate)
        update_worker.validate_update_payload(package, installed, 'B')
        make_release(candidate, include_crt=True)
        with self.assertRaisesRegex(update_worker.UpdateFailed, '运行库文件'):
            update_worker.validate_update_payload(package, installed, 'B')
        make_release(dict(candidate, python_runtime_id='b' * 64))
        with self.assertRaisesRegex(update_worker.UpdateFailed, '运行库版本'):
            update_worker.validate_update_payload(package, installed, 'B')


if __name__ == '__main__':
    unittest.main()
