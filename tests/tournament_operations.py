"""Verify Tournament operator recovery and the Demo boundary with real HTTP processes."""

from datetime import datetime, timezone
import json
import os
from pathlib import Path
import secrets
import sys
import tempfile
import threading
import time
import uuid

sys.dont_write_bytecode = True
from tournament_http import expect, launch, stop
from tournament_results import configure, CUP
from tournament_saga import IntegrationProbe, ProbeHandler, tournament_environment, wait_for


DIAGNOSTICS = "/internal/diagnostics"
OUTBOX = "/internal/outbox"
FIXTURE = CUP + "/games/g1/fixture"


class OperatorProbe(IntegrationProbe):
    def __init__(self, outgoing):
        super().__init__(outgoing)
        self.RequestHandlerClass = FixtureHandler
        self.reject_scores_start = True
        self.failed_reserve = True
        self.fixture_attempts = set()

    def accept(self, peer, message):
        if self.reject_scores_start and message["type"] == "TournamentStartedForScores":
            with self.lock:
                self.received.append((peer, 400, message))
            return 400
        return super().accept(peer, message)

    def fixture(self, context):
        with self.lock:
            ownership = next((message for _, status, message in self.received
                              if status == 202 and message["type"] == "DemoTournamentOwnership"
                              and message["tournamentId"] == context["tournamentId"]), None)
            if ownership is None or ownership["data"]["organizerId"] != context["organizerId"]:
                return 404
            started = any(status == 202 and message["type"] == "GameStartedForSimulator"
                          and message["tournamentId"] == context["tournamentId"]
                          and message["gameId"] == context["gameId"]
                          and message["data"]["attemptId"] == context["attemptId"]
                          for _, status, message in self.received)
            if not started:
                return 409
            self.fixture_attempts.add((context["tournamentId"], context["gameId"], context["attemptId"]))
            return 202


class FixtureHandler(ProbeHandler):
    def do_POST(self):
        if self.path != "/fixture":
            return super().do_POST()
        if self.headers.get("Authorization") != f"Bearer {self.server.outgoing['forms']}":
            self.send_response(401)
        else:
            body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
            self.send_response(self.server.fixture(body))
        self.end_headers()


def exercise_operations(dotnet, assembly, scratch, probe, replies):
    tokens = {actor: secrets.token_hex(32) for actor in ("owner", "captain-a", "captain-b", "operator")}
    environment = tournament_environment(scratch, probe, replies, tokens)
    environment["TournamentAuth__Actors__operator__Role"] = "Operator"
    operator = tokens["operator"]
    owner = tokens["owner"]
    process = None
    with (scratch / "operations.log").open("wb") as log:
        process, base = launch(dotnet, assembly, scratch, environment, log)
        try:
            expect(base, 404, "POST", FIXTURE, token=owner)
            for _ in range(200):
                expect(base, 200, "GET", "/tournaments")
            expect(base, 429, "GET", "/tournaments")
            expect(base, 429, "GET", "/tournaments", token="invalid")
            expect(base, 200, "GET", "/tournaments", token=owner)
            expect(base, 404, "GET", CUP, token=owner)
            expect(base, 200, "GET", DIAGNOSTICS, token=operator)
            expect(base, 401, "GET", DIAGNOSTICS)
            expect(base, 403, "GET", DIAGNOSTICS, token=owner)
            expect(base, 403, "GET", OUTBOX + "/dead-letter", token=tokens["captain-a"])
            expect(base, 403, "POST", "/tournaments", token=operator, key="operator-create", body={})
            from urllib.request import Request, urlopen
            with urlopen(Request(base + "/metrics", headers={"Authorization": "Bearer " + operator}), timeout=5) as response:
                metrics = response.read().decode()
                assert "tournament_outbox_pending" in metrics and operator not in metrics
            assert expect(base, 200, "GET", "/session", token=operator)["role"] == "Operator"

            pause_path = OUTBOX + "/delivery/scores/pause"
            expect(base, 400, "POST", pause_path, token=operator, key="reason", body={"reason": " "},
                   code="operation_reason_required")
            expect(base, 202, "POST", pause_path, token=operator, key="pause", body={"reason": "Exercise queue recovery"})
            configure(base, tokens)
            wait_for(lambda: probe.messages("TournamentStartedForResults"), bool, "active Results destination")
            wait_for(lambda: expect(base, 200, "GET", DIAGNOSTICS, token=operator),
                     lambda view: view["outbox"]["sent"] == 1, "Results delivery status committed")
            assert not probe.messages("TournamentStartedForScores", accepted=False)

            stop(process)
            process, base = launch(dotnet, assembly, scratch, environment, log)
            diagnostics = expect(base, 200, "GET", DIAGNOSTICS, token=operator)
            assert diagnostics["pausedDestinations"] == ["scores"] and diagnostics["outbox"]["ready"] == 1
            assert not probe.messages("TournamentStartedForScores", accepted=False)
            expect(base, 202, "POST", OUTBOX + "/delivery/scores/resume", token=operator,
                   key="resume", body={"reason": "Allow Scores delivery"})
            dead_letters = wait_for(lambda: expect(base, 200, "GET", OUTBOX + "/dead-letter", token=operator),
                                    bool, "permanent response in dead letter")
            failed = dead_letters[0]
            assert failed["destination"] == "scores" and failed["lastError"] == "HTTP 400"
            assert set(failed) == {"id", "destination", "attempts", "lastError", "deadLetteredAt"}
            retry_path = f"{OUTBOX}/dead-letter/{failed['id']}/retry"
            expect(base, 403, "POST", retry_path, token=owner, key="retry", body={"reason": "Not authorized"})

            probe.reject_scores_start = False
            retry = {"reason": "Corrected Scores acceptance rule"}
            expect(base, 202, "POST", retry_path, token=operator, key="retry", body=retry)
            expect(base, 202, "POST", retry_path, token=operator, key="retry", body=retry)
            expect(base, 409, "POST", retry_path, token=operator, key="retry", body={"reason": "Different reason"},
                   code="idempotency_key_reused")
            delivered = wait_for(lambda: probe.messages("TournamentStartedForScores"), bool, "retried event delivered")
            assert delivered[0]["id"] == failed["id"]
            wait_for(lambda: expect(base, 200, "GET", DIAGNOSTICS, token=operator),
                     lambda view: view["outbox"]["sent"] == 2, "delivery status committed")

            stop(process)
            process, base = launch(dotnet, assembly, scratch, environment, log)
            assert expect(base, 200, "GET", OUTBOX + "/dead-letter", token=operator) == []
            audit = expect(base, 200, "GET", OUTBOX + "/operations", token=operator)
            assert [row["action"] for row in audit] == ["pause", "resume", "retry"]
            assert all(row["actor"] == "operator" and row["reason"] for row in audit)
            assert audit[-1]["target"] == failed["id"] and audit[-1]["previousError"] == "HTTP 400"
            expect(base, 202, "POST", retry_path, token=operator, key="retry", body=retry)
            assert expect(base, 200, "GET", OUTBOX + "/operations", token=operator) == audit
        except Exception:
            print((scratch / "operations.log").read_text(errors="replace")[-14000:], file=sys.stderr)
            raise
        finally:
            stop(process)


def exercise_demo(dotnet, assembly, scratch, probe, replies):
    tokens = {actor: secrets.token_hex(32) for actor in ("owner", "other", "captain-a", "captain-b")}
    environment = tournament_environment(scratch, probe, replies, tokens)
    environment.update({
        "Demo__Enabled": "true",
        "TournamentAuth__Actors__other__Role": "Organizer",
        "TournamentIntegration__Peers__forms__Producer": "simulator",
        "TournamentIntegration__Peers__forms__FixtureEndpoint": f"http://127.0.0.1:{probe.server_port}/fixture",
    })
    owner = tokens["owner"]
    process = None
    with (scratch / "demo.log").open("wb") as log:
        process, base = launch(dotnet, assembly, scratch, environment, log)
        try:
            configure(base, tokens, is_demo=True, windows=((60, 90), (60, 90)))
            expect(base, 404, "POST", FIXTURE, token=tokens["other"], code="demo_tournament_not_found")
            expect(base, 403, "POST", FIXTURE, token=tokens["captain-a"])
            expect(base, 409, "POST", FIXTURE, token=owner, code="game_not_open_for_fixture")
            expect(base, 201, "POST", "/tournaments", token=owner, key="normal-demo-mode", body={
                "id": "normal", "name": "Normal", "starts": "2027-01-01T10:00:00Z", "ends": "2027-01-01T14:00:00Z",
                "regulation": "Rules", "jury": ["jury-a", "jury-b"], "senior": "jury-b",
            })
            expect(base, 404, "POST", "/tournaments/normal/games/g1/fixture", token=owner,
                   code="demo_tournament_not_found")
            ownership = wait_for(lambda: probe.messages("DemoTournamentOwnership"), bool, "Simulator ownership event")
            assert ownership[0]["data"] == {"organizerId": "owner"}
            expect(base, 200, "POST", CUP + "/games/g1/start", token=owner, key="start-demo", revision=7)
            reserve = wait_for(lambda: probe.messages("ReserveScoreboard"), bool, "scoreboard reserve")[0]
            attempt = reserve["data"]["attemptId"]

            def confirm(producer, kind, token):
                expect(base, 202, "POST", "/internal/events", token=token, body={
                    "id": uuid.uuid4().hex, "version": 1, "type": kind, "producer": producer,
                    "tournamentId": "cup", "gameId": "g1", "correlationId": "cup", "causationId": None,
                    "occurredAt": datetime.now(timezone.utc).isoformat(), "data": {"attemptId": attempt},
                })

            confirm("scores", "ScoreboardReserved", replies["scores"])
            wait_for(lambda: probe.messages("ReserveForms", attempt), bool, "forms reserve")
            confirm("simulator", "FormsReserved", replies["forms"])
            wait_for(lambda: probe.messages("GameStartedForSimulator", attempt), bool, "Simulator game start")
            assert not probe.fixture_attempts
            expect(base, 202, "POST", FIXTURE, token=owner)
            expect(base, 202, "POST", FIXTURE, token=owner)
            assert probe.fixture_attempts == {("cup", "g1", attempt)}
        except Exception:
            print((scratch / "demo.log").read_text(errors="replace")[-14000:], file=sys.stderr)
            raise
        finally:
            stop(process)


if __name__ == "__main__":
    dll = Path(sys.argv[1] if len(sys.argv) > 1 else "src/Tournament/bin/Debug/net10.0/Tournament.dll").resolve()
    if not dll.is_file():
        raise SystemExit(f"Build Tournament first. Assembly not found: {dll}")
    for scenario in (exercise_operations, exercise_demo):
        outgoing = {peer: secrets.token_hex(32) for peer in ("scores", "forms", "results")}
        replies = {peer: secrets.token_hex(32) for peer in ("scores", "forms", "results")}
        with OperatorProbe(outgoing) as probe, tempfile.TemporaryDirectory(prefix="tournament-operations-") as directory:
            probe.reject_scores_start = scenario == exercise_operations
            worker = threading.Thread(target=probe.serve_forever, daemon=True)
            worker.start()
            try:
                scenario(os.environ.get("DOTNET_HOST_PATH", "dotnet"), dll, Path(directory), probe, replies)
            finally:
                probe.shutdown()
                worker.join()
    print("Tournament operations and Demo passed: authorization, durable pause, audited retry, and owner-only fixture.")