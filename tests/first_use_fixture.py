"""Isolated loopback backend for the real desktop first-use window."""
import json
import os
from pathlib import Path
import sys
import time
from http.server import ThreadingHTTPServer

from helpers import DATA

state = Path(sys.argv[1]).resolve()
os.environ.update(HOMEWORK_CONFIG_PATH=str(state / 'config.json'),
                  HOMEWORK_CACHE_DB=str(state / 'cache.sqlite3'),
                  HOMEWORK_CACHE_ASSETS=str(state / 'assets'),
                  HOMEWORK_LOCK_PATH=str(state / 'platform.lock'),
                  HOMEWORK_ACCOUNT_SCOPE='first-use-windows-fixture')

import cache_store
import console_runtime
import first_use
import hub
import local_settings
import scrape
import server
import weekly

local_settings.INSTALLED = True
local_settings._protect = lambda data, decrypt=False: data
hub.ROOT = weekly.ROOT = state
hub.MANUAL_FILE = state / 'manual.json'
scrape.COURSES_FILE = state / 'courses.json'
scrape.BLACKLIST_FILE = state / 'course_blacklist.json'
scrape.TEST_BLACKLIST_FILE = state / 'test_blacklist.json'
scrape.ELECTIVES_FILE = state / 'electives.json'
server.Handler.LOG_FILE = state / 'server_error.log'

runtime_status = console_runtime.status
console_runtime.status = lambda: {**runtime_status(), 'installed': True}


def scenario():
    return json.loads((state / 'scenario.json').read_text(encoding='utf-8-sig'))


first_use.edge_available = lambda: scenario().get('edge', False)
index = {'101': '隔离课程甲', '102': '隔离课程乙'}


def fake_work(op, params):
    with (state / 'workflow.log').open('a', encoding='utf-8') as trace:
        trace.write(op + '\n')
    if op == 'login':
        if scenario().get('login') == 'cancel':
            return {'ok': False, 'error': '学校窗口已取消登录。'}
        time.sleep(5)
        (state / 'storage_state.json').write_text('{}', encoding='utf-8')
        local_settings.mark_logged_in()
        return {'ok': True, 'login_verified': True}
    if op == 'refresh-courses':
        scrape.COURSES_FILE.write_text(json.dumps({'courses': index}), encoding='utf-8')
        local_settings.mark_courses_refreshed()
        return {'ok': True, 'count': len(index)}
    if op == 'fetch':
        from datetime import datetime, timedelta
        scan_id = params['_task_id']
        partial = scenario().get('scan') == 'partial'
        version = cache_store.version_hash(index)
        cache_store.begin_scan(scan_id, mode='deadline-only', expected_lids=list(index),
                               requested_lids=list(index), tests_requested=True, course_index_version=version)
        deadline = (datetime.now() + timedelta(days=2)).strftime('%Y-%m-%d %H:%M')
        cache_store.commit_course_scan(scan_id, lid='101', course=index['101'],
                                       homeworks=[{'hwtid': '001', 'title': '首次使用验收作业', 'deadline': deadline}],
                                       tests=[], homework_status='ok', tests_status='empty', index_version=version)
        if not partial:
            cache_store.commit_course_scan(scan_id, lid='102', course=index['102'],
                                           homeworks=[], tests=[], homework_status='empty',
                                           tests_status='empty', index_version=version)
        cache_store.update_scan(scan_id, status='partial' if partial else 'complete', finished_at=time.time())
        return {'ok': True, 'cache': cache_store.coverage(expected_lids=index, current_index_version=version)}
    if op == 'preview':
        return hub.run_publish(params['days'], True, 'none')
    raise AssertionError('Fixture refuses any other task, including publication.')


server.run_task = fake_work
cache_store.init_db()
with ThreadingHTTPServer(('127.0.0.1', 0), server.Handler) as httpd:
    print(json.dumps({'port': httpd.server_port}), flush=True)
    httpd.serve_forever()
