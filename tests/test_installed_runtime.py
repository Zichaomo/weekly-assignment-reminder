import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

from helpers import DATA


class InstalledRuntimeTests(unittest.TestCase):
    def test_program_and_user_data_are_split_for_the_backend_and_its_child(self):
        code = """
import json
from pathlib import Path
import subprocess
import sys
import alert, cache_store, console_runtime, course_rules, edge_cred, fetch_log
import hub, local_settings, login, manual, notify, platform_lock, schedule_status
import scrape, server, weekly
from runtime_paths import PROGRAM_DIR, USER_DATA
paths = [local_settings.config_path(), cache_store.cache_settings()['db_path'],
         cache_store.cache_settings()['assets_dir'], course_rules.path(), manual.MANUAL_FILE,
         hub.MANUAL_FILE, login.PROFILE_DIR, login.STATE_FILE, edge_cred.PROFILE_DIR,
         scrape.STATE_FILE, scrape.COURSES_FILE, scrape.ELECTIVES_FILE, scrape.DEBUG_DIR,
         notify.PUSH_LOG, notify.PART_LOG, fetch_log.FETCH_LOG, platform_lock.DEFAULT_LOCK,
         alert.CONFIG_FILE, alert.LOG_FILE, weekly.ROOT, schedule_status.ROOT, server.Handler.LOG_FILE]
assert all(path.is_relative_to(USER_DATA) for path in paths), [str(path) for path in paths if not path.is_relative_to(USER_DATA)]
assert server.PAGE_FILE.is_relative_to(PROGRAM_DIR) and server.PAGE_FILE.is_file()
assert weekly.PROGRAM_DIR == PROGRAM_DIR and notify.PROGRAM_DIR == PROGRAM_DIR
assert console_runtime.ROOT == PROGRAM_DIR
assert schedule_status.snapshot()['available'] is False
child = subprocess.run([sys.executable, '-X', 'utf8', '-B', '-c',
                        'import json, login, runtime_paths; print(json.dumps([str(runtime_paths.USER_DATA), str(login.STATE_FILE)]))'],
                       check=True, capture_output=True, text=True, timeout=12)
print(child.stdout)
"""
        with tempfile.TemporaryDirectory(prefix="homework-installed-") as directory:
            state = Path(directory) / "试装 私有数据"
            state.mkdir()
            env = {key: val for key, val in os.environ.items() if not key.startswith("HOMEWORK_")}
            env["HOMEWORK_USER_DATA"] = str(state)
            result = subprocess.run([sys.executable, "-X", "utf8", "-B", "-c", code], cwd=DATA,
                                    env=env, capture_output=True, text=True, encoding="utf-8", timeout=25)
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertEqual([Path(path) for path in json.loads(result.stdout)],
                             [state.resolve(), state.resolve() / "storage_state.json"])

    def test_packaging_manifest_selects_only_the_public_back_end(self):
        from pathlib import PurePosixPath
        build = DATA.parent / "packaging"
        manifest = json.loads((build / "backend-files.json").read_text(encoding="utf-8"))
        paths = {PurePosixPath(name) for name in manifest}
        self.assertIn(PurePosixPath("server.py"), paths)
        self.assertIn(PurePosixPath("runtime_paths.py"), paths)
        self.assertIn(PurePosixPath("ui/index.html"), paths)
        self.assertTrue(all(not path.is_absolute() and ".." not in path.parts and (DATA / path).is_file() for path in paths))
        self.assertFalse(any(path.suffix in {".sqlite3", ".jsonl", ".log"} or
                             path.name in {"config.json", "storage_state.json", "manual.json"}
                             or "browser-profile" in path.parts for path in paths))

    def test_default_install_tree_is_separate_from_the_user_data_tree(self):
        import importlib.util

        build = DATA.parent / "packaging" / "buildWindows.py"
        spec = importlib.util.spec_from_file_location("installer_builder", build)
        builder = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(builder)
        self.assertNotEqual(builder.PACK_ID.casefold(), "bucthomeworkreminder")


if __name__ == "__main__":
    unittest.main()
