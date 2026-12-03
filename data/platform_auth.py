"""Shared authentication failure and saved-session version for platform tasks."""

AUTH_REQUIRED = 'auth_required'


class AuthenticationRequired(RuntimeError):
    """The platform requires a renewed authenticated session."""


def session_version(path):
    """Identify a saved session by file metadata without reading its credentials."""
    try:
        state = path.stat()
    except OSError:
        return 'missing'
    return f'{state.st_mtime_ns}:{state.st_size}:{state.st_ino}'
