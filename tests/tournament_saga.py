"""Exercise game preparation against loopback HTTP adapters and a real Tournament process."""

from contextlib import closing
from datetime import datetime, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import secrets
import sqlite3
import sys
import tempfile
import threading
import time
import uuid

sys.dont_write_bytecode = True
from tournament_http import expect, launch, stop


class IntegrationProbe(ThreadingHTTPServer):
    def __init__(self, outgoing):
        super().__init__(("127.0.0.1", 0), ProbeHandler)
        self.outgoing = outgoing
        self.lock = threading.Lock()
        self.received = []
        self.resources = {}
        self.failed_reserve = False
        self.results_started = threading.Event()
        self.release_results = threading.Event()

    def accept(self, peer, message):
        kind = message["type"]
        attempt = message["data"].get("attemptId") if isinstance(message["data"], dict) else None
        with self.lock:
            status = 202
            if kind == "ReserveScoreboard" and not self.failed_reserve:
                self.failed_reserve = True
                status = 503
            elif kind in ("ReserveScoreboard", "ReserveForms"):
                self.resources.setdefault((peer, attempt), "Reserved")
            elif kind in ("ReleaseScoreboard", "ReleaseForms"):
                self.resources[peer, attempt] = "Released"
            elif kind in ("GameStartedForScores", "GameStartedForForms"):
                if self.resources.get((peer, attempt)) != "Reserved":
                    status = 409
                else:
                    self.resources[peer, attempt] = "Activated"

            self.received.append((peer, status, message))
            return status

    def messages(self, kind, attempt_id=None, accepted=True):
        with self.lock:
            return [
                message for _, status, message in self.received
                if message["type"] == kind and (not accepted or status == 202)
                and (attempt_id is None or message["data"].get("attemptId") == attempt_id)
            ]


class ProbeHandler(BaseHTTPRequestHandler):
    def do_POST(self):
        peer = self.path.removeprefix("/")
        if peer not in self.server.outgoing or self.headers.get("Authorization") != f"Bearer {self.server.outgoing[peer]}":
            self.send_error(401)
            return
        message = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        if getattr(self.server, "hold_results", False) and peer == "results" and message["type"] == "TournamentStartedForResults":
            self.server.results_started.set()
            self.server.release_results.wait(10)
        self.send_response(self.server.accept(peer, message))
        self.end_headers()

    def log_message(self, *_):
        pass


def wait_for(get, condition, label):
    for _ in range(60):
        value = get()
        if condition(value):
            return value
        time.sleep(0.25)
    raise AssertionError(f"Timed out waiting for {label}. Last value: {value!r}")


def tournament_environment(scratch, probe, replies, tokens):
    environment = {
        key: value for key, value in os.environ.items()
        if not key.lower().startswith(("tournamentauth__", "tournamentintegration__"))
    }
    environment.update({
        "ConnectionStrings__Tournament": f"Data Source={scratch / 'tournament.db'}",
        "TournamentIntegration__PreparationTimeoutSeconds": "5",
        "Demo__Enabled": "false",
    })
    for actor, token in tokens.items():
        key = f"TournamentAuth__Actors__{actor}"
        environment[f"{key}__Role"] = "Organizer" if actor == "owner" else "Captain"
        environment[f"{key}__Token"] = token
    for peer, token in probe.outgoing.items():
        key = f"TournamentIntegration__Peers__{peer}"
        environment[f"{key}__Endpoint"] = f"http://127.0.0.1:{probe.server_port}/{peer}"
        environment[f"{key}__OutgoingToken"] = token
        if peer in replies:
            environment[f"{key}__ReplyToken"] = replies[peer]

    return environment


def exercise(dotnet, assembly, scratch, probe, replies):
    tokens = {name: secrets.token_hex(32) for name in ("owner", "captain-a", "captain-b")}
    probe.hold_results = True
    environment = tournament_environment(scratch, probe, replies, tokens)
    cup = "/tournaments/cup"
    first_game = cup + "/games/g1"
    owner = tokens["owner"]
    process = None
    log_path = scratch / "saga.log"
    try:
        with log_path.open("wb") as log:
            process, base = launch(dotnet, assembly, scratch, environment, log)
            tournament = {
                "id": "cup", "name": "Saga Cup", "starts": "2027-01-01T10:00:00Z",
                "ends": "2027-01-01T14:00:00Z", "regulation": "Tournament rules",
                "jury": ["jury-a", "jury-b"], "senior": "jury-b",
            }
            expect(base, 201, "POST", "/tournaments", token=owner, key="create", body=tournament)
            for index in (1, 2):
                game = {
                    "id": f"g{index}", "type": "Algebra", "solutionSeconds": 90, "appealSeconds": 120,
                    "modifiers": {"normal": 1},
                    "tasks": [{"id": "task", "statement": "Private question", "reference": "Private answer",
                               "correct": 10, "incorrect": 0}],
                }
                expect(base, 200, "PUT", f"{cup}/games/g{index}", token=owner, key=f"configure-{index}",
                       revision=index, body=game)
            expect(base, 200, "POST", cup + "/publish", token=owner, key="publish", revision=3)
            for index, suffix in enumerate(("a", "b"), start=4):
                actor = f"captain-{suffix}"
                team = {"id": suffix, "name": f"Team {suffix}", "captain": actor,
                        "members": [actor, f"{suffix}1", f"{suffix}2", f"{suffix}3"]}
                expect(base, 200, "POST", cup + "/teams", token=tokens[actor], key=f"register-{suffix}",
                       revision=index, body=team)
            expect(base, 200, "POST", cup + "/start", token=owner, key="tournament-start", revision=6)

            def state():
                return expect(base, 200, "GET", first_game + "/preparation", token=owner)

            def revision():
                return expect(base, 200, "GET", cup, token=owner)["revision"]

            def start(key):
                current_revision = revision()
                started = expect(base, 200, "POST", first_game + "/start", token=owner, key=key, revision=current_revision)
                assert expect(base, 200, "POST", first_game + "/start", token=owner, key=key,
                              revision=current_revision) == started
                return state()["attemptId"]

            def delivery(kind, attempt_id):
                return wait_for(lambda: probe.messages(kind, attempt_id), bool, kind)[0]

            def reply(kind, peer, attempt_id, *, wrong_token=False, event=None, status=202):
                if event is None:
                    event = {
                        "id": uuid.uuid4().hex, "version": 1, "type": kind, "producer": peer,
                        "tournamentId": "cup", "gameId": "g1", "correlationId": "cup",
                        "causationId": None, "occurredAt": datetime.now(timezone.utc).isoformat(),
                        "data": {"attemptId": attempt_id},
                    }
                expect(base, status, "POST", "/internal/events", token=replies["scores" if wrong_token else peer],
                       body=event)
                return event

            def finish_compensation(attempt_id):
                delivery("ReleaseScoreboard", attempt_id)
                delivery("ReleaseForms", attempt_id)
                reply("ScoreboardReleased", "scores", attempt_id)
                assert state()["status"] == "Compensating" and state()["scoreboardReleased"]
                expect(base, 409, "POST", first_game + "/start", token=owner, key="while-compensating",
                       revision=revision(), code="game_preparation_in_progress")
                reply("FormsReleased", "forms", attempt_id)
                assert state()["status"] == "Compensated"
                assert probe.resources["scores", attempt_id] == probe.resources["forms", attempt_id] == "Released"

            expect(base, 401, "GET", first_game + "/preparation")
            expect(base, 409, "POST", cup + "/games/g2/start", token=owner, key="wrong-game",
                   revision=revision(), code="previous_game_not_completed_or_wrong_order")

            with closing(sqlite3.connect(scratch / "tournament.db")) as db, db:
                db.execute("UPDATE tasks SET Correct = '1000000001' WHERE GameId = 'g1'")
            before_guard = revision()
            expect(base, 409, "POST", first_game + "/start", token=owner, key="legacy-scoring",
                   revision=before_guard, code="incompatible_game_scoring")
            assert state()["attemptId"] is None and revision() == before_guard
            assert not probe.messages("ReserveScoreboard", accepted=False)
            with closing(sqlite3.connect(scratch / "tournament.db")) as db, db:
                db.execute("UPDATE tasks SET Correct = '10' WHERE GameId = 'g1'")

            assert probe.results_started.wait(5), "Results did not receive tournament start"
            deadline = time.monotonic() + 4
            rejected = start("rejected")
            reserve = delivery("ReserveScoreboard", rejected)
            attempts = probe.messages("ReserveScoreboard", rejected, accepted=False)
            assert len(attempts) >= 2 and attempts[0]["id"] == reserve["id"]
            assert reserve["version"] == 2 and reserve["data"]["teamIds"] == ["a", "b"]
            score_reply = reply("ScoreboardReserved", "scores", rejected)
            reply("ScoreboardReserved", "scores", rejected, event=score_reply)
            reply("ScoreboardReserved", "scores", rejected,
                  event={**score_reply, "data": {"attemptId": uuid.uuid4().hex}}, status=409)
            forms = delivery("ReserveForms", rejected)
            assert time.monotonic() < deadline, "Scores or Forms waited for the Results HTTP timeout"
            probe.release_results.set()
            assert forms["version"] == 2 and forms["data"]["formTypes"] == ["normal"]
            assert "reference" not in json.dumps(forms)
            reply("FormsPreparationRejected", "forms", rejected, wrong_token=True, status=401)
            assert state()["phase"] == "Forms"
            reply("FormsPreparationRejected", "forms", rejected)
            assert state()["failure"] == "forms_preparation_rejected"
            reply("FormsReserved", "forms", rejected)
            assert state()["status"] == "Compensating"
            finish_compensation(rejected)

            expired = start("expired")
            delivery("ReserveScoreboard", expired)
            reply("ScoreboardReserved", "scores", expired)
            delivery("ReserveForms", expired)
            assert state()["phase"] == "Forms"
            stop(process)
            process, base = launch(dotnet, assembly, scratch, environment, log)
            restored = wait_for(state, lambda item: item["status"] == "Compensating", "timeout after restart")
            assert restored["attemptId"] == expired and restored["failure"] == "preparation_timeout"
            finish_compensation(expired)

            legacy_attempt = start("legacy-attempt")
            delivery("ReserveScoreboard", legacy_attempt)
            reply("ScoreboardReserved", "scores", legacy_attempt)
            delivery("ReserveForms", legacy_attempt)
            with closing(sqlite3.connect(scratch / "tournament.db")) as db, db:
                db.execute("UPDATE form_modifiers SET Value = '1000000001' WHERE GameId = 'g1'")
            reply("FormsReserved", "forms", legacy_attempt)
            assert state()["failure"] == "incompatible_game_scoring"
            assert state()["gameStatus"] == "Configured"
            finish_compensation(legacy_attempt)
            with closing(sqlite3.connect(scratch / "tournament.db")) as db, db:
                db.execute("UPDATE form_modifiers SET Value = '1' WHERE GameId = 'g1'")

            completed = start("complete")
            assert len({rejected, expired, completed}) == 3
            delivery("ReserveScoreboard", completed)
            reply("FormsReserved", "forms", expired)
            assert state()["phase"] == "Scoreboard"
            reply("ScoreboardReserved", "scores", completed)
            delivery("ReserveForms", completed)
            with closing(sqlite3.connect(scratch / "tournament.db")) as db, db:
                db.execute("CREATE TRIGGER reject_game_started BEFORE INSERT ON outbox "
                           "WHEN json_extract(NEW.Data, '$.type') LIKE 'GameStartedFor%' "
                           "BEGIN SELECT RAISE(ABORT, 'test write failure'); END")
            confirmation = reply("FormsReserved", "forms", completed, status=500)
            assert state()["phase"] == "Forms" and state()["gameStatus"] == "Configured"
            with closing(sqlite3.connect(scratch / "tournament.db")) as db, db:
                db.execute("DROP TRIGGER reject_game_started")
            reply("FormsReserved", "forms", completed, event=confirmation)
            started = state()
            assert started["status"] == "Succeeded" and started["gameStatus"] == "Running"
            solutions = datetime.fromisoformat(started["solutionsDue"])
            appeals = datetime.fromisoformat(started["appealsDue"])
            assert (appeals - solutions).total_seconds() == 30
            scores = delivery("GameStartedForScores", completed)
            provider = delivery("GameStartedForForms", completed)
            results = delivery("GameStartedForResults", None)
            assert "reference" not in json.dumps(scores)
            assert len({scores["id"], provider["id"], results["id"]}) == 3
            assert scores["causationId"] == provider["causationId"] == results["causationId"]
            assert probe.resources["scores", completed] == probe.resources["forms", completed] == "Activated"
            assert len(probe.messages("GameStartedForScores")) == 1
            expect(base, 409, "POST", cup + "/games/g2/start", token=owner, key="next-too-early",
                   revision=revision(), code="previous_game_not_completed_or_wrong_order")
    except Exception:
        if log_path.exists():
            print(log_path.read_text(errors="replace")[-14000:], file=sys.stderr)
        raise
    finally:
        stop(process)


if __name__ == "__main__":
    dll = Path(sys.argv[1] if len(sys.argv) > 1 else "src/Tournament/bin/Debug/net10.0/Tournament.dll").resolve()
    if not dll.is_file():
        raise SystemExit(f"Build Tournament first. Assembly not found: {dll}")
    peer_tokens = {peer: secrets.token_hex(32) for peer in ("scores", "forms", "results")}
    reply_tokens = {peer: secrets.token_hex(32) for peer in ("scores", "forms")}
    with IntegrationProbe(peer_tokens) as probe, tempfile.TemporaryDirectory(prefix="tournament-saga-") as directory:
        server = threading.Thread(target=probe.serve_forever, daemon=True)
        server.start()
        try:
            exercise(os.environ.get("DOTNET_HOST_PATH", "dotnet"), dll, Path(directory), probe, reply_tokens)
        finally:
            probe.shutdown()
            server.join()
    print("Tournament Saga passed: retry, compensation, restart timeout, stale replies and game start.")