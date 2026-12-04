"""Keep login, stored-state checks and scraping on the same page evidence."""
from contextlib import contextmanager, redirect_stderr, redirect_stdout
import io
import json
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch

from playwright.sync_api import Error as PlaywrightError, TimeoutError as PlaywrightTimeout

from helpers import FakePage, IsolatedCase

import login
import scrape


PERSONAL = 'https://course.buct.edu.cn/meol/personal.do'
REMINDER = 'https://course.buct.edu.cn/meol/welcomepage/student/interaction_reminder_v8.jsp'
STATISTICS = '在线总时长 12 小时 登录时间 今天'


def auth_page(text='', url=PERSONAL, selectors=None):
    page = FakePage(text=text, url=url, selector_values=selectors)
    page.frames = [page]
    page.main_frame = page
    page.context = SimpleNamespace(cookies=Mock(return_value=[{'name': 'CASTGC'}]))
    page.wait_for_timeout = Mock()
    page.screenshot = Mock()
    return page


class LoginPageEvidenceTests(unittest.TestCase):
    def test_confirmed_school_login_form_ends_wait_immediately(self):
        page = auth_page('企业微信扫码 用户名密码 忘记/修改密码', 'https://sidportal.buct.edu.cn/login')
        with patch.object(scrape.time, 'monotonic', side_effect=[100., 100.2, 112.1]), \
                patch.object(scrape.time, 'sleep') as sleep:
            self.assertFalse(scrape.wait_authenticated(page, page.context, timeout=12))
        sleep.assert_not_called()

    def test_intermediate_sso_entry_still_waits_for_authenticated_page(self):
        page = auth_page(url=login.LOGIN_URL)

        def finish_redirect(_):
            page.url = PERSONAL
            page.text = STATISTICS

        with patch.object(scrape.time, 'monotonic', return_value=100.), \
                patch.object(scrape.time, 'sleep', side_effect=finish_redirect) as sleep:
            self.assertTrue(scrape.wait_authenticated(page, page.context, timeout=12))
        sleep.assert_called_once()

    def test_all_predicates_reject_unverified_pages_even_with_ticket(self):
        cases = [
            ('blank SSO', auth_page(url=login.LOGIN_URL)),
            ('blank personal page', auth_page()),
            ('portal shell', auth_page('我的课程 退出', 'https://portal.buct.edu.cn/')),
            ('new portal', auth_page('个人中心 注销', 'https://sidportal.buct.edu.cn/')),
            ('SSO form', auth_page(STATISTICS, 'https://sidportal.buct.edu.cn/login')),
            ('verification prompt', auth_page('用户名密码 验证码 我的课程')),
            ('old platform login', auth_page('我的课程 退出',
                                           'https://course.buct.edu.cn/meol/login.jsp')),
            ('visible password', auth_page(STATISTICS,
                                          selectors={"input[type='password']": True})),
            ('foreign page', auth_page(STATISTICS, 'https://evilbuct.edu.cn/meol/personal.do')),
            ('lookalike host', auth_page(STATISTICS,
                                        'https://course.buct.edu.cn.example.com/meol/personal.do')),
            ('login return query', auth_page('统一身份认证登录 我的课程', login.LOGIN_URL)),
        ]
        for name, page in cases:
            with self.subTest(name=name):
                self.assertFalse(login.is_logged_in(page))
                self.assertFalse(scrape.page_authenticated(page))
                self.assertFalse(scrape.logged_in(page, page.context))
                self.assertFalse(scrape.wait_authenticated(page, page.context, timeout=0))

    def test_valid_platform_pages_work_without_ticket(self):
        pages = [
            auth_page(STATISTICS + ' 统一身份认证登录'),
            auth_page(STATISTICS, PERSONAL + '?back=sso_login.jsp'),
            auth_page('我的课程', 'https://course.buct.edu.cn/meol/index.jsp'),
            auth_page(selectors={'#userName': '脱敏同学'}),
        ]
        for page in pages:
            page.context.cookies.return_value = []
            with self.subTest(url=page.url, text=page.text):
                self.assertTrue(login.is_logged_in(page))
                self.assertTrue(scrape.page_authenticated(page))
                self.assertTrue(scrape.logged_in(page, page.context))
                self.assertTrue(scrape.wait_authenticated(page, page.context, timeout=0))

    def test_login_frame_text_cannot_authenticate_its_parent(self):
        page = auth_page(url='https://sidportal.buct.edu.cn/login')
        page.frames.append(auth_page(STATISTICS, 'https://example.com/embedded'))
        self.assertFalse(login.is_logged_in(page))
        self.assertFalse(scrape.page_authenticated(page))


class LoginStateCheckTests(IsolatedCase):
    def setUp(self):
        super().setUp()
        self.state_file = self.root / 'storage_state.json'
        self.state_file.write_text(json.dumps({'cookies': [], 'origins': []}), encoding='utf-8')
        self.state_patch = patch.object(login, 'STATE_FILE', self.state_file)
        self.state_patch.start()
        self.addCleanup(self.state_patch.stop)
        self.page = auth_page(STATISTICS)
        self.context = Mock(pages=[self.page])
        self.context.new_page.return_value = self.page
        self.browser = Mock()
        self.browser.new_context.return_value = self.context
        self.playwright = Mock()
        self.playwright.chromium.launch.return_value = self.browser
        self.runtime = patch.object(login, 'sync_playwright')
        self.start = self.runtime.start()
        self.start.return_value.__enter__.return_value = self.playwright
        self.addCleanup(self.runtime.stop)

    def test_missing_state_is_false_without_launching_browser(self):
        self.state_file.unlink()
        self.assertFalse(login._logged_in_via_state())
        self.start.assert_not_called()

    def test_corrupt_state_is_false_and_browser_is_closed(self):
        self.state_file.write_text('{bad json', encoding='utf-8')
        self.browser.new_context.side_effect = json.JSONDecodeError('invalid state', '{', 0)
        self.assertFalse(login._logged_in_via_state())
        self.browser.close.assert_called_once()

    def test_invalid_state_schema_is_false_and_browser_is_closed(self):
        self.browser.new_context.side_effect = PlaywrightError('invalid cookies schema')
        self.assertFalse(login._logged_in_via_state())
        self.browser.close.assert_called_once()

    def test_navigation_failure_is_false_and_browser_is_closed(self):
        self.page.goto = Mock(side_effect=PlaywrightError('navigation timed out'))
        self.assertFalse(login._logged_in_via_state())
        self.browser.close.assert_called_once()

    def test_state_check_accepts_well_formed_reminder_even_when_empty(self):
        self.page.text = ''
        self.page.selector_values['body'] = True
        navigate = self.page.goto

        def open_page(url, **kwargs):
            navigate(url, **kwargs)
            self.assertEqual(kwargs['timeout'], 2500)
            return SimpleNamespace(status=200, url=url)

        self.page.goto = open_page
        with patch.object(scrape, 'wait_authenticated') as wait:
            self.assertTrue(login._logged_in_via_state())
        self.assertEqual(self.page.gotos, [REMINDER])
        wait.assert_not_called()
        self.browser.close.assert_called_once()

    def test_state_check_uses_sso_when_reminder_is_inconclusive(self):
        cases = [
            ('blank 200', 200, REMINDER, '', False),
            ('login in a 200', 200, REMINDER, '登录时间超时，请重新登录', True),
            ('different destination', 200, PERSONAL, STATISTICS, True),
            ('404', 404, REMINDER, '', True),
            ('no response', None, REMINDER, '', False),
        ]
        for name, status, destination, text, shape in cases:
            with self.subTest(name=name):
                page = auth_page(text, selectors={'body': shape})
                navigate = page.goto

                def open_page(url, **kwargs):
                    navigate(url, **kwargs)
                    if url == REMINDER:
                        if status is None:
                            raise PlaywrightError('fixture navigation timeout')
                        page.url = destination
                        return SimpleNamespace(status=status, url=destination)
                    return None

                page.goto = open_page
                self.context.new_page.return_value = page
                with patch.object(scrape, 'wait_authenticated', return_value=True) as wait:
                    self.assertTrue(login._logged_in_via_state())
                self.assertEqual(page.gotos, [REMINDER, login.LOGIN_URL])
                wait.assert_called_once_with(page, self.context, timeout=12)

    def test_state_check_uses_bounded_shared_wait_and_stored_state(self):
        self.page.text = ''
        self.page.url = login.LOGIN_URL
        with patch.object(scrape, 'wait_authenticated', return_value=True) as wait:
            self.assertTrue(login._logged_in_via_state())
        wait.assert_called_once_with(self.page, self.context, timeout=12)
        self.browser.new_context.assert_called_once_with(
            storage_state=str(self.state_file), ignore_https_errors=True)
        self.assertEqual(self.page.gotos, [REMINDER, login.LOGIN_URL])
        self.browser.close.assert_called_once()

    def test_state_check_never_bypasses_shared_rejection_with_frame_text(self):
        self.page.url = 'https://sidportal.buct.edu.cn/login'
        self.page.frames.append(auth_page(STATISTICS, 'https://example.com/embedded'))
        with patch.object(scrape, 'wait_authenticated', return_value=False) as wait:
            self.assertFalse(login._logged_in_via_state())
        wait.assert_called_once()
        self.browser.close.assert_called_once()

    def test_check_cli_retains_status_tokens_and_exit_codes(self):
        for valid, code, token in ((False, 1, 'NEED_LOGIN'), (True, 0, 'LOGGED_IN')):
            output = io.StringIO()
            with self.subTest(valid=valid), patch.object(login.sys, 'argv', ['login.py', '--check']), \
                    patch.object(login, 'PROFILE_DIR', self.root / 'profile'), \
                    patch.object(login, 'FetchLock'), \
                    patch.object(login, '_logged_in_via_state', return_value=valid), \
                    redirect_stdout(output):
                self.assertEqual(login.main(), code)
                self.assertEqual(output.getvalue().strip(), token)

    def test_background_renewal_can_reuse_state_written_while_waiting_for_lock(self):
        for verified in (True, False):
            with self.subTest(verified=verified):
                self.state_file.unlink(missing_ok=True)

                @contextmanager
                def lock():
                    self.state_file.write_text('{"cookies":[],"origins":[]}', encoding='utf-8')
                    yield

                argv = ['login.py', '--auto', '--headless', '--no-wait', '--reuse-after', 'missing']
                with patch.object(login.sys, 'argv', argv), \
                        patch.object(login, 'PROFILE_DIR', self.root / 'profile'), \
                        patch.object(login, 'FetchLock', return_value=lock()), \
                        patch.object(login, '_logged_in_via_state', return_value=verified) as check, \
                        patch.object(login, 'run_auto', return_value=1) as auto, \
                        redirect_stdout(io.StringIO()):
                    self.assertEqual(login.main(), 0 if verified else 1)
                check.assert_called_once()
                if verified:
                    auto.assert_not_called()
                else:
                    auto.assert_called_once_with(headless=True, no_wait=True, fresh=False)


class LoginEntryPointTests(unittest.TestCase):
    def setUp(self):
        self.page = auth_page()
        # The fixture represents the final page after the SSO redirect.
        self.page.goto = Mock()
        self.context = Mock(pages=[self.page])
        self.context.new_page.return_value = self.page
        self.runtime = patch.object(login, 'sync_playwright')
        self.runtime.start()
        self.addCleanup(self.runtime.stop)
        self.output = io.StringIO()
        self.stdout = redirect_stdout(self.output)
        self.stdout.__enter__()
        self.addCleanup(self.stdout.__exit__, None, None, None)

    def test_automatic_login_does_not_save_blank_personal_page_with_ticket(self):
        with patch.object(login, 'launch_any', return_value=self.context), \
                patch.object(login, '_wait_for_initial_login', return_value=False), \
                patch.object(login, 'auto_submit', return_value='nopass'), \
                patch.object(login, 'has_captcha', return_value=False), \
                patch.object(login.time, 'sleep') as sleep, \
                patch.object(login.time, 'time', side_effect=[0, 100]), \
                patch.object(login, 'save_state') as save:
            self.assertEqual(login.run_auto(headless=True, no_wait=True), 1)
        save.assert_not_called()
        self.context.close.assert_called_once()
        sleep.assert_not_called()

    def test_manual_login_does_not_save_blank_personal_page_with_ticket(self):
        with patch.object(login, 'launch_ctx', return_value=self.context), \
                patch.object(login.time, 'sleep'), \
                patch.object(login.time, 'time', side_effect=[0, 1, 301]), \
                patch.object(login, 'save_state') as save:
            self.assertEqual(login.run_manual(), 1)
        save.assert_not_called()
        self.context.close.assert_called_once()

    def test_automatic_login_still_saves_verified_platform_session(self):
        self.page.text = STATISTICS
        with patch.object(login, 'launch_any', return_value=self.context), \
                patch.object(login.time, 'sleep') as sleep, \
                patch.object(login, 'save_state', return_value=True) as save:
            self.assertEqual(login.run_auto(headless=True, no_wait=True), 0)
        save.assert_called_once()
        sleep.assert_not_called()

    def test_auto_login_times_playwright_exit_separately_from_context_close(self):
        self.page.text = STATISTICS
        now = 0.0
        closed = []

        def close_context():
            nonlocal now
            closed.append('context')
            now += 0.25

        def exit_playwright(*exc):
            nonlocal now
            closed.append('playwright')
            now += 6.25

        self.context.close.side_effect = close_context
        login.sync_playwright.return_value.__exit__.side_effect = exit_playwright
        diagnostic = io.StringIO()
        with patch.object(login, 'launch_fresh', return_value=self.context), \
                patch.object(login, 'save_state', return_value=True), \
                patch.object(login.time, 'perf_counter', side_effect=lambda: now), \
                redirect_stderr(diagnostic):
            self.assertEqual(login.run_auto(headless=True, no_wait=True, fresh=True), 0)

        self.assertEqual(closed, ['context', 'playwright'])
        self.assertIn('总计 6.50 秒', diagnostic.getvalue())
        self.assertIn('关闭 Edge 会话 0.25 秒', diagnostic.getvalue())
        self.assertIn('退出 Playwright 运行时 6.25 秒', diagnostic.getvalue())

    def test_auto_login_logs_navigation_submit_wait_and_save_separately(self):
        self.page.url = 'https://sidportal.buct.edu.cn/login'
        tab = Mock()
        tab.first = tab
        tab.is_visible.return_value = False
        self.page.locator = Mock(return_value=tab)
        self.page.get_by_text = Mock(return_value=tab)
        now = 0.0

        def advance(seconds):
            nonlocal now
            now += seconds
            if seconds < 1:
                tab.is_visible.return_value = True

        def submit(page, **kwargs):
            self.assertTrue(tab.is_visible())
            page.url = PERSONAL
            page.text = STATISTICS
            return 'ok'

        diagnostic = io.StringIO()
        with patch.object(login, 'launch_any', return_value=self.context), \
                patch.object(login, 'auto_submit', side_effect=submit), \
                patch.object(login, 'dismiss_device_dialog'), \
                patch.object(login, 'has_captcha', return_value=False), \
                patch.object(login.time, 'sleep', side_effect=advance), \
                patch.object(login.time, 'monotonic', side_effect=lambda: now), \
                patch.object(login, 'save_state', return_value=True), \
                redirect_stderr(diagnostic):
            self.assertEqual(login.run_auto(headless=True, no_wait=True), 0)
        self.assertLess(now, 4)
        for stage in ('计时｜自动登录', '启动 Edge', '打开认证入口', '等待登录页就绪',
                      '填表提交', '等待认证完成', '保存会话'):
            self.assertIn(stage, diagnostic.getvalue())

    def test_auto_login_leaves_visible_challenge_to_manual_verification(self):
        self.page.url = 'https://sidportal.buct.edu.cn/login'
        self.page.locator = Mock()
        self.page.locator.return_value.first.is_visible.return_value = True
        with patch.object(login, 'launch_any', return_value=self.context), \
                patch.object(login, 'has_captcha', return_value=True), \
                patch.object(login, 'auto_submit', return_value='ok') as submit, \
                patch.object(login, 'dismiss_device_dialog'), \
                patch.object(login.time, 'sleep'), \
                patch.object(login.time, 'time', side_effect=[0, 100]), \
                patch.object(login, 'save_state') as save:
            self.assertEqual(login.run_auto(headless=True, no_wait=True), 1)
        submit.assert_not_called()
        save.assert_not_called()
        self.assertIn('平台要求额外验证', self.output.getvalue())

    def test_password_tab_waits_for_visible_inputs_without_fixed_sleep(self):
        page = Mock(url='https://sidportal.buct.edu.cn/login')
        tab, user, password = Mock(), Mock(), Mock()
        for loc in (tab, user, password):
            loc.first = loc
        tab.count.return_value = 1
        tab.is_visible.return_value = True
        user.is_visible.return_value = False
        password.is_visible.return_value = False
        page.locator.side_effect = {
            ".ant-tabs-tab:has-text('用户名密码')": tab,
            '#nameInput:visible': user,
            "input[type='password']:visible": password,
            '#submitBtn, input[type=password]': tab,
        }.__getitem__
        self.assertTrue(login.ensure_password_tab(page))
        tab.click.assert_called_once()
        user.wait_for.assert_called_once()
        password.wait_for.assert_called_once()
        page.wait_for_timeout.assert_not_called()

    def _sidportal_form(self):
        page = Mock(url='https://sidportal.buct.edu.cn/login', frames=[])
        tab, user, password = Mock(), Mock(), Mock()
        state = {'password_tab': True}
        for loc in (tab, user, password):
            loc.first = loc
            loc.count.return_value = 1
            loc.nth.return_value = loc
        tab.is_visible.return_value = True
        tab.evaluate.side_effect = lambda *args, **kwargs: state['password_tab']
        tab.click.side_effect = lambda **kwargs: state.update(password_tab=True)

        for field in (user, password):
            field.is_visible.side_effect = lambda: state['password_tab']
            field.is_editable.return_value = True

        def require_visible(value, **kwargs):
            if not state['password_tab']:
                raise PlaywrightTimeout('the password tab became hidden')

        user.fill.side_effect = require_visible
        password.fill.side_effect = require_visible
        page.locator.side_effect = {
            ".ant-tabs-tab:has-text('用户名密码')": tab,
            '#nameInput:visible': user,
            '#nameInput': user,
            "input[type='password']:visible": password,
            "input[type='password']": password,
        }.__getitem__
        return page, tab, user, password, state

    def test_reselects_password_tab_if_initialisation_switches_during_credential_read(self):
        page, tab, user, password, state = self._sidportal_form()

        def read_credentials():
            state['password_tab'] = False
            return 'fixture-account', 'fixture-password'

        with patch.object(login.local_settings, 'credentials', side_effect=read_credentials), \
                patch.object(login, 'has_captcha', return_value=False), \
                patch.object(login, '_sync_values'), \
                patch.object(login, '_click_submit', return_value='ok') as submit:
            self.assertEqual(login.auto_submit(page), 'ok')
        tab.click.assert_called_once()
        submit.assert_called_once()
        for field in (user, password):
            field.fill.assert_called_once()
            self.assertLessEqual(field.fill.call_args.kwargs['timeout'], 5000)

    def test_retries_fill_once_if_password_tab_switches_between_fields(self):
        page, tab, user, password, state = self._sidportal_form()

        def fill_account(value, **kwargs):
            if user.fill.call_count == 1:
                state['password_tab'] = False

        user.fill.side_effect = fill_account
        with patch.object(login.local_settings, 'credentials', return_value=('fixture-user', 'fixture-password')), \
                patch.object(login, 'has_captcha', return_value=False), \
                patch.object(login, '_sync_values'), \
                patch.object(login, '_click_submit', return_value='ok') as submit:
            self.assertEqual(login.auto_submit(page), 'ok')
        tab.click.assert_called_once()
        self.assertEqual(user.fill.call_count, 2)
        submit.assert_called_once()

    def test_headless_sidportal_uses_saved_credentials_without_autofill_wait(self):
        page, _, user, password, _ = self._sidportal_form()
        with patch.object(login.local_settings, 'credentials', return_value=(None, None)), \
                patch.object(login, 'has_captcha', return_value=False), \
                patch.object(login, '_saved_credentials', return_value=('fixture-user', 'fixture-password')) as saved, \
                patch.object(login, '_sync_values'), \
                patch.object(login, '_click_submit', return_value='ok'), \
                patch.object(login.time, 'sleep') as sleep:
            self.assertEqual(login.auto_submit(page, headless=True), 'ok')
        saved.assert_called_once()
        user.click.assert_not_called()
        password.click.assert_not_called()
        sleep.assert_not_called()


    def test_automatic_login_finishes_device_prompt_before_platform_check(self):
        self.page.url = 'https://sidportal.buct.edu.cn/'

        def dismiss(page):
            page.url = PERSONAL
            page.text = STATISTICS
            return True

        with patch.object(login, 'launch_any', return_value=self.context), \
                patch.object(login, '_wait_for_initial_login', return_value=False), \
                patch.object(login, 'auto_submit', return_value='ok'), \
                patch.object(login, 'dismiss_device_dialog', side_effect=dismiss), \
                patch.object(login, 'has_captcha', return_value=False), \
                patch.object(login.time, 'sleep'), \
                patch.object(login.time, 'time', side_effect=[0, 100]), \
                patch.object(login, 'save_state', return_value=True) as save:
            self.assertEqual(login.run_auto(headless=True, no_wait=True), 0)
        save.assert_called_once()
        self.context.close.assert_called_once()

    def test_manual_login_still_saves_verified_platform_session(self):
        self.page.text = STATISTICS
        with patch.object(login, 'launch_ctx', return_value=self.context), \
                patch.object(login.time, 'sleep'), \
                patch.object(login.time, 'time', side_effect=[0, 1]), \
                patch.object(login, 'save_state', return_value=True) as save:
            self.assertEqual(login.run_manual(), 0)
        save.assert_called_once()

    def test_pending_credentials_require_fresh_manual_context(self):
        self.page.text = STATISTICS
        with patch.object(login.local_settings, 'needs_login', return_value=True), \
                patch.object(login, 'launch_ctx', return_value=self.context), \
                patch.object(login, 'launch_fresh', return_value=self.context, create=True) as fresh, \
                patch.object(login.time, 'sleep'), \
                patch.object(login.time, 'time', side_effect=[0, 1]), \
                patch.object(login, 'save_state', return_value=True):
            self.assertEqual(login.run_manual(), 0)
        fresh.assert_called_once()

    def test_session_is_rechecked_immediately_before_saving(self):
        with patch.object(login.time, 'sleep'):
            self.assertFalse(login.save_state(self.context, self.page, 'test login'))
        self.context.storage_state.assert_not_called()


if __name__ == '__main__':
    unittest.main()
