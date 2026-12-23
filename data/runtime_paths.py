"""Application files and per-user state shared by the backend and its child processes."""
import os
from pathlib import Path
import sys

PROGRAM_DIR = Path(__file__).resolve().parent
_state = os.environ.get("HOMEWORK_USER_DATA")
INSTALLED = bool(_state)
USER_DATA = Path(_state).resolve() if INSTALLED else PROGRAM_DIR
CHILD_FLAGS = ['-B', '-X', 'utf8'] if INSTALLED else []
PYTHON_COMMAND = [sys.executable, *CHILD_FLAGS]


def prepare_user_data():
    """Only the installed instance may create its separate data directory."""
    if INSTALLED:
        USER_DATA.mkdir(parents=True, exist_ok=True)
