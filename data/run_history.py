"""Persist task diagnostics without storing credentials or full result payloads."""
from contextlib import contextmanager, redirect_stderr
from contextvars import ContextVar
from dataclasses import dataclass, field
import os
import re
import sys
import time
from urllib.parse import urlsplit

import cache_store

current_task = ContextVar('console_task', default='')
TASK_ENV = 'HOMEWORK_RUN_TASK_ID'
TIMING_PREFIX = '计时｜'
SLOW_NAVIGATION_SEC = 1.0
_current_timing = ContextVar('current_platform_timing', default=None)


def active_task_id():
    return current_task.get() or os.environ.get(TASK_ENV, '')


def redact(value):
    text = str(value or '')

    def safe_url(match):
        try:
            url = urlsplit(match.group())
            return f'{url.scheme}://{url.hostname}{url.path}'
        except ValueError:
            return '[地址已隐藏]'
    text = re.sub(r'https?://[^\s<>"\']+', safe_url, text)
    text = re.sub(r'(?i)\bBearer\s+[^\s,"\']+', 'Bearer [已隐藏]', text)
    return re.sub(
        r'(?i)\b(key|token|secret|password|passwd|authorization|cookie|api[_-]?key)\b'
        r'[\s"\']*[:=]\s*["\']?[^\s,;"\']+', r'\1=[已隐藏]', text)[:2000]


def emit(message, task_id=None):
    task_id = task_id or active_task_id()
    if not task_id or not str(message).strip():
        return
    try:
        with cache_store.connection(write=True) as con:
            con.execute('INSERT INTO task_events(task_id,at,message) VALUES(?,?,?)',
                        (task_id, time.time(), redact(message).strip()))
    except Exception:
        # Diagnostic storage must never turn a successful fetch into a failure.
        pass


@dataclass
class _StepTiming:
    elapsed: float = 0.0
    last_elapsed: float = 0.0
    calls: int = 0
    failures: int = 0
    redirects: int | None = None
    status_codes: set[int] = field(default_factory=set)
    network_ms: dict[str, float] = field(default_factory=dict)

    def add_network_time(self, label, start, end):
        if isinstance(start, (int, float)) and isinstance(end, (int, float)) and 0 <= start <= end:
            self.network_ms[label] = self.network_ms.get(label, 0.0) + end - start

    def describe(self, name):
        count = f' ×{self.calls}' if self.calls > 1 else ''
        details = [f'异常 {self.failures} 次'] if self.failures else []
        if self.status_codes:
            details.append(f"HTTP {','.join(map(str, sorted(self.status_codes)))}")
        if self.redirects is not None:
            details.append(f'重定向 {self.redirects} 次')
        details.extend(f'{key} {value:.0f}ms' for key, value in self.network_ms.items())
        suffix = f"（{'，'.join(details)}）" if details else ''
        return f'{name} {self.elapsed:.2f} 秒{count}{suffix}'


@contextmanager
def timed_operation(operation):
    """Emit one summary for an operation, including stages that raised."""
    if _current_timing.get() is not None:
        yield
        return
    steps = {}
    token = _current_timing.set(steps)
    started = time.perf_counter()
    try:
        yield
    finally:
        _current_timing.reset(token)
        if steps:
            elapsed = time.perf_counter() - started
            phases = '；'.join(step.describe(name) for name, step in steps.items())
            operation = ' '.join(operation.split())
            message = redact(f'{TIMING_PREFIX}{operation}｜总计 {elapsed:.2f} 秒｜{phases}')
            if not isinstance(sys.stderr, TaskStream):
                emit(message)
            print(message, file=sys.stderr)


@contextmanager
def phase(name):
    steps = _current_timing.get()
    if steps is None:
        yield
        return
    if name not in steps:
        steps[name] = _StepTiming()
    step = steps[name]
    started = time.perf_counter()
    try:
        yield
    except Exception:
        step.failures += 1
        raise
    finally:
        step.last_elapsed = time.perf_counter() - started
        step.elapsed += step.last_elapsed
        step.calls += 1


def _record_slow_navigation(page, response, step, timing):
    first_request = response.request
    redirects = 0
    while redirects < 20:
        previous = first_request.redirected_from
        if previous is None:
            break
        first_request = previous
        redirects += 1
    step.redirects = (step.redirects or 0) + redirects
    if redirects:
        step.add_network_time('重定向耗时', first_request.timing.get('startTime'), timing.get('startTime'))
    step.add_network_time('主文档', 0, timing.get('responseEnd'))

    document = page.evaluate("""() => {
        const nav = performance.getEntriesByType('navigation')[0];
        return nav ? {url: nav.name, response_end: nav.responseEnd,
                      dom_ready: nav.domContentLoadedEventStart} : null;
    }""")
    if isinstance(document, dict) and document.get('url') == response.url:
        step.add_network_time('文档后到 DOM 就绪', document.get('response_end'), document.get('dom_ready'))


def navigate(page, url, name, *, timeout, **navigation_options):
    """Measure navigation and the final document's available network counters."""
    with phase(name):
        response = page.goto(url, wait_until='domcontentloaded', timeout=timeout, **navigation_options)
    steps = _current_timing.get()
    if steps is None or response is None:
        return response
    step = steps[name]
    try:
        if isinstance(response.status, int):
            step.status_codes.add(response.status)
        timing = response.request.timing
        if not isinstance(timing, dict):
            return response
        for label, start, end in (
            ('DNS', 'domainLookupStart', 'domainLookupEnd'),
            ('连接', 'connectStart', 'connectEnd'),
            ('首字节', 'requestStart', 'responseStart'),
            ('下载', 'responseStart', 'responseEnd'),
        ):
            step.add_network_time(label, timing.get(start), timing.get(end))
        if step.last_elapsed >= SLOW_NAVIGATION_SEC:
            _record_slow_navigation(page, response, step, timing)
    except Exception:  # Diagnostics should never fail a navigation.
        pass
    return response


def forward_timings(stderr):
    if active_task_id() or not stderr:
        return
    if isinstance(stderr, bytes):
        stderr = stderr.decode('utf-8', errors='replace')
    for line in stderr.splitlines():
        if line.startswith(TIMING_PREFIX):
            print(redact(line), file=sys.stderr)


def events(task_id, limit=100):
    with cache_store.connection() as con:
        rows = con.execute(
            'SELECT id,at,message FROM task_events WHERE task_id=? ORDER BY id DESC LIMIT ?',
            (task_id, limit)).fetchall()
    return [{**dict(row), 'message': redact(row['message'])} for row in reversed(rows)]


class TaskStream:
    """Tee stderr inside the scraper process, preserving its stdout JSON."""
    def __init__(self, target, task_id):
        self.target = target
        self.task_id = task_id
        self.pending = ''

    def write(self, value):
        self.target.write(value)
        self.pending += value
        while '\n' in self.pending:
            line, self.pending = self.pending.split('\n', 1)
            emit(line, self.task_id)
        return len(value)

    def flush(self):
        self.target.flush()
        if self.pending:
            emit(self.pending, self.task_id)
            self.pending = ''

    def __getattr__(self, name):
        return getattr(self.target, name)


def run_cli(entry):
    current = active_task_id()
    if not current:
        return entry()
    stream = TaskStream(sys.stderr, current)
    with redirect_stderr(stream):
        try:
            return entry()
        finally:
            stream.flush()
