"""Combine the tested portable layout with the current build for the update smoke."""
import importlib.util
import json
from pathlib import Path
import shutil
import sys
import zipfile


def fixture(portable, full, desktop, trial, public_key, version, fail):
    repo = Path(__file__).resolve().parents[2]
    spec = importlib.util.spec_from_file_location('build_windows', repo / 'packaging/buildWindows.py')
    build = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(build)
    trial = Path(trial)
    install = trial / 'Program'
    with zipfile.ZipFile(portable) as archive:
        archive.extractall(install)

    current = install / 'current'
    overrides = {}
    for name in ('HomeworkReminder.Desktop.exe', 'HomeworkReminder.Desktop.dll',
                 'HomeworkReminder.Desktop.deps.json', 'HomeworkReminder.Desktop.runtimeconfig.json', 'Velopack.dll',
                 'HomeworkReminder.UpdateWorker.exe'):
        path = Path(desktop) / name
        shutil.copyfile(path, current / name)
        overrides['lib/app/' + name] = path
    entries = json.loads((repo / 'packaging/backend-files.json').read_text(encoding='utf-8'))
    for name in entries:
        path = repo / 'data' / name
        target = current / 'data' / name
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(path, target)
        overrides['lib/app/data/' + name] = path
    if fail == 'backend-busy':
        # Deny shutdown for the test process only. The real endpoint still checks ownership and returns 409.
        server = current / 'data/server.py'
        source = server.read_text(encoding='utf-8')
        server.write_text(source.replace('def runtime_busy():\n',
                          "def runtime_busy():\n    if os.getenv('HOMEWORK_BETA_BUSY') == '1':\n        return True\n", 1),
                          encoding='utf-8')
    old = json.loads((current / 'installed-runtime.json').read_text(encoding='utf-8'))['version']
    feed = {'update_feed': 'https://127.0.0.1:1/', 'update_public_key': Path(public_key).read_text(encoding='ascii')}
    marker = dict(build.runtime_manifest(old, update_only=False), **feed)
    (current / 'python' / 'python-runtime.id').write_text(marker['python_runtime_id'], encoding='ascii')
    (current / 'python' / 'python314._pth').write_text(build.PYTHON_SEARCH_PATH, encoding='ascii')
    (current / 'installed-runtime.json').write_text(json.dumps(marker), encoding='utf-8')
    if fail in ('interrupted', 'baseline'):
        return
    content = {'lib/app/installed-runtime.json': json.dumps(dict(build.runtime_manifest(version, update_only=True), **feed))}
    if fail == 'rollback':
        content['lib/app/data/server.py'] = "raise SystemExit('Broken backend for rollback smoke')\n"
    elif fail == 'desktop-failure':
        content['lib/app/HomeworkReminder.Desktop.exe'] = b'The test desktop is not a Windows executable.\n'
    package = trial / f'BUCTHomeworkReminder.Desktop-{version}-full.nupkg'
    with zipfile.ZipFile(full) as source, zipfile.ZipFile(package, 'w', zipfile.ZIP_DEFLATED, compresslevel=1) as target:
        for name in ('BUCTHomeworkReminder.Desktop.nuspec', 'lib/app/sq.version'):
            content[name] = source.read(name).replace(f'<version>{old}</version>'.encode(), f'<version>{version}</version>'.encode())
        for entry in source.infolist():
            if (entry.is_dir() or entry.filename in overrides or entry.filename in content
                    or entry.filename.startswith('lib/app/python/')):
                continue
            with source.open(entry) as original, target.open(entry.filename, 'w') as saved:
                shutil.copyfileobj(original, saved)
        for name, path in overrides.items():
            if name not in content:
                target.write(path, name)
        for name, value in content.items():
            target.writestr(name, value)


if __name__ == '__main__':
    fixture(*sys.argv[1:])
