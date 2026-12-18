"""Regression for a live SSE connection that never supplies the requested snapshot."""
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import threading
import time
import unittest
from urllib.request import urlopen

from scenario import Stand


class StreamHandler(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_GET(self):
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.end_headers()
        try:
            if self.path == "/updates":
                self.wfile.write(b'data: {"version":1,"score":0}\n\n')
                self.wfile.write(b'data: {"version":2,"score":0}\n\n')
                self.wfile.write(b'data: {"version":3,"score":7}\n\n')
                self.wfile.flush()
                return
            while not self.server.stopping.wait(0.01):
                self.wfile.write(b": heartbeat\n\n")
                self.wfile.flush()
        except OSError:
            pass


class DeadlineTests(unittest.TestCase):
    def setUp(self):
        self.server = ThreadingHTTPServer(("127.0.0.1", 0), StreamHandler)
        self.server.stopping = threading.Event()
        self.thread = threading.Thread(target=self.server.serve_forever)
        self.thread.start()
        self.url = f"http://127.0.0.1:{self.server.server_port}"

    def tearDown(self):
        self.server.stopping.set()
        self.server.shutdown()
        self.thread.join()
        self.server.server_close()

    def test_heartbeats_do_not_extend_the_deadline(self):
        with urlopen(self.url + "/heartbeats", timeout=5) as stream:
            start = time.monotonic()
            with self.assertRaisesRegex(AssertionError, r"SSE snapshot not received within"):
                Stand.next_snapshot(stream, timeout=0.15)
            self.assertLess(time.monotonic() - start, 2)

    def test_predicate_accepts_only_the_expected_snapshot(self):
        with urlopen(self.url + "/updates", timeout=5) as stream:
            result = Stand.next_snapshot(stream, version=1, predicate=lambda data: data["score"] == 7)
            self.assertEqual(result["version"], 3)


if __name__ == "__main__":
    unittest.main()
