"""Daily operations and scheduled entry points, with all delivery disabled."""
import io
import json
import sys
import time
from contextlib import ExitStack, redirect_stdout, redirect_stderr
from datetime import datetime, timedelta
from types import SimpleNamespace
from urllib.parse import quote
from unittest.mock import patch

from helpers import IsolatedCase
import cache_store
import fetch_log
import hub
import manual
import notify
import scrape
import task_run
import weekly
import server

def manual_call(payload):
    return server.manual_action(payload['action'],payload)


class DailyWorkflows(IsolatedCase):
    def setUp(self):
        super().setUp()
        self.use_explicit_account('daily-fixture')
        self.stack = ExitStack()
        self.addCleanup(self.stack.close)
        self.index = {'1': '必修课程', '2': '选修课程', '3': '拉黑课程'}
        paths = {'COURSES_FILE': 'courses.json', 'BLACKLIST_FILE': 'course_blacklist.json',
                 'TEST_BLACKLIST_FILE': 'test_blacklist.json', 'ELECTIVES_FILE': 'electives.json',
                 'META_BACKUP_FILE': 'meta.json', 'SCAN_SNAPSHOT_FILE': 'scan.json'}
        for name, filename in paths.items():
            self.stack.enter_context(patch.object(scrape, name, self.root / filename))
        scrape.COURSES_FILE.write_text(json.dumps({'courses': self.index, 'meta': {}}), encoding='utf-8')
        for name in ('BLACKLIST_FILE', 'TEST_BLACKLIST_FILE', 'ELECTIVES_FILE'):
            getattr(scrape, name).write_text('{"courses":{}}', encoding='utf-8')
        for module in (weekly, hub, task_run):
            self.stack.enter_context(patch.object(module, 'ROOT', self.root))
        for module in (manual, hub):
            self.stack.enter_context(patch.object(module, 'MANUAL_FILE', self.root / 'manual.json'))
        self.stack.enter_context(patch.object(task_run, 'TASK_LOG', self.root / 'task.jsonl'))
        self.stack.enter_context(patch.object(task_run, 'CONSOLE_LOG', self.root / 'console.log'))
        self.stack.enter_context(patch.object(task_run, 'last_fetch_record', return_value={}))
        self.notices = self.stack.enter_context(patch.object(task_run.task_notice, 'launch', return_value=True))
        self.stack.enter_context(patch.object(notify, 'load_config', return_value={}))
        self.stack.enter_context(patch.object(fetch_log, 'log_fetch'))
        self.send = self.stack.enter_context(patch.object(weekly, 'send_one', side_effect=AssertionError('delivery forbidden')))
        self.alert = self.stack.enter_context(patch.object(weekly, 'send_alert', side_effect=AssertionError('alert forbidden')))
        self.original_fetch = weekly.fetch
        self.fetch = self.stack.enter_context(patch.object(weekly, 'fetch', side_effect=AssertionError('platform forbidden')))
        self.stack.enter_context(patch.object(scrape, 'sync_playwright', side_effect=AssertionError('browser forbidden')))
        self.seed()

    def seed(self, scan_id='daily'):
        version = cache_store.version_hash(self.index)
        cache_store.begin_scan(scan_id, mode='test', expected_lids=self.index,
                               tests_requested=True, course_index_version=version)
        for lid in self.index:
            deadline = (datetime.now() + timedelta(days=int(lid)+1)).strftime('%Y-%m-%d %H:%M')
            cache_store.commit_course_scan(scan_id, lid=lid, course=self.index[lid],
                homeworks=[{'hwtid':lid, 'title':'任务'+lid, 'deadline':deadline,
                            'submitted':True}], tests=[], homework_status='ok',
                tests_status='ok', index_version=version)
        cache_store.update_scan(scan_id, status='complete', finished_at=time.time())
        self.seed_contents()

    def seed_contents(self):
        for item in cache_store.load_items():
            cache_store.save_content(item['item_key'], {
                'status':'ready', 'source_version':'fixture-v1', 'source_hash':'fixture',
                'blocks':[{'id':'p1','type':'paragraph','text':'习题：1-2。'}],
                'text':'习题：1-2。', 'asset_ids':[], 'assets':[]})

    def run_weekly(self, *args):
        with patch.object(sys, 'argv', ['weekly.py', *args]), redirect_stdout(io.StringIO()), redirect_stderr(io.StringIO()):
            return weekly.main()

    def set_reminder(self, item, excluded, *, origin='http://127.0.0.1:8277'):
        handler = object.__new__(server.Handler)
        handler.path = '/api/assignments/' + quote(item['item_key'], safe='') + '/reminder'
        handler.headers = {'Host': '127.0.0.1:8277', 'Origin': origin, 'Content-Type': 'application/json'}
        handler._body = lambda: {'excluded': excluded, 'expected_identity_generation': item.get('identity_generation')}
        handler._send = lambda status, data: (status, data)
        return handler._do_POST()[0]

    def test_skip_one_assignment_in_both_preview_and_scheduled_reminders(self):
        skipped, *others = hub.run_list(7, False)['rows']
        self.assertEqual(self.set_reminder(skipped, True), 200)
        rows = hub.run_list(7, False)['rows']
        self.assertEqual(len(rows), 3)
        self.assertTrue(rows[0]['reminder_excluded'])
        self.assertFalse(rows[1]['reminder_excluded'])
        preview = hub.run_publish(7, True, 'none')
        self.assertEqual((preview['count'], preview['count_personal']), (2, 2))
        for field in ('message', 'message_personal'):
            self.assertNotIn(skipped['title'], preview[field])
            self.assertIn(others[0]['title'], preview[field])

        cache_store.save_content(skipped['item_key'], {
            'status': 'ready', 'source_version': 'changed', 'text': '补交入口已更新',
            'blocks': [{'id': 'p', 'type': 'paragraph', 'text': '补交入口已更新'}]})
        self.assertEqual(self.run_weekly('--no-send', '--days', '7'), 0)
        for filename in ('last_message.txt', 'last_message_personal.txt'):
            message = (self.root / filename).read_text(encoding='utf-8')
            self.assertNotIn(skipped['title'], message)
            self.assertIn(others[0]['title'], message)
        self.send.assert_not_called()

        raw = {'hwtid': skipped['hwtid'], 'lid': skipped['lid'], 'title': skipped['title']}
        self.assertEqual(weekly.split_items([raw], set()), ([], []))
        self.assertEqual(self.set_reminder(skipped, False), 200)
        self.assertIn(skipped['title'], hub.run_publish(7, True, 'none')['message'])

    def test_skip_setting_rejects_stale_identity_and_external_origin(self):
        cache_store.bind_identity('first')
        item = hub.run_list(7, False)['rows'][0]
        self.assertEqual(self.set_reminder(item, True, origin='https://example.invalid'), 403)
        self.assertEqual(self.set_reminder(item, 'true'), 400)
        self.assertEqual(self.set_reminder(item, True), 200)
        cache_store.bind_identity('second', allow_change=True)
        self.assertFalse(cache_store.get_item(item['item_key'])['reminder_excluded'])
        self.assertEqual(self.set_reminder(item, True), 409)

    def test_relogin_keeps_skipped_assignment_out_of_both_scheduled_messages(self):
        cache_store.bind_identity('original-account')
        skipped = hub.run_list(7, False)['rows'][0]
        self.assertEqual(self.set_reminder(skipped, True), 200)
        cache_store.invalidate_scope_scans('列表扫描登录态失效', status='auth_failed')
        self.assertFalse(weekly.load_fresh_publish_cache()[1]['publishable'])
        cache_store.bind_identity('original-account')
        self.seed('after-login')
        self.assertEqual(self.set_reminder(skipped, False), 409)
        self.send.side_effect = None
        self.send.return_value = (0, '', '')
        self.assertEqual(self.run_weekly('--days', '7'), 0)
        self.assertEqual(self.send.call_count, 2)
        for call in self.send.call_args_list:
            self.assertNotIn(skipped['title'], call.args[0])
            self.assertIn('任务2', call.args[0])
        self.assertTrue(cache_store.get_item(skipped['item_key'])['reminder_excluded'])
        cache_store.bind_identity('other-account', allow_change=True)
        self.assertFalse(cache_store.get_item(skipped['item_key'])['reminder_excluded'])

    def test_filters_lists_and_audience_preview_use_same_rules(self):
        self.assertEqual(hub.run_list(1, False)['rows'], [])
        self.assertEqual(len(hub.run_list(7, False)['rows']), 3)
        hub.run_blacklist_apply(['3'])
        hub.run_blacklist_elective(['2'])
        rows = hub.run_list(7, False)['rows']
        self.assertEqual({r['lid'] for r in rows}, {'1','2'})
        self.assertTrue(next(r for r in rows if r['lid']=='2')['elective'])
        manual.cmd_add(SimpleNamespace(course='手动课程', title='手动任务',
            deadline=(datetime.now()+timedelta(days=2)).strftime('%Y-%m-%d %H:%M'), note='通知'))
        preview = hub.run_publish(7, True, 'none')
        self.assertFalse(preview['sent'])
        self.assertIn('任务1', preview['message'])
        self.assertNotIn('任务2', preview['message'])
        self.assertNotIn('任务3', preview['message_personal'])
        self.assertIn('任务2', preview['message_personal'])
        self.assertIn('手动任务', preview['message'])
        manual.cmd_done(SimpleNamespace(id=1))
        self.assertNotIn('手动任务', hub.run_publish(7, True, 'none')['message'])
        hub.run_blacklist_remove(['3'])
        self.assertEqual(len(hub.run_list(7, False)['rows']), 3)
        self.fetch.assert_not_called(); self.send.assert_not_called(); self.alert.assert_not_called()

    def test_weekly_no_send_generates_both_audiences_without_delivery(self):
        hub.run_blacklist_elective(['2'])
        self.assertEqual(self.run_weekly('--no-send'), 0)
        self.assertNotIn('任务2', (self.root/'last_message.txt').read_text(encoding='utf-8'))
        self.assertIn('任务2', (self.root/'last_message_personal.txt').read_text(encoding='utf-8'))
        self.fetch.assert_not_called(); self.send.assert_not_called(); self.alert.assert_not_called()

    def test_no_send_login_failure_cannot_send_alerts(self):
        with patch.object(weekly, 'load_fresh_publish_cache', return_value=(None, {})), \
             patch.object(weekly, 'ensure_login', return_value=False):
            self.assertEqual(self.run_weekly('--no-send'), 1)
        self.alert.assert_not_called(); self.send.assert_not_called()

    def test_weekly_refreshes_stale_bodies_even_with_fresh_list(self):
        with cache_store.connection(write=True) as con:
            con.execute('UPDATE assignment_contents SET source_checked_at=1')
        self.write_config({'content':{'batch_limit':1}})
        def refresh(extra):
            self.assertIn('--content-after-scan',extra)
            self.assertEqual(extra[extra.index('--content-window-days')+1],'20')
            self.assertEqual(extra[extra.index('--content-limit')+1],'0')
            self.seed_contents()
            return {'ok':True,'homeworks':[{'course':'必修课程','title':'任务1',
                'deadline':(datetime.now()+timedelta(days=2)).strftime('%Y-%m-%d %H:%M')}]}
        self.fetch.side_effect=refresh
        with patch.object(weekly,'ensure_login',return_value=True):
            self.assertEqual(self.run_weekly('--no-send','--days','20'),0)
        self.fetch.assert_called_once()
        for name in ('last_message.txt','last_message_personal.txt'):
            self.assertIn('习题：1-2。',(self.root/name).read_text(encoding='utf-8'))
        self.send.assert_not_called(); self.alert.assert_not_called()

    def test_weekly_cold_scan_requests_body_fill_without_sending(self):
        self.fetch.side_effect=None
        self.fetch.return_value={'ok':True,'homeworks':[]}
        with patch.object(weekly,'load_fresh_publish_cache',return_value=(None,{})), \
             patch.object(weekly,'ensure_login',return_value=True):
            self.assertEqual(self.run_weekly('--no-send'),0)
        self.assertIn('--content-after-scan',self.fetch.call_args.args[0])
        self.fetch.assert_called_once(); self.send.assert_not_called(); self.alert.assert_not_called()

    def test_weekly_recovers_after_scan_reports_expired_session(self):
        replies = [
            SimpleNamespace(returncode=0, stdout='LOGGED_IN', stderr=''),
            SimpleNamespace(returncode=1, stdout='{"ok":false,"error_code":"auth_required"}', stderr=''),
            SimpleNamespace(returncode=0, stdout='', stderr=''),
            SimpleNamespace(returncode=0, stdout='{"ok":true,"homeworks":[]}', stderr=''),
        ]
        with patch.object(weekly, 'load_fresh_publish_cache', return_value=(None, {})), \
                patch.object(weekly, 'fetch', self.original_fetch), \
                patch.object(weekly.subprocess, 'run', side_effect=replies) as run:
            self.assertEqual(self.run_weekly('--no-send'), 0)
        check, first_scan, renewal, retry = [call.args[0] for call in run.call_args_list]
        self.assertIn('--check', check)
        self.assertEqual(first_scan, retry)
        self.assertIn('--headless', renewal)
        self.assertIn('--no-wait', renewal)
        self.assertIn('--reuse-after', renewal)
        self.send.assert_not_called()
        self.alert.assert_not_called()

    def test_weekly_stops_when_renewed_session_is_still_expired(self):
        self.fetch.side_effect = weekly.AuthenticationRequired('expired')
        with patch.object(weekly, 'load_fresh_publish_cache', return_value=(None, {})), \
                patch.object(weekly, 'ensure_login', return_value=True) as login:
            self.assertEqual(self.run_weekly('--no-send'), 1)
        self.assertEqual(self.fetch.call_count, 2)
        self.assertEqual(login.call_count, 2)
        self.assertFalse(login.call_args.kwargs['check'])
        self.send.assert_not_called()
        self.alert.assert_not_called()

    def test_manual_fetch_renews_expired_login_once_then_retries(self):
        self.fetch.side_effect=[weekly.AuthenticationRequired('expired'),{'ok':True,'homeworks':[]}]
        with patch.object(weekly,'ensure_login',return_value=True) as login, \
             patch.object(hub.run_history, 'emit') as activity:
            result=hub.run_list(7,True)
        self.assertTrue(result['ok']);self.assertEqual(self.fetch.call_count,2)
        login.assert_called_once()
        self.assertEqual([call.args[0] for call in activity.call_args_list],
            ['登录状态已过期，正在自动续登', '自动续登成功，正在重新检索课程'])

    def test_manual_fetch_does_not_loop_on_login_failure(self):
        self.fetch.side_effect=weekly.AuthenticationRequired('expired')
        with patch.object(weekly,'ensure_login',return_value=False) as login:
            result=hub.run_list(7,True)
        self.assertFalse(result['ok']);self.assertEqual(result['error_code'],'auth_required')
        self.assertEqual(self.fetch.call_count,1);login.assert_called_once()
        self.assertEqual(cache_store.latest_state()['scan']['status'],'auth_failed')

    def test_manual_fetch_stops_if_retry_is_still_unauthenticated(self):
        self.fetch.side_effect=weekly.AuthenticationRequired('expired')
        with patch.object(weekly,'ensure_login',return_value=True) as login:
            result=hub.run_list(7,True)
        self.assertFalse(result['ok']);self.assertEqual(self.fetch.call_count,2)
        login.assert_called_once()

    def test_non_auth_fetch_errors_do_not_launch_login(self):
        self.fetch.side_effect=RuntimeError('network failed')
        with patch.object(weekly,'ensure_login',side_effect=AssertionError('not auth')):
            result=hub.run_list(7,True)
        self.assertFalse(result['ok']);self.assertIsNone(result['error_code'])

    def test_fetch_reports_a_typed_login_failure(self):
        from types import SimpleNamespace
        with patch.object(weekly.subprocess,'run',return_value=SimpleNamespace(
                returncode=1,stdout='{"ok":false}',stderr='ERROR: 未登录或会话已过期，请运行: python login.py')):
            with self.assertRaises(weekly.AuthenticationRequired):
                self.original_fetch()

    def test_login_recovery_is_headless_and_time_bounded(self):
        from types import SimpleNamespace
        with patch.object(weekly.subprocess,'run',side_effect=[
                SimpleNamespace(returncode=1,stdout='NEED_LOGIN'),
                SimpleNamespace(returncode=0,stdout='fixture success')]) as run:
            self.assertTrue(weekly.ensure_login())
        cmd=run.call_args_list[1].args[0]
        self.assertIn('--headless',cmd);self.assertIn('--no-wait',cmd)
        self.assertTrue(all(c.kwargs['timeout']<=120 for c in run.call_args_list))

    def test_login_timeout_returns_failure_without_retries(self):
        with patch.object(weekly.subprocess,'run',side_effect=weekly.subprocess.TimeoutExpired('login',90)) as run:
            self.assertFalse(weekly.ensure_login())
        self.assertEqual(run.call_count,1)

    def test_publish_failure_exposes_separate_audience_errors_in_history(self):
        import run_history
        cfg = {'channel': 'wecom', 'wecom_webhook': 'https://unit.invalid/class',
               'personal': {'enabled': True, 'channel': 'wecom', 'wecom_webhook': 'https://unit.invalid/personal'}}
        def fail(message, channel, config, audience='class'):
            config.setdefault('_delivery_errors', []).append('模拟代理连接失败 ' + audience)
            return False
        with patch.object(notify, 'load_config', return_value=cfg), \
             patch.object(notify, 'dispatch', side_effect=fail), \
             patch.object(notify, 'log_push'), patch.object(notify, 'recent_duplicate', return_value=None):
            result = hub.run_publish(7, False, None)
        self.assertFalse(result['ok'])
        self.assertIn('模拟代理连接失败 class', result['error'])
        self.assertIn('模拟代理连接失败 personal', result['error'])
        self.assertIn('personal', result['personal']['error'])
        cache_store.register_task('publish-error', 'fixture-publish-error', 'publish', {})
        with patch.object(server, 'run_task', return_value=result), patch.dict(server.TASKS, {'publish-error': {}}, clear=True):
            server._task_worker('publish-error', 'publish', {})
        summary = json.loads(cache_store.task_record('publish-error')['result_summary'])
        self.assertIn('模拟代理连接失败', summary['error'])
        self.assertTrue(any('模拟代理连接失败' in event['message'] for event in run_history.events('publish-error')))

    def test_desktop_publish_rechecks_the_confirmed_content_and_targets_before_delivery(self):
        cfg = {'channel': 'wecom', 'wecom_webhook': 'https://unit.invalid/class',
               'personal': {'enabled': True, 'channel': 'wecom', 'wecom_webhook': 'https://unit.invalid/personal'}}
        with patch.object(notify, 'load_config', return_value=cfg), \
             patch.object(notify, 'dispatch', return_value=True) as deliver, \
             patch.object(notify, 'log_push'), patch.object(notify, 'recent_duplicate', return_value=None):
            preview = server.run_task('preview', {'days': 7})
            revision = preview['publish_revision']
            self.assertRegex(revision, r'^[0-9a-f]{64}$')
            self.assertEqual(preview['audiences'], {'class_channel': 'wecom', 'personal_channel': 'wecom'})
            cfg['personal']['wecom_webhook'] = 'https://unit.invalid/changed'
            changed = server.run_task('publish', {'days': 7, 'expected_preview_revision': revision})
            self.assertFalse(changed['ok'])
            self.assertIn('重新预览', changed['error'])
            deliver.assert_not_called()

            cfg['personal']['wecom_webhook'] = 'https://unit.invalid/personal'
            manual_call({'action': 'add', 'course': '通知', 'title': '临时任务',
                         'deadline': (datetime.now() + timedelta(days=1)).strftime('%Y-%m-%d %H:%M')})
            changed = server.run_task('publish', {'days': 7, 'expected_preview_revision': revision})
            self.assertFalse(changed['ok'])
            deliver.assert_not_called()

            fresh = server.run_task('preview', {'days': 7})
            deliver.side_effect = [True, False]
            mixed = server.run_task('publish', {'days': 7, 'expected_preview_revision': fresh['publish_revision']})
            self.assertEqual(mixed['class_delivery']['status'], 'sent')
            self.assertEqual(mixed['personal_delivery']['status'], 'failed')
            self.assertEqual(server._task_status(mixed), 'partial')

    def test_desktop_publish_distinguishes_dedupe_from_local_no_send(self):
        cfg = {'channel': 'none'}
        with patch.object(notify, 'load_config', return_value=cfg), \
             patch.object(notify, 'dispatch', return_value=True), patch.object(notify, 'log_push'), \
             patch.object(notify, 'recent_duplicate', return_value=None) as duplicate:
            local = hub.run_publish(7, False, None)
            self.assertEqual(local['class_delivery']['status'], 'skipped')
            self.assertEqual(local['personal_delivery']['status'], 'skipped')
            cfg['channel'] = 'wecom'
            duplicate.return_value = {'time': 'fixture'}
            again = hub.run_publish(7, False, None)
            self.assertEqual(again['class_delivery']['status'], 'deduped')

    def test_desktop_scan_batches_missing_bodies_inside_the_backend_task(self):
        future = (datetime.now() + timedelta(days=1)).strftime('%Y-%m-%d %H:%M')
        rows = [{'source': '平台', 'kind': 'homework', 'item_key': f'body-{i}', 'deadline': future}
                for i in range(13)]
        rows += [{'source': '手动', 'item_key': 'manual:1', 'deadline': future},
                 {'source': '平台', 'kind': 'test', 'item_key': 'quiz', 'deadline': future},
                 {'source': '平台', 'kind': 'homework', 'item_key': 'cached', 'deadline': future, 'content_ready': True}]
        result = {'ok': True, 'rows': rows, 'warnings': {}, 'cache': {'publishable': True}}
        def list_result(*args, **kwargs):
            print(json.dumps(result, ensure_ascii=False))
        with patch.object(hub, 'run_list', side_effect=list_result), \
             patch.object(hub, 'run_content', return_value={'ok': True, 'updated': 1, 'failed': 0}) as body:
            finished = server.run_task('fetch', {'days': 7, 'desktop_auto_content': True})
            self.assertEqual([call.kwargs['item_keys'] for call in body.call_args_list],
                             [[f'body-{i}' for i in range(12)], ['body-12']])
            self.assertEqual(finished['content_followup']['requested'], 13)
            result['warnings'] = {'failed_courses': ['某课程']}
            body.reset_mock()
            server.run_task('fetch', {'days': 7, 'desktop_auto_content': True})
            body.assert_not_called()

    def test_known_expired_session_skips_redundant_check(self):
        from types import SimpleNamespace
        with patch.object(weekly.subprocess,'run',return_value=SimpleNamespace(returncode=0)) as run:
            self.assertTrue(weekly.ensure_login(check=False))
        self.assertEqual(run.call_count,1)
        self.assertIn('--auto',run.call_args.args[0]);self.assertNotIn('--check',run.call_args.args[0])

    def test_auth_retry_uses_a_new_scan_id_and_updates_task_progress_link(self):
        cache_store.register_task('ui-task','signature','fetch',{})
        self.fetch.side_effect=[weekly.AuthenticationRequired('expired'),{'ok':True,'homeworks':[]}]
        with patch.object(weekly,'ensure_login',return_value=True):
            self.assertTrue(hub.run_list(7,True,scan_id='ui-task')['ok'])
        first=self.fetch.call_args_list[0].args[0]
        second=self.fetch.call_args_list[1].args[0]
        first_id=first[first.index('--scan-id')+1]
        retry_id=second[second.index('--scan-id')+1]
        self.assertEqual(first_id,'ui-task');self.assertNotEqual(first_id,retry_id)
        self.assertEqual(cache_store.task_record('ui-task')['scan_id'],retry_id)
        cache_store.begin_scan(retry_id,mode='test',expected_lids=self.index,
            tests_requested=True,course_index_version=cache_store.version_hash(self.index))
        progress=server.task_progress({'scan_id':'ui-task','status':'running',
            'params':{'_task_id':'ui-task'}})
        self.assertEqual(progress['scan_id'],retry_id)

    def test_new_fetch_requires_coverage_before_sending(self):
        # A usable body is not evidence that every course scan completed.
        with patch.object(weekly, 'load_fresh_publish_cache', return_value=(None, {'publishable':False,'publish_block_reasons':['课程范围不完整']})), \
             patch.object(weekly, 'ensure_login', return_value=True):
            self.fetch.side_effect = None
            self.fetch.return_value = {'homeworks':[{'title':'部分结果', 'course':'必修课程',
                'deadline':(datetime.now()+timedelta(days=2)).strftime('%Y-%m-%d %H:%M')}]}
            self.alert.side_effect = None
            self.assertNotEqual(self.run_weekly(), 0)
        self.send.assert_not_called()

    def test_task_dry_run_executes_weekly_preview_without_notification(self):
        def invoke(cmd, **kwargs):
            self.assertIn('--no-send', cmd)
            self.assertEqual(kwargs['env']['BUCT_NOTIFY_CHANNEL'], 'none')
            return SimpleNamespace(returncode=self.run_weekly(*cmd[2:]), stdout='', stderr='')
        with patch.dict('os.environ', {}, clear=False), \
             patch.object(task_run.subprocess, 'run', side_effect=invoke), \
             patch.object(task_run, '_alert', side_effect=AssertionError('task alert forbidden')), \
             patch.object(sys, 'argv', ['task_run.py','--dry-run']), redirect_stdout(io.StringIO()):
            self.assertEqual(task_run.main(), 0)
        self.assertTrue((self.root/'last_message.txt').exists())
        self.send.assert_not_called();self.alert.assert_not_called()

    def test_failed_task_dry_run_cannot_alert(self):
        with patch.dict('os.environ', {}, clear=False), \
             patch.object(task_run.subprocess, 'run', return_value=SimpleNamespace(returncode=1,stdout='',stderr='fixture failure')), \
             patch.object(task_run, '_alert', side_effect=AssertionError('task alert forbidden')) as alert, \
             patch.object(sys, 'argv', ['task_run.py','--dry-run']), redirect_stdout(io.StringIO()):
            self.assertEqual(task_run.main(), 1)
        alert.assert_not_called()

    def test_scheduled_failure_receipt_keeps_reason_before_log_tail(self):
        error = 'ERROR: 企业微信请求失败。网络超时 token=fixture-private\n' + '通知输出' * 100
        with patch.dict('os.environ', {}, clear=False), \
             patch.object(task_run.notify, 'load_config', return_value={'task_local_notice': False}), \
             patch.object(task_run.notify, 'resolve_webhook', return_value=('https://unit.invalid', 'fixture')), \
             patch.object(task_run, 'push_status_today', return_value={'class':False,'personal':False,'personal_enabled':False}), \
             patch.object(task_run.subprocess, 'run', return_value=SimpleNamespace(returncode=1,stdout='',stderr=error)), \
             patch.object(task_run, '_alert'), patch.object(task_run, 'log_task') as receipt, \
             patch.object(sys, 'argv', ['task_run.py']), redirect_stdout(io.StringIO()):
            self.assertEqual(task_run.main(), 1)
        reason = receipt.call_args.kwargs.get('failure_reason', '')
        self.assertIn('企业微信请求失败', reason)
        self.assertNotIn('fixture-private', reason)

    def test_manual_edit_delete_and_invalid_date_preserve_saved_data(self):
        deadline=(datetime.now()+timedelta(days=2)).strftime('%Y-%m-%d %H:%M')
        self.assertTrue(manual_call({'action':'add','course':'手动课程',
            'title':'原任务','deadline':deadline})['ok'])
        self.assertTrue(manual_call({'action':'edit','id':1,'title':'新任务'})['ok'])
        self.assertEqual(manual.load()[0]['title'], '新任务')
        self.assertFalse(manual_call({'action':'edit','id':1,'deadline':'invalid'})['ok'])
        self.assertEqual(manual.load()[0]['deadline'], deadline)
        self.assertTrue(manual_call({'action':'rm','id':1})['ok'])
        self.assertEqual(manual.load(), [])

    def test_expired_entries_only_show_with_explicit_local_filter(self):
        past=(datetime.now()-timedelta(days=1)).strftime('%Y-%m-%d %H:%M')
        data=[{'title':'过去任务','course':'课程','deadline':past}]
        self.assertEqual(hub.build_rows(data,[],7), [])
        self.assertEqual(len(hub.build_rows(data,[],7,include_expired=True)), 1)
        self.assertEqual(weekly.merge_and_filter({'homeworks':data},[],7), [])

    def test_test_blacklist_hides_tests_without_hiding_homework(self):
        version=cache_store.version_hash(self.index)
        dl=(datetime.now()+timedelta(days=2)).strftime('%Y-%m-%d %H:%M')
        cache_store.begin_scan('test-added',mode='test',expected_lids=self.index,
            tests_requested=True,course_index_version=version)
        cache_store.commit_course_scan('test-added',lid='1',course='必修课程',
            homeworks=[{'hwtid':'1','title':'任务1','deadline':dl}],
            tests=[{'test_id':'t1','title':'测试1','deadline':dl}],
            homework_status='ok',tests_status='ok',index_version=version)
        cache_store.update_scan('test-added',status='complete',finished_at=time.time())
        self.assertEqual(len(hub.run_list(7,False)['rows']),4)
        hub.run_test_blacklist_apply(['1'])
        self.assertEqual(len(hub.run_list(7,False)['rows']),3)
        preview=hub.run_publish(7,True,'none')
        self.assertIn('任务1',preview['message']);self.assertNotIn('测试1',preview['message'])
        hub.run_test_blacklist_remove(['1'])
        self.assertEqual(len(hub.run_list(7,False)['rows']),4)

    def test_no_send_fetch_exception_cannot_alert(self):
        with patch.object(weekly,'load_fresh_publish_cache',return_value=(None,{})), \
             patch.object(weekly,'ensure_login',return_value=True):
            self.fetch.side_effect=RuntimeError('fixture fetch failed')
            self.assertEqual(self.run_weekly('--no-send'),1)
        self.alert.assert_not_called();self.send.assert_not_called()

    def test_fresh_cache_sends_both_audiences_via_stub_only(self):
        self.send.side_effect=None;self.send.return_value=(0,'','')
        hub.run_blacklist_elective(['2'])
        self.assertEqual(self.run_weekly(),0)
        self.assertEqual([c.args[1] for c in self.send.call_args_list],['class','personal'])
        self.assertNotIn('任务2',self.send.call_args_list[0].args[0])
        self.assertIn('任务2',self.send.call_args_list[1].args[0])
        self.alert.assert_not_called();self.fetch.assert_not_called()

    def test_final_freshness_check_blocks_send_if_cache_expires(self):
        good=weekly.load_fresh_publish_cache()
        with patch.object(weekly,'load_fresh_publish_cache',side_effect=[good,good,
             (None,{'publish_block_reasons':['缓存已过期']})]):
            self.assertEqual(self.run_weekly(),2)
        self.send.assert_not_called()

    def test_task_notices_wrap_actual_execution_and_skip_dry_run(self):
        for dry_run, code in ((False,0),(False,1),(True,0)):
            self.notices.reset_mock()
            args=['task_run.py','--force']+(['--dry-run'] if dry_run else [])
            with patch.object(notify,'resolve_webhook',return_value=('https://unit.invalid/group','fixture')), patch.object(task_run.subprocess,'run',return_value=SimpleNamespace(returncode=code,stdout='',stderr='')), patch.object(task_run,'_alert'), patch.object(sys,'argv',args), redirect_stdout(io.StringIO()):
                self.assertEqual(task_run.main(),code)
            kinds=[call.args[0] for call in self.notices.call_args_list]
            self.assertEqual(kinds,[] if dry_run else ['start','success' if code==0 else 'failure'])

    def test_task_launch_failure_notifies_and_returns_failure(self):
        with patch.object(notify,'resolve_webhook',return_value=('https://unit.invalid/group','fixture')), patch.object(task_run.subprocess,'run',side_effect=OSError('fixture')), patch.object(task_run,'_alert'), patch.object(sys,'argv',['task_run.py','--force']), redirect_stdout(io.StringIO()):
            self.assertEqual(task_run.main(),1)
        self.assertEqual([call.args[0] for call in self.notices.call_args_list],['start','failure'])

    def test_scheduled_already_pushed_skips_weekly(self):
        with patch.object(task_run,'push_status_today',return_value={'class':True,'personal':True,'personal_enabled':True}), \
             patch.object(task_run.subprocess,'run',side_effect=AssertionError('must skip')) as run, \
             patch.object(sys,'argv',['task_run.py']),redirect_stdout(io.StringIO()):
            self.assertEqual(task_run.main(),0)
        run.assert_not_called()

    def test_no_send_freshness_probe_does_not_alert(self):
        import alert
        with patch.object(weekly,'check_freshness',return_value=2), \
             patch.object(alert,'send',side_effect=AssertionError('alert forbidden')) as send:
            self.assertEqual(self.run_weekly('--no-send','--check-freshness','--alert-if-stale'),2)
        send.assert_not_called()

    def test_scheduled_partial_delivery_only_retries_missing_audience(self):
        with patch.dict('os.environ', {}, clear=False), \
             patch.object(task_run,'push_status_today',return_value={'class':True,'personal':False,'personal_enabled':True}), \
             patch.object(notify,'resolve_webhook',return_value=('https://example.invalid/fixture','fixture')), \
             patch.object(task_run.subprocess,'run',return_value=SimpleNamespace(returncode=0,stdout='',stderr='')) as run, \
             patch.object(sys,'argv',['task_run.py']),redirect_stdout(io.StringIO()):
            self.assertEqual(task_run.main(),0)
        cmd=run.call_args.args[0]
        self.assertIn('--skip-class',cmd);self.assertNotIn('--skip-personal',cmd)
