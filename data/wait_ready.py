"""Verify that the local Web launcher is about to open this project's backend."""
import argparse
import http.client
import json
import socket
import sys
import time

from console_runtime import API_VERSION, INSTANCE_ID

PORT = 8277


def listening(port: int = PORT) -> bool:
    with socket.socket() as connection:
        connection.settimeout(0.6)
        try:
            return connection.connect_ex(('127.0.0.1', port)) == 0
        except OSError:
            return False


def http_ok(timeout: float = 1.5, port: int = PORT) -> bool:
    connection = http.client.HTTPConnection('127.0.0.1', port, timeout=timeout)
    try:
        connection.request('GET', '/api/runtime')
        response = connection.getresponse()
        if response.status != 200:
            return False
        data = response.read(8193)
        if len(data) > 8192:
            return False
        state = json.loads(data)
        return (isinstance(state, dict) and state.get('ok') is True
                and state.get('instance_id') == INSTANCE_ID and state.get('api_version') == API_VERSION
                and type(state.get('pid')) is int and state['pid'] > 0)
    except (OSError, ValueError, http.client.HTTPException):
        return False
    finally:
        connection.close()


def wait(timeout: float, interval: float = 0.5) -> bool:
    deadline = time.monotonic() + timeout
    while (remaining := deadline - time.monotonic()) > 0:
        if http_ok(timeout=min(1.5, remaining)):
            return True
        time.sleep(max(0, min(interval, deadline - time.monotonic())))
    return False


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument('--timeout', type=float, default=20)
    parser.add_argument('--probe', action='store_true', help='Check if a service is listening')
    args = parser.parse_args()

    if args.probe:
        found = listening()
        print('LISTENING' if found else 'FREE')
        return 0 if found else 3

    ready = wait(args.timeout)
    print('READY' if ready else f'Could not verify this project on port {PORT}.')
    return 0 if ready else 3


if __name__ == '__main__':
    sys.exit(main())
