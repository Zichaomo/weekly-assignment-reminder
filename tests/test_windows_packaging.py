import hashlib
import importlib.util
import os
from pathlib import Path
import tempfile
import unittest


spec = importlib.util.spec_from_file_location(
    'build_windows', Path(__file__).resolve().parents[1] / 'packaging' / 'buildWindows.py')
build_windows = importlib.util.module_from_spec(spec)
spec.loader.exec_module(build_windows)


class WindowsReleaseTests(unittest.TestCase):
    def test_offline_installer_and_app_update_expect_the_same_pinned_runtime(self):
        installed = build_windows.runtime_manifest('0.1.0', update_only=False)
        update = build_windows.runtime_manifest('0.2.0', update_only=True)
        self.assertEqual(installed['python_layout'], 'embedded')
        self.assertEqual(update['python_layout'], 'shared')
        self.assertRegex(installed['python_runtime_id'], r'^[a-f0-9]{64}$')
        self.assertEqual(installed['python_runtime_id'], update['python_runtime_id'])

    def test_update_configuration_is_optional_and_requires_https_and_public_key(self):
        self.assertEqual(build_windows.update_configuration(None, None), {})
        with tempfile.TemporaryDirectory() as tmp:
            key = Path(tmp) / 'publisher.pem'
            public_pem = '-----BEGIN PUBLIC KEY-----\nAAAA\n-----END PUBLIC KEY-----\n'
            key.write_text(public_pem, encoding='ascii')
            for feed in ('http://example.test/', 'https://user@example.test/', 'https://example.test/?key=secret'):
                with self.subTest(feed=feed), self.assertRaises(ValueError):
                    build_windows.update_configuration(feed, key)
            with self.assertRaises(ValueError):
                build_windows.update_configuration('https://example.test/', None)
            self.assertEqual(build_windows.update_configuration('https://example.test/releases/', key), {
                'update_feed': 'https://example.test/releases/', 'update_public_key': public_pem,
            })
            key.write_text('-----BEGIN PRIVATE KEY-----\nAAAA\n-----END PRIVATE KEY-----\n', encoding='ascii')
            with self.assertRaises(ValueError):
                build_windows.update_configuration('https://example.test/', key)

    def test_published_artifacts_are_new_files_with_valid_checksums(self):
        with tempfile.TemporaryDirectory() as tmp:
            work = Path(tmp)
            staging = work / 'private-staging'
            release = work / 'releases' / '0.1.0-trial'
            staging.mkdir()
            files = {'BUCTHomeworkReminder.Desktop-win-Setup.exe': b'test setup',
                     'BUCTHomeworkReminder.Desktop-win-Portable.zip': b'test zip',
                     'releases.win.json': b'{}'}
            for name, content in files.items():
                (staging / name).write_bytes(content)

            build_windows.publish_release(staging, release)

            for name, content in files.items():
                self.assertEqual((release / name).read_bytes(), content)
                self.assertFalse(os.path.samefile(staging / name, release / name))
            checksums = (release / 'SHA256SUMS.txt').read_text(encoding='ascii').splitlines()
            self.assertEqual(checksums, [f'{hashlib.sha256(files[name]).hexdigest()}  {name}'
                                         for name in sorted(files) if name.endswith(('.exe', '.zip'))])

    def test_missing_setup_leaves_no_public_release(self):
        with tempfile.TemporaryDirectory() as tmp:
            work = Path(tmp)
            staging = work / 'private-staging'
            release = work / 'releases' / '0.1.0-trial'
            staging.mkdir()
            (staging / 'releases.win.json').write_text('{}', encoding='utf-8')

            with self.assertRaisesRegex(RuntimeError, 'did not produce a Windows installer'):
                build_windows.publish_release(staging, release)

            self.assertFalse(release.exists())

    def test_requested_msi_is_required_and_checksummed(self):
        with tempfile.TemporaryDirectory() as tmp:
            work = Path(tmp)
            staging = work / 'build'
            release = work / 'release'
            staging.mkdir()
            setup_name = 'BUCTHomeworkReminder.Desktop-win-Setup.exe'
            (staging / setup_name).write_bytes(b'test setup')

            with self.assertRaisesRegex(RuntimeError, 'did not produce an MSI'):
                build_windows.publish_release(staging, release, require_msi=True)
            self.assertFalse(release.exists())

            msi_name = 'BUCTHomeworkReminder.Desktop-win-DeploymentTool.msi'
            (staging / msi_name).write_bytes(b'test msi')
            build_windows.publish_release(staging, release, require_msi=True)
            checksum = hashlib.sha256(b'test msi').hexdigest()
            self.assertIn(f'{checksum}  {msi_name}', (release / 'SHA256SUMS.txt').read_text(encoding='ascii'))
