"""Process-level fixtures for Scores. Other roles are represented by HTTP peers."""
import contextlib
import datetime as dt
import http.client
import json
import os
from pathlib import Path
import secrets
import socket
import sqlite3
import subprocess
import tempfile
import threading
import time
import urllib.error
import urllib.request
import uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

ROOT = Path(__file__).resolve().parents[2]


def utc(delta=0):
    return (dt.datetime.now(dt.timezone.utc) + dt.timedelta(seconds=delta)).isoformat()


def event(kind, data, game="g1", tournament="cup", producer="tournament", version=1, cause=None):
    return dict(id=uuid.uuid4().hex, version=version, type=kind, producer=producer,
                tournamentId=tournament, gameId=game, occurredAt=utc(),
                correlationId=tournament, causationId=cause, data=data)


def wait(condition, seconds=15):
    until = time.monotonic() + seconds
    while time.monotonic() < until:
        if result := condition():
            return result
        time.sleep(0.05)
    raise AssertionError("Timed out waiting for expected Scores state")


class Peer(ThreadingHTTPServer):
    def __init__(self):
        super().__init__(("127.0.0.1", 0), Handler)
        self.messages = []
        self.failure = {}
        self.response_gates = {}
        self.payloads = {}
        self.forward = None
        self.lock = threading.Lock()
        self.token = ""
        self.producer_tokens = {}
        self.blocked_producers = set()
        threading.Thread(target=self.serve_forever, daemon=True).start()

    def received(self, **fields):
        with self.lock:
            return [(body, status) for body, status in self.messages
                    if all(body.get(k) == v for k, v in fields.items())]

    @contextlib.contextmanager
    def withhold_success_responses(self, path):
        release = threading.Event()
        with self.lock:
            self.response_gates[path] = release
        try:
            yield
        finally:
            with self.lock:
                del self.response_gates[path]
            release.set()

    def handle_error(self, request, client_address):
        import sys
        if not isinstance(sys.exc_info()[1], ConnectionResetError):
            super().handle_error(request, client_address)


class Handler(BaseHTTPRequestHandler):
    def do_POST(self):
        payload = self.rfile.read(int(self.headers["Content-Length"]))
        content = json.loads(payload)
        with self.server.lock:
            failures = self.server.failure.get(self.path, [])
            status = failures.pop(0) if failures else 202
            if content.get("producer") in self.server.blocked_producers:
                status = 503
            token = self.server.producer_tokens.get(content.get("producer"), self.server.token)
            if self.headers.get("Authorization") != "Bearer " + token:
                status = 403
            gate = self.server.response_gates.get(self.path) if status == 202 else None
            if gate is not None:
                status = None
        if status == 202 and self.server.forward:
            status = self.server.forward(self.path, payload)
        with self.server.lock:
            self.server.messages.append((content, status))
            self.server.payloads[content["id"]] = payload
        if gate is not None:
            gate.wait(timeout=10)
        if status is None:
            self.close_connection = True
            return
        self.send_response(status)
        self.end_headers()

    def log_message(self, *_):
        pass


class Host:
    def __init__(self, path, peer):
        self.db = Path(path) / "scores.db"
        self.log = Path(path) / "host.log"
        self.file = None
        self.peer = peer
        self.tokens = {role: secrets.token_urlsafe(32)
                       for role in ("tournament", "team", "checking", "results", "operator", "scores", "simulator-context")}
        self.peer.token = self.tokens["scores"]
        self.process = None
        with socket.socket() as test_socket:
            test_socket.bind(("127.0.0.1", 0))
            self.port = test_socket.getsockname()[1]
        self.url = f"http://127.0.0.1:{self.port}"

    def start(self, tournament_url=None, results_url=None, simulator_context=False):
        env = os.environ.copy()
        env.update({
            "Urls": self.url,
            "Scores__Database": str(self.db),
            "Scores__ServiceToken": self.tokens["scores"],
            "Scores__OperatorToken": self.tokens["operator"],
            "Scores__MaxSseConnections": "4",
            "Scores__MaxSsePerTournament": "2",
            "Scores__TournamentEvents": tournament_url or f"http://127.0.0.1:{self.peer.server_port}/tournament",
            "Scores__ResultsEvents": results_url or f"http://127.0.0.1:{self.peer.server_port}/results",
        })
        for role in ("tournament", "team", "checking", "results"):
            env["Scores__ProducerTokens__" + role] = self.tokens[role]
        if simulator_context:
            env["Scores__SimulatorContextToken"] = self.tokens["simulator-context"]
        self.file = self.log.open("ab")
        dll = ROOT / "src/Scores.Host/bin/Debug/net10.0/Scores.Host.dll"
        self.process = subprocess.Popen(
            [os.environ.get("SCORES_DOTNET", "dotnet"), str(dll)],
            cwd=ROOT / "src/Scores.Host", env=env, stdout=self.file, stderr=subprocess.STDOUT,
            creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0)

        def healthy():
            if self.process.poll() is not None:
                raise RuntimeError(self.log.read_text(encoding="utf-8", errors="replace"))
            try:
                return self.request("/health")[0] == 200
            except (urllib.error.URLError, TimeoutError, OSError):
                return False
        try:
            wait(healthy)
        except AssertionError as error:
            raise RuntimeError(self.log.read_text(encoding="utf-8", errors="replace")) from error

    def stop(self):
        if self.process is not None:
            if self.process.poll() is None:
                self.process.kill()
            self.process.wait(timeout=10)
            self.process = None
        if self.file is not None:
            self.file.close()
            self.file = None

    def request(self, path, payload=None, role=None):
        headers = {"Content-Type": "application/json"}
        if role:
            headers["Authorization"] = "Bearer " + self.tokens.get(role, role)
        req = urllib.request.Request(self.url + path, headers=headers,
                                     data=None if payload is None else json.dumps(payload).encode())
        try:
            response = urllib.request.urlopen(req, timeout=5)
        except urllib.error.HTTPError as error:
            response = error
        with response:
            data = response.read()
            return response.status, json.loads(data) if data else None

    def send(self, message, role=None, status=202):
        actual, body = self.request("/internal/events", message, role or message["producer"])
        assert actual == status, (message["type"], actual, body)

    def query(self, sql, *args):
        with contextlib.closing(sqlite3.connect(self.db, timeout=4)) as db:
            return db.execute(sql, args).fetchall()

    def game(self, game="g1", tournament="cup"):
        scope = (tournament, game)
        attempt, solutions, appeals, ready = self.query(
            "select AttemptId, SolutionsClosed, AppealsClosed, Ready from games where TournamentId=? and GameId=?",
            *scope)[0]
        attempts = dict(self.query(
            "select AttemptId, Status from scoreboard_reservations where TournamentId=? and GameId=?", *scope))
        cells = {}
        for team, task, status, points in self.query(
                "select TeamId, TaskId, Status, Points from score_cells where TournamentId=? and GameId=?", *scope):
            cells.setdefault(team, {})[task] = dict(status=status, points=float(points))
        return dict(started=attempt, solutionsClosed=solutions, appealsClosed=appeals, ready=ready,
                    attempts={key: dict(status=value) for key, value in attempts.items()}, cells=cells)

    def stream(self, path):
        connection = http.client.HTTPConnection("127.0.0.1", self.port, timeout=5)
        connection.request("GET", path)
        return connection, connection.getresponse()

    def metrics(self, role=None):
        authorization = {"Authorization": "Bearer " + self.tokens[role]} if role else {}
        try:
            response = urllib.request.urlopen(urllib.request.Request(self.url + "/metrics", headers=authorization), timeout=10)
        except urllib.error.HTTPError as error:
            response = error
        with response:
            return response.status, response.read().decode()


@contextlib.contextmanager
def running(simulator_context=False):
    with tempfile.TemporaryDirectory(prefix="scores-check-") as directory:
        peer = Peer()
        host = Host(directory, peer)
        try:
            host.start(simulator_context=simulator_context)
            yield host, peer
        finally:
            host.stop()
            peer.shutdown()
            peer.server_close()


def tournament(games=("g1",), tournament_id="cup"):
    return event("TournamentStartedForScores",
                 dict(name="Cup", teams=[dict(id="a", name="Alpha"), dict(id="b", name="Beta")],
                      gameIds=list(games), juryIds=["judge"], seniorJuryId="senior"), game=None, tournament=tournament_id)


def reserve(attempt="attempt", game="g1", tournament_id="cup"):
    return event("ReserveScoreboard", dict(attemptId=attempt, deadline=utc(120),
                                          teamIds=["a", "b"], taskIds=["task", "other"]),
                 game=game, version=2, tournament=tournament_id)


def started(attempt="attempt", game="g1", tournament_id="cup"):
    return event("GameStartedForScores", dict(attemptId=attempt, solutionsDue=utc(60), appealsDue=utc(90),
                                             tasks=[dict(id="task", correct=7, incorrect=2),
                                                    dict(id="other", correct=3, incorrect=0)],
                                             modifiers=dict(normal=1, enhanced=2.5)), game=game,
                 tournament=tournament_id)
