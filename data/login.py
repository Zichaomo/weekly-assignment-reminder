# -*- coding: utf-8 -*-
"""北化在线（THEOL）登录：自动填充 + 自动点登录，人工只兜底。

流程：
  1. 用持久 Edge profile（存过北化账号密码的那份）打开 sso_login.jsp（免密入口）。
  2. 会话仍有效 -> 直接保存 storage_state.json 并退出。
  3. 落到登录页 -> 在 iframe `login-normal.html` 里点一下用户名，触发 Edge 自动填充，
     再点密码框，然后自动点「登录」。
  4. 若平台弹腾讯滑块验证码（登录页确实加载了 turing.captcha.gtimg.com 的 SDK），
     脚本**不关窗口**，提示你在这个窗口里手动拖一下滑块；脚本同时继续轮询，
     一登录成功立刻把会话落盘。

控制台保存的账号密码由当前 Windows 用户 DPAPI 加密，登录优先读取该凭据。
Edge 自动填充和密码库提供兼容兜底，认证成功后保存 cookie / storage_state。

用法:
    python login.py              # 自动登录优先，卡住则转人工（同一窗口，默认）
    python login.py --manual     # 跳过自动填充，直接人工登录
    python login.py --no-wait    # 自动提交后只等 45 秒，不成不转人工（给定时任务用）
    python login.py --check      # 只检查 storage_state.json 是否仍有效
    python login.py --headless   # 无头执行（定时自动登录使用）
    python login.py --fresh      # 在新上下文中重新认证
"""
import argparse
import sys
import time
from contextlib import ExitStack
from pathlib import Path

from playwright.sync_api import Error as PlaywrightError, sync_playwright

from platform_auth import session_version
from platform_lock import FetchLock, LockTimeout
import scrape
import local_settings
import run_history

# Windows 下子进程 stdout 默认 GBK，父进程按 utf-8 读会乱码，统一强制 utf-8
for _stream in (sys.stdout, sys.stderr):
    try:
        _stream.reconfigure(encoding="utf-8", errors="replace")
    except Exception:  # noqa: BLE001
        pass

BASE = "https://course.buct.edu.cn"
LOGIN_URL = BASE + "/meol/homepage/common/sso_login.jsp"   # 免密入口（不是 /meol）
REMINDER_URL = BASE + '/meol/welcomepage/student/interaction_reminder_v8.jsp'
REMINDER_REFERER = BASE + '/meol/welcomepage/student/index.jsp'

from runtime_paths import USER_DATA

ROOT = USER_DATA
PROFILE_DIR = ROOT / "browser-profile"
STATE_FILE = ROOT / "storage_state.json"
SHOT_FILE = ROOT / "login_result.png"

AUTO_TIMEOUT_SEC = 150    # 自动阶段等待上限（秒）
MANUAL_TIMEOUT_SEC = 300  # 转人工后留给用户点滑块/输验证码的时间
POLL_STEP = 2
LOGIN_READY_TIMEOUT_SEC = 4
FORM_FILL_TIMEOUT_SEC = 4


# ---------------------------------------------------------------- 启动浏览器
def launch_ctx(p, headless=False, retries=3):
    """本机 Edge 偶发启动即崩，重试几次。

    日常重新登录和定时续登共用该 profile，复用浏览器会话和设备信任状态。
    账号设置待验证时，由 run_auto 使用独立上下文重新认证。
    """
    last = None
    for i in range(retries):
        try:
            return p.chromium.launch_persistent_context(
                user_data_dir=str(PROFILE_DIR),
                headless=headless,
                channel="msedge",
                args=[
                    "--disable-blink-features=AutomationControlled",
                    "--no-sandbox",
                    "--start-maximized",          # 让你一眼看见窗口，方便手动过验证码
                ],
                viewport=None,
                locale="zh-CN",
                ignore_https_errors=True,
            )
        except Exception as e:  # noqa: BLE001
            last = e
            print(f"浏览器启动失败({i+1}/{retries}): {type(e).__name__}: {e}")
            time.sleep(2)
    raise last


# ---------------------------------------------------------------- 登录判定
def is_logged_in(page) -> bool:
    """Use the same authenticated platform-page evidence as scraping."""
    return scrape.page_authenticated(page)


def _probe_reminder_page(page) -> bool:
    """Accept only the protected reminder panel at the exact browser destination."""
    try:
        response = run_history.navigate(page, REMINDER_URL, '待办页探针导航',
                                        timeout=2500, referer=REMINDER_REFERER)
        if (response is None or response.status != 200
                or response.url != REMINDER_URL or page.url != REMINDER_URL):
            return False
        with run_history.phase('待办页探针校验'):
            if scrape.page_is_login(page):
                return False
            text = page.inner_text('body', timeout=500).lower()
            if any(marker in text for marker in (
                    'permission denied', '登录时间超时', '请重新登录', '用户身份错误',
                    '您尚未登录', '没有权限', '无权访问', '只有注册用户才可以提交错误报告')):
                return False
            # The authenticated panel also renders these containers with zero homework rows.
            return bool(page.eval_on_selector('body', """body =>
                !!body.querySelector('#reminderwrap, .reminderwrap') &&
                !!body.querySelector('#reminderbody, .reminderbody') &&
                !!body.querySelector('#reminder, .reminder, #systemreminder, .systemreminder')
            """))
    except PlaywrightError:
        return False


def _logged_in_via_state() -> bool:
    """用 storage_state.json 新建无头上下文判断登录是否仍有效。

    必须与 scrape.py 同路径（launch + new_context(storage_state=...)），
    不能查持久 profile —— 那是另一份登录态，会误报 NEED_LOGIN。

    待办页能确认现有 MEOL 会话时直接返回。空白、出错或跳转时仍走 SSO，
    让有效的统一认证票据有机会建立新的 MEOL 会话。
    """
    try:
        if local_settings.needs_login() or not STATE_FILE.is_file():
            return False
        with run_history.timed_operation('检查已保存会话'), ExitStack() as resources:
            with run_history.phase('启动 Edge'):
                p = resources.enter_context(sync_playwright())
                browser = p.chromium.launch(headless=True, channel="msedge", args=["--no-sandbox"])
            try:
                with run_history.phase('加载已保存会话'):
                    ctx = browser.new_context(storage_state=str(STATE_FILE), ignore_https_errors=True)
                    page = ctx.new_page()
                if _probe_reminder_page(page):
                    print('会话检查：待办页探针已验证北化在线会话。', file=sys.stderr)
                    return True
                run_history.navigate(page, LOGIN_URL, '打开认证入口', timeout=30000)
                with run_history.phase('验证北化在线会话'):
                    return scrape.wait_authenticated(page, ctx, timeout=12)
            finally:
                with run_history.phase('关闭 Edge'):
                    browser.close()
    except (OSError, ValueError, PlaywrightError):
        return False


# ---------------------------------------------------------------- 自动登录
def is_new_sso(page) -> bool:
    """是否落在 2026-10 改版后的新统一认证页（sidportal，Angular 单页、没有 iframe）。"""
    u = (page.url or "").lower()
    return ("sidportal" in u) or ("experimental-auth-endpoint" in u)


def _visible_password_tab(page):
    for sel in (".ant-tabs-tab:has-text('用户名密码')",
                "[class*=tabs-tab]:has-text('用户名密码')"):
        tab = page.locator(sel).first
        if tab.is_visible():
            return tab
    tab = page.get_by_text('用户名密码', exact=True).first
    return tab if tab.is_visible() else None


def _visible_login_inputs(frame, modern):
    username = '#nameInput' if modern else "input[name='username']"
    password = "input[type='password']" if modern else "input[name='password']"
    return (frame.locator(f'{username}:visible').first,
            frame.locator(f'{password}:visible').first)


def _tab_is_selected(tab):
    if tab is None:
        return True
    return tab.evaluate("""el => {
        const wrapper = el.closest('.ant-tabs-tab') || el;
        const target = el.closest('[role=tab]') || wrapper.querySelector('[role=tab]') || wrapper;
        const selected = target.getAttribute('aria-selected');
        return selected === null ? true : selected === 'true';
    }""", timeout=500) is not False


def _editable_form(page, frame, modern):
    fields = _visible_login_inputs(frame, modern)
    states = ['不可见' if not field.is_visible() else
              '可编辑' if field.is_editable(timeout=400) else '不可编辑' for field in fields]
    if states != ['可编辑', '可编辑']:
        print(f'登录输入框状态：账号框{states[0]}，密码框{states[1]}。')
    elif not modern or _tab_is_selected(_visible_password_tab(page)):
        return fields
    else:
        print('密码标签未处于选中状态。')
    return None


def _time_left_ms(deadline):
    return max(1, int((deadline - time.monotonic()) * 1000))


def ensure_password_tab(page, *, timeout=3000) -> bool:
    """Select the password tab before using the form revealed by it."""
    if not is_new_sso(page):
        return True
    deadline = time.monotonic() + timeout / 1000
    try:
        username, password = _visible_login_inputs(page, modern=True)
        tab = _visible_password_tab(page)
        if username.is_visible() and password.is_visible() and _tab_is_selected(tab):
            return True
        if tab is None:
            tab = page.get_by_text('用户名密码', exact=True).first
        tab.click(timeout=_time_left_ms(deadline))
        username.wait_for(state='visible', timeout=_time_left_ms(deadline))
        password.wait_for(state='visible', timeout=_time_left_ms(deadline))
        return True
    except PlaywrightError:
        return False


def _saved_credentials():
    """从本机 Edge 密码库取北化账号（运行时解密，不落盘）。"""
    try:
        sys.path.insert(0, str(ROOT))
        import edge_cred
        return edge_cred.get_saved_credentials()
    except Exception as e:  # noqa: BLE001
        print(f"  凭据：读取 Edge 密码库失败（{type(e).__name__}）")
        return None, None


def _visible(loc):
    """在一个定位器匹配到的多个元素里挑第一个可见的。"""
    try:
        n = loc.count()
    except Exception:  # noqa: BLE001
        return None
    for i in range(min(n, 6)):
        try:
            el = loc.nth(i)
            if el.is_visible():
                return el
        except Exception:  # noqa: BLE001
            continue
    return loc.first if n else None


def find_login_frame(page):
    """登录表单所在位置。

    旧版：portal 的 iframe `normal/login-normal.html`。
    新版（2026-10）：sidportal 的 Angular 主页面上，直接返回 page。
    """
    for fr in page.frames:
        try:
            if "login-normal.html" in (fr.url or ""):
                return fr
        except Exception:  # noqa: BLE001
            pass
    if is_new_sso(page):
        return page
    return None


def _wait_for_initial_login(page) -> bool:
    """Return whether SSO finished while waiting for its first actionable page."""
    deadline = time.monotonic() + LOGIN_READY_TIMEOUT_SEC
    while True:
        if is_logged_in(page):
            return True
        try:
            modern = is_new_sso(page)
            frame = find_login_frame(page)
            if frame is not None and all(field.is_visible() for field in _visible_login_inputs(frame, modern)):
                return False
            if modern and _visible_password_tab(page) is not None:
                return False
        except PlaywrightError:
            pass  # The page or frame can be replaced during a redirect.
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            return False
        time.sleep(min(0.15, remaining))


def read_value(loc) -> str:
    """读输入框当前值；读不到就返回空串。"""
    try:
        return (loc.input_value(timeout=800) or "").strip()
    except Exception:  # noqa: BLE001
        return ""


def has_captcha(page, *, visible_only=False) -> bool:
    """腾讯滑块 / 图形验证码 / 短信验证码是否已弹出（含新版页面的选择器）。"""
    try:
        frames = page.locator(
            "iframe[src*='captcha'], iframe[src*='turing'], iframe[id*='tcaptcha'], "
            "iframe[src*='challenge']"
        )
        count = frames.count()
        if count and (not visible_only or any(frames.nth(i).is_visible() for i in range(min(count, 6)))):
            return True
    except Exception:  # noqa: BLE001
        pass
    try:
        for s in ("#tcaptcha_iframe", ".tcaptcha-transform", "#TencentCaptcha",
                  ".nc-container", "#nc_1_wrapper", "#aliyunCaptcha",
                  "img[src*='captcha' i]", ".captcha-img", "#captchaImg",
                  "input[placeholder*='验证码']"):
            el = page.locator(s)
            if el.count() and el.first.is_visible():
                return True
    except Exception:  # noqa: BLE001
        pass
    return False



def dismiss_device_dialog(page) -> bool:
    """登录后门户会弹「是否添加常用设备？」。

    选「是」= 把本机记为常用设备，之后再登录通常不再要滑块 —— 这是自动登录的长期收益，
    所以这里点「是」；点不到就跳过，不影响主流程。
    """
    for fr in page.frames:
        try:
            yes = fr.locator(".device-dialog-btns-change-rember")
            if yes.count():
                yes.first.click(timeout=1500)
                print("  已自动点击「是否添加常用设备？→ 是」")
                return True
        except Exception:  # noqa: BLE001
            pass
    return False


def _sync_values(u_loc, p_loc, u_val: str, p_val: str) -> None:
    """把账号密码写回 DOM 并派发 input/change 事件。

    自动填充（或 fill）有时只改 DOM 不触发框架事件，提交时 Angular/Vue
    从自己的模型取到的仍是空值 —— 那样点下去只会白等。
    """
    sync = """(el, value) => {
        const style = getComputedStyle(el);
        if (!el.getClientRects().length || style.visibility === 'hidden' ||
            el.readOnly || el.matches(':disabled')) return;
        const setter = Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype, 'value').set;
        setter.call(el, value);
        for (const name of ['input', 'change', 'blur']) {
            el.dispatchEvent(new Event(name, {bubbles: true}));
        }
    }"""
    try:
        u_loc.evaluate(sync, u_val, timeout=500)
        p_loc.evaluate(sync, p_val, timeout=500)
    except Exception as e:  # noqa: BLE001
        print(f"  提示：同步表单值失败（{type(e).__name__}），继续尝试提交")


def _click_submit(page, fr, p_loc):
    """点登录按钮。新版是 #submitBtn（两个框都有值才从 disabled 变可点）。"""
    if is_new_sso(page):
        button = page.locator("#submitBtn:visible:not([class*='disabled']):not([aria-disabled='true'])").first
        try:
            button.click(timeout=2500, no_wait_after=True)
            return 'ok'
        except PlaywrightError as exc:
            print(f"  点击「立即登录」失败（{type(exc).__name__}）")
            return 'noclick'

    btn = fr.locator("button:has-text('登录'), button:has-text('立即登录'), "
                     "input[type=submit][value*='登录'], .login-btn, #loginBtn")
    try:
        b = _visible(btn)
        if b is not None:
            b.click(timeout=4000)
            return "ok"
    except Exception as e:  # noqa: BLE001
        print(f"  点登录按钮失败（{type(e).__name__}），改按回车")
    try:
        p_loc.press("Enter", timeout=2500)
        return "ok"
    except Exception as e:  # noqa: BLE001
        print(f"  回车也失败（{type(e).__name__}）")
        return "noclick"


def _edge_autofill(u_loc, p_loc):
    with run_history.phase('等待 Edge 自动填充'):
        u_val = p_val = ""
        for _ in range(5):
            try:
                u_loc.click(timeout=1000)
            except Exception:  # noqa: BLE001
                pass
            time.sleep(0.8)
            u_val = read_value(u_loc)
            if u_val:
                break
        if u_val:
            for _ in range(4):
                try:
                    p_loc.click(timeout=1000)
                except Exception:  # noqa: BLE001
                    pass
                time.sleep(0.6)
                p_val = read_value(p_loc)
                if p_val:
                    break
            print('  Edge 已自动填充学校账号' if p_val else '  Edge 密码自动填充为空')
    return u_val, p_val


def _submit_login_form(page, frame, modern, user, password, *, autofilled=False):
    deadline = time.monotonic() + FORM_FILL_TIMEOUT_SEC
    for attempt in range(2 if modern else 1):
        if has_captcha(page, visible_only=True):
            return 'challenge'
        try:
            if attempt:
                with run_history.phase('重新选择密码标签'):
                    if not ensure_password_tab(page, timeout=_time_left_ms(deadline)):
                        break
            with run_history.phase('确认输入框可用'):
                fields = _editable_form(page, frame, modern)
            if fields is None:
                continue
            u_loc, p_loc = fields
            if not autofilled or attempt:
                with run_history.phase('填写账号密码'):
                    with run_history.phase('填写账号框'):
                        u_loc.fill(user, timeout=min(1250, _time_left_ms(deadline)))
                    with run_history.phase('填写密码框'):
                        p_loc.fill(password, timeout=min(1250, _time_left_ms(deadline)))
            with run_history.phase('同步表单输入'):
                _sync_values(u_loc, p_loc, user, password)
            if _editable_form(page, frame, modern) is None:
                continue
        except PlaywrightError as exc:
            # A late initialization switch can hide both inputs during filling.
            # Retry only if the password form disappeared, before any click.
            try:
                retry = modern and not attempt and _editable_form(page, frame, modern) is None
            except PlaywrightError:
                retry = False
            if retry and time.monotonic() < deadline:
                continue
            print(f'填写登录表单失败（{type(exc).__name__}）')
            return 'fill_failed'
        if has_captcha(page, visible_only=True):
            return 'challenge'
        with run_history.phase('操作提交按钮'):
            return _click_submit(page, frame, p_loc)
    print('用户名密码标签或输入框未能保持可用。')
    return 'noframe'


def auto_submit(page, *, headless=False) -> str:
    """Prepare and submit the form once, or report why no submit occurred."""
    modern = is_new_sso(page)
    with run_history.phase('切换密码标签'):
        if not ensure_password_tab(page):
            return 'noframe'
    frame = find_login_frame(page)
    if frame is None:
        return 'noframe'

    with run_history.phase('读取控制台凭据'):
        user, password = local_settings.credentials()
    if user and password:
        print('凭据来源：控制台保存的学校账号')
        return _submit_login_form(page, frame, modern, user, password)

    fields = _visible_login_inputs(frame, modern)
    if not (headless and modern):
        user, password = _edge_autofill(*fields)
        if user and password:
            return _submit_login_form(page, frame, modern, user, password, autofilled=True)

    with run_history.phase('读取 Edge 已保存凭据'):
        user, password = _saved_credentials()
    if user and password:
        print('凭据来源：Edge 密码库')
        return _submit_login_form(page, frame, modern, user, password)

    if headless and modern:
        user, password = (read_value(field) for field in fields)
        if user and password:
            return _submit_login_form(page, frame, modern, user, password, autofilled=True)
    return 'nopass'



def save_state(ctx, page, why: str) -> bool:
    """落盘会话 + 截图。"""
    time.sleep(1.5)
    if not is_logged_in(page):
        print("保存前未能确认北化在线登录成功，请完成登录后重试。")
        return False
    try:
        ctx.storage_state(path=str(STATE_FILE))
        local_settings.mark_logged_in()
    except Exception as e:  # noqa: BLE001
        print(f"保存会话失败：{e}")
        return False
    print(f"OK: {why}，会话已保存到 {STATE_FILE}")
    print("URL:", page.url)
    try:
        page.screenshot(path=str(SHOT_FILE), full_page=False)
        print("截图:", SHOT_FILE)
    except Exception:  # noqa: BLE001
        pass
    return True


def launch_fresh(p, headless=False):
    browser = p.chromium.launch(headless=headless, channel='msedge', args=['--no-sandbox'])
    return browser.new_context(ignore_https_errors=True, locale='zh-CN', viewport=None)


def launch_any(p, headless=False):
    """优先用持久 profile；被别的窗口占用时退回临时上下文。

    为什么要这层降级（2026-10-18 实测）：计划任务在 09:08 补跑时，持久 profile
    正被另一个 Edge 窗口占用，Edge 只回一句「已在现有浏览器会话中打开」就退出，
    `launch_persistent_context` 抛 TargetClosedError，3 次重试全废 —— 一次登录
    都没尝试就失败了。而改版后凭据本来就不依赖 profile（由 edge_cred 从密码库取），
    所以退回临时上下文同样能自动登录，只是少了一点设备指纹的连续性。
    """
    try:
        return launch_ctx(p, headless=headless)
    except Exception as e:  # noqa: BLE001
        print(f"！持久 profile 启动失败（{type(e).__name__}），改用临时上下文继续…")
        browser = p.chromium.launch(headless=headless, channel="msedge",
                                    args=["--no-sandbox"])
        return browser.new_context(ignore_https_errors=True, locale="zh-CN",
                                   viewport=None)


# ---------------------------------------------------------------- 主流程
def _enter_timed_playwright(resources):
    """Measure runtime exit separately while preserving context manager cleanup."""
    runtime = sync_playwright()
    playwright = runtime.__enter__()

    @resources.push
    def exit_runtime(*exc):
        with run_history.phase('退出 Playwright 运行时'):
            return runtime.__exit__(*exc)

    return playwright


def run_auto(headless=False, no_wait=False, fresh=False) -> int:
    """自动登录优先；卡住则不关窗口，转人工，同一窗口继续等。"""
    with run_history.timed_operation('自动登录'), ExitStack() as resources:
        with run_history.phase('启动 Edge'):
            p = _enter_timed_playwright(resources)
            if fresh or local_settings.needs_login():
                ctx = launch_fresh(p, headless=headless)
            else:
                ctx = launch_any(p, headless=headless)
            page = ctx.pages[0] if ctx.pages else ctx.new_page()
        run_history.navigate(page, LOGIN_URL, '打开认证入口', timeout=60000)
        with run_history.phase('等待登录页就绪'):
            already_authenticated = _wait_for_initial_login(page)

        if already_authenticated:
            with run_history.phase('保存会话'):
                ok = save_state(ctx, page, "会话仍然有效，免登录")
            with run_history.phase('关闭 Edge 会话'):
                ctx.close()
            return 0 if ok else 1

        print("=" * 64)
        print("未登录，开始自动登录：")
        if is_new_sso(page):
            print("  平台已改版为 sidportal 统一身份认证（无 iframe）——")
            print("  自动切到「用户名密码」标签，填账号密码后点「立即登录」。")
            print("  优先读取控制台保存的凭据，后台模式随后读取 Edge 密码库。")
        else:
            print("  Edge 会自动填充账号密码，脚本自动点「登录」。")
        print("=" * 64)

        with run_history.phase('填表提交'):
            result = 'challenge' if has_captcha(page, visible_only=True) else auto_submit(page, headless=headless)

        if result == "nopass":
            print("！Edge 没有自动填充密码（profile 里没存 / 密码已变）。")
            print("  请在浏览器窗口里手动输入一次账号密码并登录；")
            print("  登录成功后 Edge 会询问是否保存密码，选「保存」，下次就能全自动了。")
        elif result == "noframe":
            print("！用户名密码表单尚不可用。")
        elif result == 'fill_failed':
            print('！账号或密码输入框填写失败，请检查登录页。')
        elif result == "noclick":
            print("！找到了密码但点不到「登录」按钮，请手动点一下。")
        elif result == 'challenge':
            print('⚠️ 平台要求额外验证，请按认证页面的提示操作。')
        elif result == 'ok':
            print("已提交登录，等待平台响应...")

        if headless and no_wait and result != 'ok':
            # A redirect can complete while the form is being inspected.
            ok = False
            if is_logged_in(page):
                with run_history.phase('保存会话'):
                    ok = save_state(ctx, page, '会话仍然有效，免登录')
            if not ok:
                print('后台自动登录未提交，结束等待。')
            with run_history.phase('关闭 Edge 会话'):
                ctx.close()
            return 0 if ok else 1

        deadline = time.time() + (45 if no_wait else AUTO_TIMEOUT_SEC)
        manual_deadline = None
        submitted = result == "ok"
        warned_captcha = result == 'challenge'
        last_retry = 0.0

        authenticated = False
        with run_history.phase('等待认证完成'):
            while True:
                time.sleep(POLL_STEP)

                dismiss_device_dialog(page)
                if is_logged_in(page):
                    time.sleep(1.5)
                    if is_logged_in(page):
                        authenticated = True
                        break

                now = time.time()

                if has_captcha(page) and not warned_captcha:
                    warned_captcha = True
                    print("=" * 64)
                    print("⚠️ 平台要求额外验证。")
                    print("   请按认证页面上的要求完成人机或短信验证，脚本会继续等，")
                    print("   一登录成功就自动保存会话并退出。")
                    print("=" * 64)

                # 自动阶段：每 8 秒重试一次提交（验证码过掉后 / 自动填充晚到都能补上）
                if now < deadline and not no_wait and not warned_captcha:
                    if now - last_retry >= 8:
                        last_retry = now
                        if not submitted:
                            r = auto_submit(page, headless=headless)
                            submitted = r == "ok"
                            if submitted:
                                print("  重试提交成功，继续等待...")

                if now >= deadline:
                    if no_wait:
                        print("自动阶段结束（--no-wait）。")
                        break
                    if manual_deadline is None:
                        manual_deadline = now + MANUAL_TIMEOUT_SEC
                        print("=" * 64)
                        print(f"自动登录还没成功。窗口保持打开，我再等 {MANUAL_TIMEOUT_SEC} 秒：")
                        print("  请在该窗口手动完成登录（滑块 / 验证码 / 输密码都行）。")
                        print("  成功的话我立刻保存会话；不想等了，直接关掉浏览器窗口即可。")
                        print("=" * 64)

                if manual_deadline is not None and now >= manual_deadline:
                    print("TIMEOUT: 人工阶段也超时，未检测到登录成功。")
                    try:
                        page.screenshot(path=str(SHOT_FILE))
                        print("已截图:", SHOT_FILE)
                    except Exception:  # noqa: BLE001
                        pass
                    break

                # 用户手动关了窗口 -> 别再等了
                try:
                    if page.is_closed():
                        print("浏览器窗口已被关闭，退出。")
                        break
                except Exception:  # noqa: BLE001
                    pass

        if authenticated:
            with run_history.phase('保存会话'):
                ok = save_state(ctx, page, "自动登录成功")
            with run_history.phase('关闭 Edge 会话'):
                ctx.close()
            return 0 if ok else 1

        try:
            with run_history.phase('关闭 Edge 会话'):
                ctx.close()
        except Exception:  # noqa: BLE001
            pass
        return 1


def run_manual(headless=False) -> int:
    """纯人工登录（保留原来的行为）。"""
    with run_history.timed_operation('人工登录'), ExitStack() as resources:
        with run_history.phase('启动 Edge'):
            p = resources.enter_context(sync_playwright())
            ctx = (launch_fresh(p, headless=headless) if local_settings.needs_login()
                   else launch_ctx(p, headless=headless))
            page = ctx.pages[0] if ctx.pages else ctx.new_page()
        run_history.navigate(page, LOGIN_URL, '打开认证入口', timeout=60000)

        print("=" * 64)
        print("浏览器已打开，请在窗口中完成统一认证登录（学号/密码/验证码）。")
        print(f"登录成功后脚本会自动检测并保存会话，最长等待 {MANUAL_TIMEOUT_SEC} 秒。")
        print("=" * 64)

        deadline = time.time() + MANUAL_TIMEOUT_SEC
        ok = False
        with run_history.phase('等待人工认证'):
            while time.time() < deadline:
                if is_logged_in(page):
                    ok = True
                    break
                time.sleep(POLL_STEP)

        if not ok:
            print("TIMEOUT: 未检测到登录成功。当前 URL:", page.url)
            try:
                page.screenshot(path=str(SHOT_FILE))
            except Exception:  # noqa: BLE001
                pass
            ctx.close()
            return 1

        with run_history.phase('保存会话'):
            ok = save_state(ctx, page, "人工登录成功")
        try:
            body = page.inner_text("body")
            head = "\n".join(l.strip() for l in body.splitlines() if l.strip())[:500]
            print("---- 页面摘录 ----")
            print(head)
        except Exception as e:  # noqa: BLE001
            print("读取页面文本失败:", e)
        ctx.close()
        return 0 if ok else 1


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--check", action="store_true", help="只检查会话是否有效")
    ap.add_argument("--auto", action="store_true", help="自动登录（默认行为，保留此参数兼容旧用法）")
    ap.add_argument("--manual", action="store_true", help="跳过自动填充，直接人工登录")
    ap.add_argument('--fresh', action='store_true', help='使用新的浏览器上下文重新认证')
    ap.add_argument("--no-wait", action="store_true",
                    help="自动提交后只等 45 秒，不成不转人工（给定时任务用）")
    ap.add_argument("--headless", action="store_true", help="无头执行，适用于会话检查和后台自动登录")
    ap.add_argument('--reuse-after', help='等待平台锁时如果会话被其他任务刷新，先验证并复用')
    args = ap.parse_args()

    PROFILE_DIR.mkdir(parents=True, exist_ok=True)

    try:
        with ExitStack() as resources:
            with run_history.timed_operation('登录平台锁'), run_history.phase('等待平台锁'):
                resources.enter_context(FetchLock(wait_sec=120))
            if args.check:
                ok = _logged_in_via_state()
                print("LOGGED_IN" if ok else "NEED_LOGIN")
                return 0 if ok else 1
            if args.manual:
                return run_manual(headless=args.headless)
            if (not args.fresh and args.reuse_after is not None
                    and session_version(STATE_FILE) != args.reuse_after and _logged_in_via_state()):
                print('已验证并复用其他任务刷新的北化在线会话。')
                return 0
            return run_auto(headless=args.headless, no_wait=args.no_wait, fresh=args.fresh)
    except (LockTimeout, ValueError) as exc:
        print(f"NEED_LOGIN: {exc}")
        return 1


if __name__ == "__main__":
    sys.exit(run_history.run_cli(main))
