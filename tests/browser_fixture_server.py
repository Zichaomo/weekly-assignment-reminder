# -*- coding: utf-8 -*-
"""Local-only HTTP fixture for the browser smoke test.

Seeds an isolated SQLite cache and serves the real console/API over
127.0.0.1.  It never imports platform credentials or opens a school page.
"""
from __future__ import annotations

import hashlib
import json
import os
import socket
import struct
import sys
import tempfile
import threading
import time
import zlib
from datetime import datetime, timedelta
from http.server import ThreadingHTTPServer
from pathlib import Path
from urllib.parse import urlparse

ROOT = Path(__file__).resolve().parents[1]
DATA = ROOT / "data"
sys.path.insert(0, str(DATA))


def png_bytes(width=400, height=300, color=(240, 220, 180)):
    def chunk(name, payload):
        return (struct.pack(">I", len(payload)) + name + payload
                + struct.pack(">I", zlib.crc32(name + payload) & 0xFFFFFFFF))
    rows = b"".join(b"\x00" + bytes(color) * width for _ in range(height))
    ihdr = struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0)
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", ihdr)
            + chunk(b"IDAT", zlib.compress(rows)) + chunk(b"IEND", b""))


def main():
    tmp = Path(tempfile.mkdtemp(prefix="homework-browser-smoke-"))
    env = {
        "HOMEWORK_CACHE_DB": str(tmp / "cache.sqlite3"),
        "HOMEWORK_CACHE_ASSETS": str(tmp / "assets"),
        "HOMEWORK_CONFIG_PATH": str(tmp / "config.json"),
        "HOMEWORK_LOCK_PATH": str(tmp / "platform.lock"),
        "HOMEWORK_ACCOUNT_SCOPE": "browser-smoke-isolated",
    }
    os.environ.update(env)
    (tmp / "config.json").write_text("{}", encoding="utf-8")

    import cache_store
    import content_pipeline
    import hub
    import manual
    import run_history
    import scrape
    import server
    import weekly
    import notify
    local_publish = hub.run_publish
    local_submit = server.submit_task
    local_task = server.run_task
    daily_desktop = os.environ.get('HOMEWORK_DESKTOP_DAILY_FIXTURE') == '1'
    management_desktop = os.environ.get('HOMEWORK_DESKTOP_MANAGEMENT_FIXTURE') == '1'

    # Hard isolation: no real config, platform fetch, browser launch, or send
    # entry point may run inside the fixture.
    cache_store._load_config = lambda: {}
    server.load_channel = lambda: "none"
    server.schedule_status.ROOT = tmp
    server.schedule_status.snapshot = lambda *a: {'available':True,'tasks':[
        {'name':'BUCT-Homework-Weekly','registered':True,'enabled':True,'state':3,
         'next_run':'2099-01-04 09:00:00','last_run':None,'matches_project':True}],
        'last_attempt':{},'last_success':{},'revision':'fixture-schedule'}
    server.console_runtime.launch_restart = lambda *a: (_ for _ in ()).throw(AssertionError('real restart forbidden in fixture'))
    server.Handler.LOG_FILE = tmp / "server_error.log"

    class FixtureIsolationError(RuntimeError):
        pass

    def blocked(name):
        def _blocked(*args, **kwargs):
            raise FixtureIsolationError(
                f"{name} is disabled in the browser fixture; "
                "refusing platform/send access")
        return _blocked

    server.submit_task = blocked("server.submit_task")
    server.schedule_control.change = blocked('schedule mutation')
    if management_desktop:
        weekly_schedule = {'name': 'BUCT-Homework-Weekly', 'registered': True, 'enabled': True, 'state': 3,
                           'schedule_time': '09:00', 'days': 7, 'next_run': '2099-01-04 09:00:00', 'matches_project': True}
        revision = 1

        def desktop_schedule(*args):
            return {'available': True, 'tasks': [dict(weekly_schedule)], 'revision': str(revision),
                    'last_attempt': {}, 'last_success': {}}

        def change_desktop_schedule(action, time_text, days, catchup):
            nonlocal revision
            if (not isinstance(time_text, str) or len(time_text) != 5 or not 1 <= days <= 30):
                raise ValueError('请选择有效的发布时间和提醒天数')
            if time_text == '13:13' and action == 'set':
                return {'ok': False, 'error': '未完成Windows权限确认，定时设置未保存。'}
            weekly_schedule.update(enabled=action == 'set', schedule_time=time_text, days=days,
                                   next_run=f'2099-01-04 {time_text}:00')
            revision += 1
            return {'ok': True, 'note': '隔离定时设置已保存'}

        server.schedule_status.snapshot = desktop_schedule
        server.schedule_control.change = change_desktop_schedule
    server.run_task = blocked("server.run_task")
    hub.run_publish = blocked("hub.run_publish")
    import edge_cred
    edge_cred.get_saved_credentials = blocked('real browser credentials')
    hub.run_content = blocked("hub.run_content")
    hub.run_refresh_courses = blocked("hub.run_refresh_courses")
    if hasattr(os, "startfile"):
        os.startfile = blocked("os.startfile")
    local_run_list = hub.run_list

    def guarded_run_list(days, fetch, *args, **kwargs):
        if fetch:
            raise FixtureIsolationError(
                "hub.run_list(fetch=True) is disabled in the browser fixture")
        return local_run_list(days, False, *args, **kwargs)

    hub.run_list = guarded_run_list

    # Keep every runtime file inside the temporary directory.
    scrape.COURSES_FILE = tmp / "courses.json"
    scrape.BLACKLIST_FILE = tmp / "course_blacklist.json"
    scrape.TEST_BLACKLIST_FILE = tmp / "test_blacklist.json"
    scrape.ELECTIVES_FILE = tmp / "electives.json"
    scrape.META_BACKUP_FILE = tmp / "courses.meta.bak.json"
    scrape.SCAN_SNAPSHOT_FILE = tmp / "courses.scan.json"
    hub.MANUAL_FILE = tmp / "manual.json"
    manual.MANUAL_FILE = tmp / "manual.json"
    hub.MANUAL_FILE.write_text("[]", encoding="utf-8")
    hub.ROOT = weekly.ROOT = tmp
    hub.fetch_log.log_fetch = lambda *a, **kw: None
    notify.load_config = lambda: {'channel':'none'}
    notify.dispatch = blocked('notify.dispatch')
    index = {"101": "fixture课程 A"}
    scrape.COURSES_FILE.write_text(json.dumps(
        {"refreshed_at": "fixture", "courses": index, "meta": {}},
        ensure_ascii=False), encoding="utf-8")
    scrape.BLACKLIST_FILE.write_text('{"courses": {}}', encoding="utf-8")
    scrape.TEST_BLACKLIST_FILE.write_text('{"courses": {}}', encoding="utf-8")
    scrape.ELECTIVES_FILE.write_text('{"courses": {}}', encoding="utf-8")

    scope = cache_store.account_scope()
    deadline = (datetime.now() + timedelta(days=5)).strftime("%Y-%m-%d %H:%M")
    cache_store.begin_scan("smoke-scan", mode="deadline-only", expected_lids=["101"],
                           requested_lids=["101"], tests_requested=False,
                           course_index_version=cache_store.version_hash(index), scope=scope)
    cache_store.commit_course_scan(
        "smoke-scan", lid="101", course="fixture课程 A",
        homeworks=[{"hwtid": "9001", "title": "fixture作业（脱敏）",
                    "deadline": deadline, "submit_url": 'https://course.buct.edu.cn/fixture-submit',
                    "result_url": 'https://course.buct.edu.cn/fixture-result',
                    "submit_state": 'submitted', "submitted": True},
                   {"hwtid":"9002", "title":"fixture有效摘要", "deadline":
                    (datetime.now()+timedelta(days=6)).strftime('%Y-%m-%d %H:%M')},
                   {"hwtid":"9003", "title":"fixture通用说明", "deadline":
                    (datetime.now()+timedelta(days=6)).strftime('%Y-%m-%d %H:%M')}],
        tests=[], homework_status="ok", tests_status="disabled",
        index_version=cache_store.version_hash(index), scope=scope)
    cache_store.update_scan("smoke-scan", status="complete", finished_at=time.time())
    item = cache_store.load_items(scope)[0]
    assets_dir = Path(cache_store.cache_settings()["assets_dir"])
    assets_dir.mkdir(parents=True, exist_ok=True)

    def cache_image(raw, width, height):
        asset_id = hashlib.sha256(raw).hexdigest()
        image_path = assets_dir / f"{asset_id}.png"
        image_path.write_bytes(raw)
        return asset_id, {
            "asset_id": asset_id, "sha256": asset_id,
            "path": str(image_path), "original_path": str(image_path),
            "display_path": str(image_path), "mime": "image/png",
            "width": width, "height": height, "bytes": len(raw),
            "source_url": "https://course.buct.edu.cn/fixture.png",
            "crop_safe": True,
        }

    image = png_bytes(400, 300, (240, 220, 180))
    asset_id, asset = cache_image(image, 400, 300)
    cell_image = png_bytes(480, 360, (205, 225, 240))
    cell_asset_id, cell_asset = cache_image(cell_image, 480, 360)
    blocks = [
        {"id": "p1", "type": "paragraph", "text": "fixture正文：完成第 1、2 题",
         "segments": [{"type": "text", "text": "fixture正文：完成第 1、2 题"}]},
        {"id": "t1", "type": "table", "rows": [["题目", "要求"], ["1", "作图并说明"]],
         "cells": [[{"text": "题目", "header": True, "blocks": []},
                    {"text": "要求", "header": True, "blocks": []}],
                   [{"text": "1", "header": False, "blocks": []},
                    {"text": "", "header": False, "blocks": [
                        {"id": "cell-p1", "type": "paragraph",
                         "text": "作图并说明",
                         "segments": [{"type": "text", "text": "作图并说明"}]},
                        {"id": "cell-p2", "type": "paragraph",
                         "text": "表格内图片：",
                         "segments": [{"type": "text", "text": "表格内图片："}]},
                        {"id": "cell-img", "type": "image",
                         "asset_id": cell_asset_id, "status": "ready",
                         "crop_safe": True, "width": 480, "height": 360,
                         "mime": "image/png", "alt": "表格单元格图片"}]}]]},
        {"id": "p2", "type": "paragraph", "text": "图片：",
         "segments": [{"type": "text", "text": "图片："},
                      {"type": "image", "asset_id": asset_id, "status": "ready",
                       "crop_safe": True, "width": 400, "height": 300,
                       "mime": "image/png", "alt": "正文图片"}]},
        {"id": "a1", "type": "attachment", "text": "fixture题目附件.pdf",
         "url": "https://course.buct.edu.cn/fixture-assignment.pdf"},
    ]
    cache_store.save_content(item["item_key"], {
        "status": "ready", "source_url": "https://course.buct.edu.cn/fixture",
        "source_hash": "fixture-hash", "source_version": "fixture-v1",
        "blocks": blocks, "asset_ids": [asset_id, cell_asset_id],
        "assets": [asset, cell_asset],
        "text": "fixture正文：完成第 1、2 题"}, scope=scope)

    for entry in cache_store.load_items(scope):
        if entry.get('hwtid') not in ('9002','9003'):
            continue
        raw = ('<p>提交图片</p><p>习题：10-11、10-13、10-21。</p>'
               if entry['hwtid']=='9002' else '<p>提交图片</p><p>一页作为一张照片，正放，不要倒置。</p>')
        result=content_pipeline.ingest_html(raw,'https://course.buct.edu.cn/fixture')
        cache_store.save_content(entry['item_key'],result,scope=scope)

    if os.environ.get('HOMEWORK_DESKTOP_FIXTURE') == '1':
        index['202'] = '示例选修课'
        scrape.COURSES_FILE.write_text(json.dumps({'courses': index}, ensure_ascii=False), encoding='utf-8')
        scrape.save_electives({'courses': {'202': {'name': index['202']}}})
        scan = 'desktop-scan'
        version = cache_store.version_hash(index)
        cache_store.begin_scan(scan, mode='deadline-only', expected_lids=index, tests_requested=daily_desktop,
                               course_index_version=version, scope=scope)
        existing = cache_store.load_items(scope)
        elective = {'hwtid': '9101', 'title': '个人提醒选修作业',
                    'deadline': (datetime.now()+timedelta(days=5, hours=2)).strftime('%Y-%m-%d %H:%M')}
        for lid, rows in [('101', existing), ('202', [elective])]:
            cache_store.commit_course_scan(scan, lid=lid, course=index[lid], homeworks=rows, tests=[],
                                           homework_status='ok', tests_status='empty' if daily_desktop else 'disabled',
                                           index_version=version, scope=scope)
        cache_store.update_scan(scan, status='complete', finished_at=time.time())
        manual.save([{'id': 1, 'course': '示例小组讨论', 'title': '示例手动作业',
                      'deadline': (datetime.now()+timedelta(days=6)).strftime('%Y-%m-%d %H:%M'),
                      'note': '准备汇报提纲', 'done': False}])
        from base64 import b64encode
        from assignment_supplements import save as save_supplement
        save_supplement(item['item_key'], {'expected_revision': 'none', 'expected_identity_generation': 0,
                        'text': '示例补充要求', 'images': [{'data': b64encode(cell_image).decode('ascii')}]})

    if daily_desktop:
        def desktop_list(days, fetch, *args, **kwargs):
            if not fetch:
                return local_run_list(days, False, *args, **kwargs)
            scan = kwargs['scan_id']
            requested = kwargs.get('lids') or list(index)
            version = cache_store.version_hash(index)
            cache_store.begin_scan(scan, mode='deadline-only', expected_lids=index, requested_lids=requested,
                                   tests_requested=not kwargs.get('no_tests'), course_index_version=version, scope=scope)
            if not kwargs.get('lids'):
                run_history.emit('登录状态已过期，正在自动续登')
                time.sleep(6)
            existing = cache_store.load_items(scope)
            for lid in requested:
                rows = [row for row in existing if row.get('lid') == lid]
                if lid == '101' and not kwargs.get('lids') and not any(row['hwtid'] == '9201' for row in rows):
                    rows.append({'hwtid': '9201', 'title': '待补正文作业', 'deadline': deadline})
                cache_store.commit_course_scan(scan, lid=lid, course=index[lid], homeworks=rows, tests=[],
                                               homework_status='ok', tests_status='empty', index_version=version, scope=scope)
            cache_store.update_scan(scan, status='complete', finished_at=time.time(), course_done=len(requested))
            return local_run_list(days, False, include_expired=kwargs.get('include_expired', False))

        def desktop_content(hwtid='', item_keys=None, hwtids=None, force=False, limit=None):
            text = '单条正文刷新完成' if force else '隔离正文补齐完成'
            for key in item_keys or []:
                value = content_pipeline.ingest_html(f'<p>{text}</p>', 'https://course.buct.edu.cn/fixture')
                cache_store.save_content(key, value, scope=scope)
            return {'ok': True, 'requested': len(item_keys or []), 'failed': 0, 'updated': len(item_keys or [])}

        hub.run_list = desktop_list
        hub.run_content = desktop_content
        notify.load_config = lambda: {'channel': 'wecom', 'wecom_webhook': 'https://fixture.invalid/class',
                                      'personal': {'enabled': True, 'channel': 'wecom', 'wecom_webhook': 'https://fixture.invalid/personal'}}
        notify.dispatch = lambda text, channel, config, audience='class': audience == 'class'
        notify.log_push = lambda *args, **kwargs: None
        notify.recent_duplicate = lambda *args, **kwargs: None

    def preview_only(op, params):
        if management_desktop and op in ('check-login', 'login', 'refresh-courses'):
            return {'ok': True}
        if daily_desktop:
            if op in ('preview', 'publish'):
                return local_publish(int(params.get('days', 7)), op == 'preview', None,
                                     expected_preview_revision=params.get('expected_preview_revision'))
            if op in ('fetch', 'content'):
                return local_task(op, params)
        if op != 'preview':
            raise FixtureIsolationError('only local preview is enabled')
        return local_publish(int(params.get('days',7)), True, 'none')

    def submit_preview_only(op, params):
        if not (op == 'preview' or (daily_desktop and op in ('fetch', 'content', 'publish'))
                or (management_desktop and op in ('check-login', 'login', 'refresh-courses'))):
            raise FixtureIsolationError('platform/send task forbidden')
        return local_submit(op, params)

    server.run_task = preview_only
    server.submit_task = submit_preview_only

    if os.environ.get('HOMEWORK_RUN_HISTORY_FIXTURE') == '1':
        history_lids = [str(number) for number in range(1, 11)]
        for scan_id, done, failed, status in [
            ('fixture-full-scan', 10, 0, 'complete'),
            ('fixture-partial-scan', 6, 3, 'partial'),
            ('fixture-new-scan', 10, 0, 'complete'),
        ]:
            cache_store.begin_scan(scan_id, mode='fixture', expected_lids=history_lids,
                                   tests_requested=True, course_index_version='fixture')
            for number, lid in enumerate(history_lids[:done+failed]):
                cache_store.commit_course_scan(
                    scan_id, lid=lid, course='历史课程'+lid, homeworks=[], tests=[],
                    homework_status='empty' if number < done else 'error',
                    tests_status='empty', index_version='fixture')
            cache_store.update_scan(scan_id, status=status, finished_at=time.time())
        for task_id, scan_id, status in [
            ('fixture-old-full', 'fixture-full-scan', 'done'),
            ('fixture-old-partial', 'fixture-partial-scan', 'partial'),
        ]:
            cache_store.register_task(task_id, scope+'|fetch|'+task_id, 'fetch', {})
            cache_store.update_task(task_id, status, scan_id=scan_id)
        auth_error = '认证失败：列表扫描登录态失效'
        cache_store.update_scan('fixture-full-scan', status='auth_failed', error=auth_error)
        cache_store.update_task('fixture-old-full', 'done', result_summary={'platform_count': 137})
        for event in ('登录状态已过期，正在自动续登', '自动续登成功，正在重新检索课程', '执行完成'):
            run_history.emit(event, 'fixture-old-full')

        cache_store.begin_scan('fixture-auth-scan', mode='fixture', expected_lids=history_lids,
                               tests_requested=True, course_index_version='fixture')
        cache_store.update_scan('fixture-auth-scan', status='auth_failed', finished_at=time.time(),
                                error=auth_error)
        cache_store.register_task('fixture-auth-failed', scope+'|fetch|auth-failed', 'fetch', {})
        cache_store.update_task('fixture-auth-failed', 'error', scan_id='fixture-auth-scan')
        cache_store.register_task('fixture-history', scope+'|fetch|history', 'fetch', {})
        cache_store.update_task('fixture-history', 'error', result_summary={'error':'历史课程加载超时'})
        cache_store.register_task('fixture-live', scope+'|content|live', 'content', {})
        cache_store.update_task('fixture-live', 'running')

    if os.environ.get('HOMEWORK_RULE_REMINDER_FIXTURE') == '1':
        text = '绘制测量曲线\n保留计算过程\n提交图片\n说明误差来源'
        cache_store.save_content(item['item_key'], {
            'status': 'ready', 'source_version': 'rule-reminder-v1', 'text': text,
            'blocks': [{'id': 'long-body', 'type': 'paragraph', 'text': text}]}, scope=scope)

    if management_desktop:
        for run_number in range(21):
            run_id = f'desktop-earlier-run-{run_number}'
            cache_store.register_task(run_id, f'{scope}|preview|{run_id}', 'preview', {})
            cache_store.update_task(run_id, 'done', result_summary={'ok': True})

    publish_requests = 0

    class FixtureHandler(server.Handler):
        def _body(self):
            nonlocal publish_requests
            params = super()._body()
            if daily_desktop and self.path == '/api/tasks' and params.get('op') == 'publish':
                publish_requests += 1
                self.drop_publish_reply = publish_requests == 2
            return params

        def _send(self, code, body, *args, **kwargs):
            if getattr(self, 'drop_publish_reply', False) and code == 200 and body.get('task_id'):
                self.close_connection = True
                self.connection.shutdown(socket.SHUT_RDWR)
                return
            return super()._send(code, body, *args, **kwargs)

        def _do_GET(self):
            if urlparse(self.path).path == "/favicon.ico":
                return self._send(204, None, raw=b"")
            return super()._do_GET()

    httpd = ThreadingHTTPServer(("127.0.0.1", 0), FixtureHandler)
    server.PORT = httpd.server_port
    print(json.dumps({"port": httpd.server_port, "dir": str(tmp),
                      "item_key": item["item_key"]}), flush=True)
    httpd.serve_forever()


if __name__ == "__main__":
    main()
