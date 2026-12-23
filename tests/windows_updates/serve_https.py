import functools
import http.server
from pathlib import Path
import shutil
import ssl
import sys


class TestFeedHandler(http.server.SimpleHTTPRequestHandler):
    def __init__(self, *args, directory, scenario_file=None, **kwargs):
        self.scenario_file = Path(scenario_file) if scenario_file else None
        super().__init__(*args, directory=directory, **kwargs)

    def do_GET(self):
        mode = self.scenario_file.read_text(encoding="ascii").strip() if self.scenario_file else ""
        name = self.path.removeprefix("/")
        if mode not in ("interrupted", "corrupt") or "/" in name or not name.endswith("-full.nupkg"):
            return super().do_GET()
        source = Path(self.directory) / name
        with source.open("rb") as package:
            self.send_response(200)
            self.send_header("Content-Length", str(source.stat().st_size))
            self.send_header("Connection", "close")
            self.end_headers()
            if mode == "interrupted":
                self.wfile.write(package.read(4096))
            else:
                first = package.read(1)
                self.wfile.write(bytes([first[0] ^ 1]))
                shutil.copyfileobj(package, self.wfile)


def serve(directory, certificate, key, scenario_file=None):
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    try:
        context.load_cert_chain(certificate, key)
    finally:
        Path(key).unlink()
    handler = functools.partial(TestFeedHandler, directory=directory, scenario_file=scenario_file)
    with http.server.ThreadingHTTPServer(("127.0.0.1", 0), handler) as server:
        server.socket = context.wrap_socket(server.socket, server_side=True)
        print(server.server_port, flush=True)
        server.serve_forever()


if __name__ == "__main__":
    serve(*sys.argv[1:])
