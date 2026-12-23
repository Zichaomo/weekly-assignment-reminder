"""Apply an already authenticated full package outside the running installation."""
import hashlib
import json
import os
from pathlib import Path
import shutil
import socket
import sqlite3
import subprocess
import sys
import time
import zipfile
from contextlib import closing
from http.client import HTTPConnection
from urllib.error import HTTPError

from platform_lock import FetchLock, process_info

EXE = 'HomeworkReminder.Desktop.exe'
NO_WINDOW = getattr(subprocess, 'CREATE_NO_WINDOW', 0)


class UpdateFailed(RuntimeError):
    pass


def active_path(user_data):
    return user_data / 'updates' / 'active.json'


def maintenance_lock(user_data, wait_sec=0):
    return FetchLock(user_data / 'updates' / 'maintenance.lock', wait_sec=wait_sec)


def write_json(path, value):
    partial = path.with_suffix('.writing')
    with partial.open('w', encoding='utf-8') as output:
        json.dump(value, output, ensure_ascii=False)
        output.flush()
        os.fsync(output.fileno())
    os.replace(partial, path)


def read_json(path):
    return json.loads(path.read_text(encoding='utf-8'))


def installed_python(current):
    info = read_json(current / 'installed-runtime.json')
    folder = current / 'python'
    if info.get('python_layout') == 'shared':
        folder = current.parent / ('python-runtime-' + info['python_runtime_id'][:16])
    return folder / 'python.exe'


def stage_package(source, target, size, digest):
    if source.stat().st_size != size:
        raise ValueError('更新包大小与签名索引不符。')
    shutil.copyfile(source, target)
    with target.open('rb') as package:
        matches = target.stat().st_size == size and hashlib.file_digest(package, 'sha256').hexdigest() == digest.lower()
    if not matches:
        target.unlink()
        raise ValueError('更新包 SHA-256 与签名索引不符。')


def snapshot(user_data, target):
    target.mkdir()
    relative = Path('cache') / 'homework.sqlite3'
    database = user_data / relative
    if database.is_file():
        (target / relative.parent).mkdir()
        deadline = time.monotonic() + 25

        def report_backup(_status, _remaining, _total):
            if time.monotonic() >= deadline:
                raise UpdateFailed('等待本机数据库快照超时。')

        with closing(sqlite3.connect(database.resolve().as_uri() + '?mode=ro', uri=True, timeout=5)) as source, \
                closing(sqlite3.connect(target / relative)) as destination:
            source.backup(destination, pages=256, progress=report_backup)
            if destination.execute('PRAGMA quick_check').fetchone() != ('ok',):
                raise UpdateFailed('本机数据库完整性检查未通过。')
    for name in ('manual.json', 'courses.json', 'course_rules.json',
                 'blacklist.json', 'test_blacklist.json', 'elective.json'):
        if (user_data / name).is_file():
            shutil.copyfile(user_data / name, target / name)


def copy_program_file(source, destination):
    if os.name != 'nt':
        return shutil.copyfile(source, destination)
    # Use the system copy operation for Windows program files.
    import ctypes
    from ctypes import wintypes

    copy_file = ctypes.WinDLL('kernel32', use_last_error=True).CopyFileW
    copy_file.argtypes = (wintypes.LPCWSTR, wintypes.LPCWSTR, wintypes.BOOL)
    copy_file.restype = wintypes.BOOL
    if not copy_file(str(source), str(destination), True):
        raise ctypes.WinError(ctypes.get_last_error())
    return destination


def loopback(port, route, body=None):
    if type(port) is not int or not 1024 <= port <= 65535 or port == 8277:
        raise UpdateFailed('安装版后台端口无效。')
    origin = f'http://127.0.0.1:{port}'
    payload = json.dumps(body).encode() if body is not None else None
    with closing(HTTPConnection('127.0.0.1', port, timeout=2)) as client:
        client.request('GET' if payload is None else 'POST', route, body=payload,
                       headers={'Content-Type': 'application/json', 'Origin': origin})
        with client.getresponse() as response:
            if response.status != 200:
                raise HTTPError(origin + route, response.status, response.reason, response.headers, None)
            return json.load(response)


def wait_process(pid, started, timeout):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        state, stamp = process_info(pid)
        if state == 'dead' or (stamp is not None and started is not None and stamp != started):
            return
        time.sleep(0.15)
    raise UpdateFailed('等待本安装实例退出超时。')


def stop_backend(request):
    port = request['port']
    try:
        runtime = loopback(port, '/api/runtime')
    except OSError as error:
        # A refused connection is the only safe indication that the backend stopped.
        reason = getattr(error, 'reason', error)
        if isinstance(reason, ConnectionRefusedError):
            return False
        raise UpdateFailed('无法确认安装版后台状态。') from error
    if (runtime.get('api_version') != 1 or not runtime.get('installed')
            or runtime.get('instance_id') != request['instance']):
        raise UpdateFailed('后台身份已变化，更新延期。')
    pid = runtime['pid']
    state, started = process_info(pid)
    if state != 'alive':
        raise UpdateFailed('后台进程已变化，请重试更新。')
    try:
        loopback(port, '/api/shutdown', {'expected_pid': pid})
    except HTTPError as error:
        if error.code == 409:
            raise UpdateFailed('后台仍有任务运行，请完成后再更新。') from error
        raise
    wait_process(pid, started, 12)
    return True


def probe(current, work, version):
    if read_json(current / 'installed-runtime.json').get('version') != version:
        raise UpdateFailed('更新后的安装版本不符。')
    local = work / 'probe-profile'
    copy = local / 'BUCTHomeworkReminder' / 'UserData'
    shutil.copytree(work / 'backup', copy)
    env = {key: value for key, value in os.environ.items()
           if not key.upper().startswith(('HOMEWORK_', 'BUCT_', 'PYTHON'))}
    with socket.socket() as local_port:
        local_port.bind(('127.0.0.1', 0))
        port = local_port.getsockname()[1]
    (copy / 'backend-port.txt').write_text(str(port), encoding='ascii')
    env.update(LOCALAPPDATA=str(local), HOMEWORK_UPDATE_PROBE='1')
    backend_env = dict(env, HOMEWORK_USER_DATA=str(copy), HOMEWORK_CONSOLE_PORT=str(port))
    data = current / 'data'
    with subprocess.Popen([str(installed_python(current)), '-B', str(data / 'server.py'), '--background'],
                          cwd=data, env=backend_env, creationflags=NO_WINDOW) as backend:
        try:
            deadline = time.monotonic() + 15
            while backend.poll() is None and time.monotonic() < deadline:
                try:
                    if loopback(port, '/api/runtime').get('pid') == backend.pid:
                        break
                except OSError:
                    pass
                time.sleep(0.15)
            else:
                raise UpdateFailed('新版后台健康检查失败。')
            probe_desktop(current, env)
        finally:
            if backend.poll() is None:
                backend.kill()
                backend.wait(timeout=8)


def probe_desktop(current, env):
    with subprocess.Popen([str(current / EXE), '--update-probe'], cwd=current, env=env) as desktop:
        try:
            if desktop.wait(timeout=40):
                raise UpdateFailed('新版桌面或后台健康检查失败。')
        except subprocess.TimeoutExpired as error:
            desktop.kill()
            desktop.wait(timeout=5)
            raise UpdateFailed('新版健康检查超时。') from error


def apply_package(staging, work, package):
    with subprocess.Popen([str(staging / 'Update.exe'), '--silent', '--rootDir', str(staging),
                           '--packageDir', str(staging / 'packages'),
                           '--log', str(work / 'velopack.log'),
                           'apply', '--norestart', '--package', str(package)],
                          cwd=staging, creationflags=NO_WINDOW) as updater:
        try:
            if updater.wait(timeout=110):
                raise UpdateFailed('Windows 更新器未能展开新版，请查看 velopack.log。')
        except subprocess.TimeoutExpired as error:
            updater.kill()
            updater.wait(timeout=10)
            raise UpdateFailed('Windows 更新器展开新版超时。') from error
        except Exception:
            if updater.poll() is None:
                updater.kill()
                updater.wait(timeout=10)
            raise


def validate_candidate(candidate, package, version):
    info = read_json(candidate / 'installed-runtime.json')
    if info.get('version') != version or info.get('architecture') != 'win-x64' or info.get('python_layout') != 'shared':
        raise UpdateFailed('新版的版本或架构与更新索引不一致。')
    required = {EXE, 'HomeworkReminder.UpdateWorker.exe', 'data/server.py',
                'installed-runtime.json', 'sq.version'}
    checked = set()
    with zipfile.ZipFile(package) as archive:
        prefix = 'lib/app/'
        for item in archive.infolist():
            if item.is_dir() or not item.filename.startswith(prefix):
                continue
            name = item.filename.removeprefix(prefix)
            # Velopack consumes its migration alias and root launcher outside current.
            if name == 'Squirrel.exe' or ('/' not in name and name.endswith('_ExecutionStub.exe')):
                continue
            if any(part in ('', '.', '..') or ':' in part or '\\' in part for part in name.split('/')):
                raise UpdateFailed('更新包中的程序文件路径无效。')
            path = candidate / name
            if not path.is_file() or path.stat().st_size != item.file_size:
                raise UpdateFailed(f'新版程序文件缺失或大小不符：{path.name}')
            with path.open('rb') as expanded, archive.open(item) as signed:
                if hashlib.file_digest(expanded, 'sha256').digest() != hashlib.file_digest(signed, 'sha256').digest():
                    raise UpdateFailed(f'新版程序文件摘要不符：{path.name}')
            checked.add(name)
    if not required <= checked:
        raise UpdateFailed('完整更新包缺少桌面或后台启动所需的文件。')


def validate_update_payload(package, installed, version):
    with zipfile.ZipFile(package) as archive:
        manifest = archive.getinfo('lib/app/installed-runtime.json')
        if manifest.file_size > 16 * 1024:
            raise UpdateFailed('更新包的运行库清单无效。')
        candidate = json.loads(archive.read(manifest))
        if (candidate.get('version') != version or candidate.get('architecture') != 'win-x64'
                or candidate.get('python_layout') != 'shared'):
            raise UpdateFailed('需要与本机兼容的应用更新包。')
        identifiers = ('python_runtime_id', 'python', 'architecture')
        if (not installed.get('python_runtime_id')
                or any(candidate.get(key) != installed.get(key) for key in identifiers)):
            raise UpdateFailed('运行库版本已变化，请使用该版本的完整离线安装包。')
        for item in archive.infolist():
            name = item.filename.replace('\\', '/').casefold()
            if name.startswith('lib/app/') and (
                name.startswith(('lib/app/python/', 'lib/app/python-runtime/', 'lib/app/python-runtime-'))
                or name.rsplit('/', 1)[-1] in ('vcruntime140.dll', 'vcruntime140_1.dll')
            ):
                raise UpdateFailed('应用更新包包含应由离线安装包提供的运行库文件。')


def prepare_candidate(current, staging, work, package, version):
    validate_update_payload(package, read_json(current / 'installed-runtime.json'), version)
    candidate = staging / 'current'
    candidate.mkdir(parents=True)
    # Velopack works on an independent locator and does not register the staging tree as an installation.
    (staging / '.portable').touch()
    copy_program_file(current.parent / 'Update.exe', staging / 'Update.exe')
    copy_program_file(current / 'sq.version', candidate / 'sq.version')
    apply_package(staging, work, package)
    validate_candidate(candidate, package, version)
    return candidate


def restart_backend(current, user_data, port):
    backend_env = dict(os.environ, HOMEWORK_USER_DATA=str(user_data), HOMEWORK_CONSOLE_PORT=str(port))
    data = current / 'data'
    subprocess.Popen([str(installed_python(current)), '-B', str(data / 'server.py'), '--background'],
                     cwd=data, env=backend_env, creationflags=NO_WINDOW, close_fds=True)


def run_step(work, request, step):
    current = Path(request['program'])
    user_data = Path(request['userData'])
    if step == 'stage':
        size = request['size']
        install_need = max(size * 4, sum(path.stat().st_size for path in current.rglob('*') if path.is_file())) + 64 * 1024**2
        data_need = size
        sqlite_file = user_data / 'cache' / 'homework.sqlite3'
        if sqlite_file.is_file():
            data_need += 3 * sqlite_file.stat().st_size
        if current.stat().st_dev == work.stat().st_dev:
            install_need += data_need
        if shutil.disk_usage(current.parent).free < install_need or shutil.disk_usage(work).free < data_need:
            raise UpdateFailed('安装目录或更新缓存所在磁盘空间不足。')
        package = work / 'candidate.nupkg'
        stage_package(Path(request['package']), package, size, request['sha256'])
        staging = current.parent / ('stage-' + work.name)
        prepare_candidate(current, staging, work, package, request['version'])
    elif step == 'quiesce':
        if stop_backend(request):
            (work / 'backend-stopped').touch()
        snapshot(user_data, work / 'backup')
    elif step == 'probe':
        probe(current, work, request['version'])
    elif step == 'restart-backend':
        restart_backend(current, user_data, request['port'])
    else:
        raise ValueError('Invalid update step')


def main():
    step, folder = sys.argv[1:]
    work = Path(folder).resolve()
    try:
        run_step(work, read_json(work / 'request.json'), step)
    except Exception as error:
        message = str(error) if isinstance(error, UpdateFailed) else f'更新检查失败（{type(error).__name__}）。'
        write_json(work / (step + '-error.json'), {'error': message, 'exception': type(error).__name__,
                                                   'winerror': getattr(error, 'winerror', None)})
        return 1
    return 0


if __name__ == '__main__':
    sys.exit(main())
