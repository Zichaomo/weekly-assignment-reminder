"""Installed desktop first-use checkpoints and local-only preview."""
import json
from pathlib import Path
import tempfile
import threading

import cache_store
import local_settings
from local_settings import edge_available
import run_history

DAYS = 7
LOCK = threading.RLock()
ACTIVE = {'queued', 'running'}
STEPS = ('login', 'courses', 'fetch', 'preview')
LABELS = {'login': '正在验证学校登录', 'courses': '正在刷新课程表',
          'fetch': '正在检索作业和在线测试', 'preview': '正在生成班级与个人本地预览'}


def _path():
    return local_settings.config_path().with_name('first-use.json')


def _owner():
    cfg, _ = local_settings._read()
    protected = (cfg.get('school_account') or {}).get('protected')
    return cache_store.version_hash([cache_store.account_scope(), protected]) if protected else None


def _read(owner):
    try:
        state = json.loads(_path().read_text(encoding='utf-8'))
    except (OSError, ValueError):
        state = None
    if not owner or not isinstance(state, dict) or state.get('owner') != owner:
        return {'owner': owner, 'stage': 'login'}
    if state.get('stage') not in (*STEPS, 'ready', 'complete'):
        return {'owner': owner, 'stage': 'login'}
    if state.get('stage') in ('ready', 'complete') and state.get('generation') != _generation():
        return {'owner': owner, 'stage': 'login'}
    return state


def _generation():
    return cache_store._scope_identity_generation(cache_store.account_scope())


def _save(state):
    if state['owner'] != _owner():
        raise ValueError('学校账号已更换，请重新开始首次使用。')
    target = _path()
    with tempfile.NamedTemporaryFile(mode='w', encoding='utf-8', dir=target.parent,
                                    prefix='first-use-', suffix='.tmp', delete=False) as stream:
        temp = Path(stream.name)
        json.dump(state, stream, ensure_ascii=False, separators=(',', ':'))
    try:
        temp.replace(target)
    finally:
        temp.unlink(missing_ok=True)


def completed():
    with LOCK:
        return _read(_owner())['stage'] == 'complete'


def status():
    with LOCK:
        state = _read(_owner())
        task_id = state.get('task_id')
        record = cache_store.task_record(task_id) if task_id else None
        active = bool(record and record['status'] in ACTIVE)
        interruption = task_id and state['stage'] in STEPS and not state.get('error') and not active
        code = 'interrupted' if interruption else state.get('error_code')
        error = '上次任务中断，继续后会从已保存的步骤恢复。' if interruption else state.get('error')
        stage = state['stage']
        current = run_history.events(task_id, limit=1) if active else []
        scan_id = (record or {}).get('scan_id')
        return {'stage': stage, 'task_id': task_id, 'active': active, 'completed': stage == 'complete',
                'days': DAYS, 'edge': edge_available(), 'account': local_settings.account_status(),
                'error_code': code, 'error': error, 'preview': state.get('preview'),
                'missing_courses': state.get('missing_courses', []),
                'failed_courses': state.get('failed_courses', []),
                'activity': current[-1]['message'] if current else None,
                'progress': cache_store.scan_progress(scan_id) if active and scan_id else None}


def prepare(task_id):
    with LOCK:
        if not edge_available():
            raise ValueError('未找到 Microsoft Edge。请安装后重新检测。')
        owner = _owner()
        account = local_settings.account_status()
        if not owner or not account.get('password_saved') or account.get('error'):
            raise ValueError('请填写并保存学校账号和密码。')
        state = _read(owner)
        state.update(task_id=task_id, error=None, error_code=None, missing_courses=[], failed_courses=[])
        _save(state)
        return owner


def _coverage(result):
    coverage = result.get('coverage') or result.get('cache') or {}
    scan = coverage.get('scan') or {}
    missing = list(dict.fromkeys([*(coverage.get('missing_courses') or []), *(coverage.get('tests_missing_courses') or []),
                                   *(coverage.get('scope_mismatch_courses') or [])]))
    failed = list(dict.fromkeys([*(coverage.get('failed_courses') or []),
                                 *((result.get('warnings') or {}).get('failed_courses') or [])]))
    scan_id = scan.get('scan_id') if scan.get('status') == 'complete' and coverage.get('tests_requested') else None
    return scan_id if not missing and not failed else None, missing, failed


def _checkpoint(state, **updates):
    with LOCK:
        state.update(updates)
        _save(state)


def _fail(state, code, error, **extra):
    message = run_history.redact(error) or '首次使用操作未完成，请重试。'
    _checkpoint(state, error_code=code, error=message, **extra)
    return {'ok': False, 'error': message}


def run(owner, task_id, perform):
    with LOCK:
        state = _read(owner)
    if state.get('task_id') != task_id or state['stage'] not in STEPS:
        return {'ok': False, 'error': '首次使用任务已变化，请刷新状态。'}
    for stage in STEPS[STEPS.index(state['stage']):]:
        if owner != _owner():
            return {'ok': False, 'error': '学校账号已更换，请重新开始首次使用。'}
        run_history.emit(LABELS[stage])
        if stage == 'fetch':
            cache_store.update_task(task_id, 'running', scan_id=task_id)
        result = perform({'courses': 'refresh-courses'}.get(stage, stage),
                         {'days': DAYS, 'tests': True, 'desktop_auto_content': True, '_task_id': task_id}
                         if stage == 'fetch' else {'days': DAYS})
        if not result.get('ok'):
            next_step = 'login' if result.get('error_code') == 'auth_required' else stage
            code = {'login': 'login_failed', 'courses': 'courses_failed',
                    'fetch': 'fetch_failed', 'preview': 'preview_failed'}[stage]
            return _fail(state, code, result.get('error') or '操作未完成，请检查网络后重试。', stage=next_step)
        if stage == 'login':
            if result.get('login_verified') is not True or not local_settings.account_status().get('session_saved'):
                return _fail(state, 'login_failed', '尚未验证当前学校账号。')
            _checkpoint(state, stage='courses')
        elif stage == 'courses':
            _checkpoint(state, stage='fetch')
        elif stage == 'fetch':
            scan_id, missing, failed = _coverage(result)
            expected_scan = (cache_store.task_record(task_id) or {}).get('scan_id')
            if not scan_id or scan_id != expected_scan:
                from scrape import load_course_index
                courses = load_course_index() if missing or failed else {}
                return _fail(state, 'incomplete_scan', '部分课程未检索完整，请重试后生成首轮预览。',
                             missing_courses=[courses.get(str(lid), lid) for lid in missing],
                             failed_courses=[courses.get(str(lid), lid) for lid in failed])
            _checkpoint(state, stage='preview', scan_id=scan_id, generation=_generation())
        else:
            if (result.get('sent') is not False
                    or not all(isinstance(result.get(key), str) and result[key].strip() for key in ('message', 'message_personal'))):
                return _fail(state, 'preview_failed', '未生成完整的两份本地预览，请重试。')
            scan_id, _, _ = _coverage(result)
            if not scan_id or scan_id != state.get('scan_id') or state.get('generation') != _generation():
                return _fail(state, 'scan_changed', '当前账号的检索结果已变化，请重新检索。', stage='fetch')
            preview = {key: result[key] for key in
                       ('message', 'message_personal', 'images', 'images_personal', 'count_personal', 'count') if key in result}
            _checkpoint(state, stage='ready', preview={'ok': True, 'sent': False, **preview})
    return {'ok': True, 'scan_id': state.get('scan_id')}


def complete():
    with LOCK:
        state = _read(_owner())
        if state['stage'] == 'complete':
            return status()
        account = local_settings.account_status()
        if state['stage'] != 'ready' or not state.get('preview') or account.get('needs_login') or not account.get('session_saved'):
            raise ValueError('请先验证当前账号并生成两份本地预览。')
        _checkpoint(state, stage='complete')
        return status()
