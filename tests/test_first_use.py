import threading
import time
from unittest.mock import patch

from helpers import IsolatedCase
import cache_store
import local_settings
import server


class FirstUseTests(IsolatedCase):
    def setUp(self):
        super().setUp()
        self.write_config({'school_account': {'protected': 'account-a', 'needs_login': True}})
        self.calls = []
        self.account = self.enterContext(patch.object(local_settings, 'account_status', return_value={
            'password_saved': True, 'session_saved': True, 'needs_login': False,
        }))
        self.edge = self.enterContext(patch('first_use.edge_available', return_value=True))
        self.worker = self.enterContext(patch.object(server, 'run_task', side_effect=self.perform))

    def perform(self, op, params):
        self.calls.append(op)
        self.assertNotIn('password', params)
        if op == 'login':
            return {'ok': True, 'login_verified': True}
        if op == 'refresh-courses':
            return {'ok': True, 'courses': 2}
        coverage = {'scan': {'scan_id': self.task_id if op == 'preview' else params['_task_id'], 'status': 'complete'},
                    'tests_requested': True, 'expected_courses': 2, 'missing_courses': [], 'failed_courses': []}
        if op == 'fetch':
            self.task_id = params['_task_id']
            self.assertTrue(params['desktop_auto_content'])
            return {'ok': True, 'cache': coverage}
        if op == 'preview':
            return {'ok': True, 'sent': False, 'message': '班级近期无作业',
                    'message_personal': '个人近期无作业', 'count_personal': 0, 'coverage': coverage}
        self.fail(f'Unexpected operation {op}')

    def wait(self):
        import first_use
        for _ in range(250):
            state = first_use.status()
            if not state['active']:
                return state
            time.sleep(.02)
        self.fail('First use did not finish within five seconds')

    def test_reopen_reuses_one_task_and_empty_previews_qualify(self):
        import first_use
        login_started = threading.Event()
        release = threading.Event()

        def delayed(op, params):
            if op == 'login':
                login_started.set()
                release.wait(4)
            return self.perform(op, params)

        self.worker.side_effect = delayed
        task = server.start_first_use()['task_id']
        try:
            self.assertTrue(login_started.wait(2))
            self.assertEqual(first_use.status()['stage'], 'login')
            self.assertEqual(server.start_first_use()['task_id'], task)
            with self.assertRaises(ValueError):
                first_use.complete()
        finally:
            release.set()
        result = self.wait()
        self.assertEqual(self.calls, ['login', 'refresh-courses', 'fetch', 'preview'])
        self.assertEqual(result['stage'], 'ready')
        self.assertFalse(result['completed'])
        self.assertEqual(result['preview']['count_personal'], 0)
        self.assertIn('班级近期无作业', result['preview']['message'])
        self.assertIn('个人近期无作业', result['preview']['message_personal'])
        self.assertTrue(first_use.complete()['completed'])
        self.assertTrue(first_use.status()['completed'])

    def test_failed_or_cancelled_login_cannot_complete_and_missing_edge_does_no_work(self):
        import first_use
        self.edge.return_value = False
        with self.assertRaises(ValueError):
            server.start_first_use()
        self.worker.assert_not_called()
        self.edge.return_value = True
        self.worker.side_effect = lambda op, params: {'ok': False, 'error': '取消登录'}
        server.start_first_use()
        result = self.wait()
        self.assertEqual((result['stage'], result['error_code']), ('login', 'login_failed'))
        with self.assertRaises(ValueError):
            first_use.complete()

    def test_partial_scan_and_preview_failure_resume_from_their_failed_stage(self):
        import first_use
        attempts = {'fetch': 0, 'preview': 0}
        self.enterContext(patch('scrape.load_course_index', return_value={'102': '课程乙'}))

        def flaky(op, params):
            success = self.perform(op, params)
            if op in attempts:
                attempts[op] += 1
                if attempts[op] == 1:
                    if op == 'fetch':
                        success['cache']['missing_courses'] = ['102']
                    else:
                        return {'ok': False, 'error': '无法生成预览'}
            return success

        self.worker.side_effect = flaky
        server.start_first_use()
        partial = self.wait()
        self.assertEqual((partial['stage'], partial['error_code']), ('fetch', 'incomplete_scan'))
        self.assertEqual(partial['missing_courses'], ['课程乙'])
        server.start_first_use()
        preview_failed = self.wait()
        self.assertEqual((preview_failed['stage'], preview_failed['error_code']), ('preview', 'preview_failed'))
        server.start_first_use()
        self.assertEqual(self.wait()['stage'], 'ready')
        self.assertEqual(self.calls, ['login', 'refresh-courses', 'fetch', 'fetch', 'preview', 'preview'])
        self.write_config({'school_account': {'protected': 'account-b', 'needs_login': True}})
        self.assertIsNone(first_use.status().get('preview'))
        self.assertFalse(first_use.status()['completed'])
        with self.assertRaises(ValueError):
            first_use.complete()

    def test_previous_complete_scan_cannot_satisfy_the_current_fetch(self):
        def return_stale_scan(op, params):
            result = self.perform(op, params)
            if op == 'fetch':
                result['cache']['scan']['scan_id'] = 'previous-scan'
            return result

        self.worker.side_effect = return_stale_scan
        server.start_first_use()
        result = self.wait()
        self.assertEqual((result['stage'], result['error_code']), ('fetch', 'incomplete_scan'))
        self.assertIsNone(result['preview'])
        self.assertEqual(self.calls, ['login', 'refresh-courses', 'fetch'])

    def test_course_refresh_failure_preserves_the_verified_login(self):
        def disconnected(op, params):
            if op == 'refresh-courses':
                return {'ok': False, 'error': '无法连接学校平台'}
            return self.perform(op, params)

        self.worker.side_effect = disconnected
        server.start_first_use()
        result = self.wait()
        self.assertEqual((result['stage'], result['error_code']), ('courses', 'courses_failed'))
        self.assertIsNone(result['preview'])
        self.worker.side_effect = self.perform
        server.start_first_use()
        self.assertEqual(self.wait()['stage'], 'ready')
        self.assertEqual(self.calls, ['login', 'refresh-courses', 'fetch', 'preview'])
