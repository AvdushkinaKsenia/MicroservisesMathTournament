"""Check game identity, winner publication and the ScoresReady size over real HTTP."""

from concurrent.futures import ThreadPoolExecutor
from contextlib import closing
from datetime import datetime, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from threading import Event, Thread
import json
import os
from pathlib import Path
import secrets
import socket
import sqlite3
import subprocess
import tempfile
import time
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen
from urllib.parse import urlencode


NOW = datetime(2090, 5, 1, 10, tzinfo=timezone.utc).isoformat()
SOLUTIONS = datetime(2090, 5, 1, 11, tzinfo=timezone.utc).isoformat()
APPEALS = datetime(2090, 5, 1, 12, tzinfo=timezone.utc).isoformat()


def get(base, path):
    try:
        response = urlopen(base + path, timeout=5)
    except HTTPError as error:
        response = error
    with response:
        payload = response.read()
        return response.status, json.loads(payload) if payload else None


def wait_ready(process, base):
    until = time.monotonic() + 30
    while process.poll() is None and time.monotonic() < until:
        try:
            if get(base, "/health/ready")[0] == 200:
                return
        except (URLError, TimeoutError):
            pass
        time.sleep(0.2)
    raise RuntimeError("Results did not become ready")


def standings(base, tournament):
    status, body = get(base, f"/api/tournaments/{tournament}/standings")
    assert status == 200, (status, body)
    return body


class Recipient(BaseHTTPRequestHandler):
    recovered = Event()
    requests = []

    def do_POST(self):
        body = self.rfile.read(int(self.headers["Content-Length"]))
        status = 503 if self.path == "/tournament" and not self.recovered.is_set() else 202
        self.requests.append((self.path, body, status))
        self.send_response(status)
        self.end_headers()

    def log_message(self, *args):
        pass


def verify_delivery(base, database, restart, operator, cases):
    deadline = time.monotonic() + 35

    def wait_for(expected):
        with closing(sqlite3.connect(database)) as conn:
            while time.monotonic() < deadline:
                rows = conn.execute(
                    "SELECT d.EventId, d.Destination, d.Status FROM OutboxDeliveries d "
                    "JOIN OutboxMessages m ON m.Id = d.EventId "
                    "WHERE m.TournamentId = 'cup-restart' AND m.Type = 'WinnerDetermined' ORDER BY d.Destination"
                ).fetchall()
                if [row[2] for row in rows] == ["Published", expected]:
                    return rows[0][0]
                time.sleep(0.1)
        raise AssertionError(f"Delivery deadline exceeded waiting for Tournament {expected}, observed {rows}")

    event_id = wait_for("DeadLetter")
    before = standings(base, "cup-a")

    def legacy_schema():
        with closing(sqlite3.connect(database)) as conn, conn:
            for cup, bad, _, _ in cases:
                conn.execute("UPDATE Games SET SolutionsClosed=1, AppealsClosed=1 WHERE TournamentId=?", (cup,))
                conn.execute("UPDATE InboxMessages SET Status='Processed', LastError=NULL, ProcessedAtUtc=ReceivedAtUtc "
                             "WHERE Id=?", (bad,))
            conn.execute("ALTER TABLE OutboxDeliveries DROP COLUMN DestinationUrl")
            for table in ("GameWindows", "GameClosures", "TournamentTeams", "ScoresSnapshots"):
                conn.execute(f"DROP TABLE {table}")
            conn.execute("DELETE FROM __EFMigrationsHistory WHERE MigrationId LIKE '20261220%'")

    restart(legacy_schema)
    with closing(sqlite3.connect(database)) as conn:
        assert conn.execute("SELECT SourceEventId FROM GameClosures WHERE TournamentId='cup-restart' "
                            "AND WindowType='Solutions'").fetchone() == ("a" * 32,)
        for table, expected in (("TournamentTeams", 2), ("GameWindows", 2), ("GameClosures", 4), ("ScoresSnapshots", 2)):
            assert conn.execute(f"SELECT count(*) FROM {table} WHERE TournamentId='cup-a'").fetchone() == (expected,), table
        assert conn.execute("SELECT count(*) FROM ScoresSnapshots s JOIN Games g USING(TournamentId,GameId) "
                            "JOIN InboxMessages i ON i.Id=s.SourceEventId WHERE s.TournamentId='cup-a' "
                            "AND s.PayloadJson=g.ScoresSnapshotJson AND i.Type='ScoresReady'").fetchone() == (2,)
    assert standings(base, "cup-a") == before
    headers = {"Authorization": "Bearer " + operator}
    path = base + "/ops/outbox/"
    with urlopen(Request(path + "dead-letter", headers=headers), timeout=5) as response:
        items = [item for item in json.load(response)["items"] if item["id"] == event_id]
        assert [item["destination"] for item in items] == ["tournament"], items
    Recipient.recovered.set()
    with urlopen(Request(path + event_id + "/retry?destination=tournament",
                         headers=headers, method="POST"), timeout=5) as response:
        assert response.status == 202
    wait_for("Published")
    calls = [(path, body, status) for path, body, status in Recipient.requests if json.loads(body)["id"] == event_id]
    assert sorted((path, status) for path, _, status in calls) == [
        ("/scores", 202), ("/tournament", 202), ("/tournament", 503)]
    assert len({body for _, body, _ in calls}) == 1
    print("PASS: Scores receives immediately, only Tournament retries after 503, process restart and operator recovery.")


def exercise(base, tokens, database, restart, operator):
    next_id = 0

    def send(tournament, kind, game, data, producer="tournament", version=1, *, event_id=None, expected=202):
        nonlocal next_id
        if event_id is None:
            next_id += 1
            event_id = f"{next_id:032x}"
        event = {"id": event_id, "version": version, "type": kind, "producer": producer,
                 "tournamentId": tournament, "gameId": game, "occurredAt": NOW,
                 "correlationId": tournament, "causationId": None, "data": data}
        http = Request(base + "/internal/events", data=json.dumps(event).encode(),
                       headers={"Authorization": "Bearer " + tokens[producer],
                                "Content-Type": "application/json"})
        try:
            response = urlopen(http, timeout=10)
        except HTTPError as error:
            response = error
        with response:
            assert response.status == expected, (kind, response.status)
            body = json.load(response)
            if expected == 400:
                assert "version" in body["error"], body
            else:
                assert body["status"] == {202: "Pending", 200: "Duplicate", 409: "Quarantined"}[expected]
        return event["id"]

    def begin(tournament, teams, games):
        send(tournament, "TournamentStartedForResults", None, {
            "teams": [{"id": team, "name": team} for team in teams],
            "gameIds": games, "tiePolicy": "SharedCompetition"})

    def finish(tournament, game, teams, verdict_ids):
        send(tournament, "GameStartedForResults", game, {"solutionsDue": SOLUTIONS, "appealsDue": APPEALS})
        send(tournament, "ScoresReady", game, {"rows": [{"teamId": team, "score": len(teams) - i}
                                                       for i, team in enumerate(teams)],
                                             "appliedVerdicts": verdict_ids}, "scores", 2)
        send(tournament, "SolutionsClosed", game, SOLUTIONS)
        send(tournament, "AppealsClosed", game, APPEALS)

    def wait_game(tournament, game):
        path = f"/api/tournaments/{tournament}/games/{game}/results"
        until = time.monotonic() + 20
        while time.monotonic() < until:
            status, body = get(base, path)
            if status == 200:
                return body["results"]
            assert status in (404, 409), (status, body)
            time.sleep(0.2)
        raise AssertionError(f"Game results did not arrive for {tournament}/{game}")

    def inbox_state(event_id, ready):
        deadline = time.monotonic() + 15
        with closing(sqlite3.connect(database)) as connection:
            while time.monotonic() < deadline:
                row = connection.execute(
                    "SELECT Status, Attempts, NextAttemptAtUtc FROM InboxMessages WHERE Id = ?", (event_id,)
                ).fetchone()
                if row and ready(row):
                    return row
                time.sleep(0.1)
        raise AssertionError(f"Unexpected Inbox state for {event_id}: {row}")

    snapshot = {"rows": [{"teamId": "a", "score": 7}, {"teamId": "b", "score": 3}], "appliedVerdicts": ["v1", "v2"]}
    send("cup-restart", "ScoresReady", "g1", snapshot, "scores", "2", expected=400)
    duplicate_ids = send("cup-restart", "ScoresReady", "g1",
                         dict(snapshot, appliedVerdicts=["v1", "v1"]), "scores", 2)
    inbox_state(duplicate_ids, lambda row: row[0] == "Quarantined")
    pending = send("cup-restart", "ScoresReady", "g1", snapshot, "scores", 2)
    scheduled = inbox_state(pending, lambda row: row[0] == "Pending" and row[1] > 0)
    restart()
    inbox_state(pending, lambda row: row[0] == "Pending" and row[1] >= scheduled[1] and row[2] >= scheduled[2])

    seen = False
    for names, games, expected in [
        (["A", "B"], ["g1", "g2"], "Processed"),
        (["A", "B"], ["g1", "g2"], "Processed"),
        (["A", "changed"], ["g1", "g2"], "Quarantined"),
        (["A", "B"], ["g2", "g1"], "Quarantined"),
    ]:
        teams = [{"id": key, "name": name} for key, name in zip("ab", names)]
        event_id = send("cup-order", "TournamentStartedForResults", None, {
            "teams": teams if not seen else teams[::-1],
            "gameIds": games, "tiePolicy": "SharedCompetition"})
        inbox_state(event_id, lambda row: row[0] == expected)
        seen = True

    begin("cup-restart", ["a", "b"], ["g1"])
    send("cup-restart", "GameStartedForResults", "g1", {"solutionsDue": SOLUTIONS, "appealsDue": APPEALS})
    send("cup-restart", "SolutionsClosed", "g1", SOLUTIONS.replace("T", " "), event_id="a" * 32)
    send("cup-restart", "AppealsClosed", "g1", APPEALS)
    original = wait_game("cup-restart", "g1")
    for kind, data in [("GameStartedForResults", {"solutionsDue": NOW, "appealsDue": APPEALS}),
                       ("GameStartedForResults", {"solutionsDue": SOLUTIONS, "appealsDue": SOLUTIONS}),
                       ("SolutionsClosed", NOW), ("AppealsClosed", SOLUTIONS)]:
        inbox_state(send("cup-restart", kind, "g1", data), lambda row: row[0] == "Quarantined")
    inbox_state(send("cup-restart", "SolutionsClosed", "g1", SOLUTIONS), lambda row: row[0] == "Processed")
    equivalent = {"appliedVerdicts": ["v2", "v1"],
                  "rows": [{"score": 3.0, "teamId": "b"}, {"score": 7.0, "teamId": "a"}]}
    send("cup-restart", "ScoresReady", "g1", equivalent, "scores", 2, event_id=pending, expected=200)
    duplicate = send("cup-restart", "ScoresReady", "g1", equivalent, "scores", 2)
    inbox_state(duplicate, lambda row: row[0] == "Processed")
    conflicts = ({**equivalent, "appliedVerdicts": ["v2", "v3"]},
                 {**equivalent, "rows": [{"score": 4, "teamId": "b"}, {"score": 7, "teamId": "a"}]})

    def repeat_conflict(conflict):
        send("cup-restart", "ScoresReady", "g1", conflict, "scores", 2, event_id=pending, expected=409)

    with ThreadPoolExecutor(max_workers=8) as pool:
        list(pool.map(repeat_conflict, conflicts * 8))
    for conflict in conflicts:
        conflict_id = send("cup-restart", "ScoresReady", "g1", conflict, "scores", 2)
        inbox_state(conflict_id, lambda row: row[0] == "Quarantined")
    assert wait_game("cup-restart", "g1") == original
    with closing(sqlite3.connect(database)) as connection:
        assert connection.execute(
            "SELECT COUNT(*) FROM OutboxMessages WHERE TournamentId = 'cup-restart'"
        ).fetchone()[0] == 2
        assert connection.execute(
            "SELECT COUNT(*) FROM InboxMessages WHERE Id LIKE 'conflict-%'"
        ).fetchone()[0] == 2
    print("PASS: Results resumes pending Inbox after restart and distinguishes semantic replays from concurrent conflicts.")

    begin("cup-a", ["a", "b"], ["g1", "g2"])
    finish("cup-a", "g1", ["a", "b"], [])
    first = wait_game("cup-a", "g1")
    assert [row["teamId"] for row in first] == ["a", "b"]
    interim = standings(base, "cup-a")
    assert interim["status"] == "Active"
    assert [row["totalPoints"] for row in interim["standings"]] == [100, 98]
    assert not any(row["isWinner"] for row in interim["standings"])

    # A full game can contain 128 teams × 32 tasks and two verdicts per task.
    teams = ["b", "a", *(f"team-{i}" for i in range(126))]
    begin("cup-b", teams, ["g1"])
    finish("cup-b", "g1", teams, [f"{i:032x}" for i in range(1, 8193)])
    other = wait_game("cup-b", "g1")
    assert len(other) == 128 and [row["teamId"] for row in other[:2]] == ["b", "a"]
    assert wait_game("cup-a", "g1") == first
    assert standings(base, "cup-a") == interim

    finish("cup-a", "g2", ["a", "b"], [])
    wait_game("cup-a", "g2")
    final = standings(base, "cup-a")
    with closing(sqlite3.connect(database)) as connection:
        payload, = connection.execute(
            "SELECT PayloadJson FROM OutboxMessages WHERE TournamentId = 'cup-a' AND Type = 'WinnerDetermined'"
        ).fetchone()
        assert [(row["score"], row["place"], row["points"]) for row in json.loads(payload)["data"]] == [
            (200, 1, 100), (196, 2, 98)]
    assert final["status"] == "Completed"
    assert [(row["teamId"], row["totalPoints"], row["isWinner"]) for row in final["standings"]] == [
        ("a", 200, True), ("b", 196, False)]

    cases = []
    windows = {"SolutionsClosed": SOLUTIONS, "AppealsClosed": APPEALS}
    for kind, due in windows.items():
        cup = "legacy-" + kind.lower()
        begin(cup, ["a", "b"], ["g1"])
        send(cup, "GameStartedForResults", "g1", {"solutionsDue": SOLUTIONS, "appealsDue": APPEALS})
        for window, deadline in windows.items():
            if window == kind:
                bad = send(cup, window, "g1", NOW)
                inbox_state(bad, lambda row: row[0] == "Quarantined")
            else:
                inbox_state(send(cup, window, "g1", deadline), lambda row: row[0] == "Processed")
        cases.append((cup, bad, kind, due))

    verify_delivery(base, database, restart, operator, cases)
    restart()

    for cup, bad, kind, due in cases:
        inbox_state(
            bad,
            lambda row: row[0] == "Quarantined"
        )

        request = Request(
            base + "/ops/quarantine/?" + urlencode({
                "eventId": bad
            }),
            headers={
                "Authorization": "Bearer " + operator
            }
        )

        with urlopen(request, timeout=5) as response:
            quarantine = json.load(response)

        assert [
            item["id"] for item in quarantine["items"]
        ] == [bad], (cup, kind, quarantine)

    for cup, bad, kind, due in cases:
        inbox_state(bad, lambda row: row[0] == "Quarantined")
        ready = send(cup, "ScoresReady", "g1", snapshot, "scores", 2)
        inbox_state(ready, lambda row: row[0] == "Processed")
        with closing(sqlite3.connect(database)) as conn:
            flags = conn.execute("SELECT SolutionsClosed, AppealsClosed, Finalized FROM Games WHERE TournamentId=?",
                                 (cup,)).fetchone()
            assert flags == (kind != "SolutionsClosed", kind != "AppealsClosed", 0), flags
            assert not conn.execute("SELECT 1 FROM OutboxMessages WHERE TournamentId=?", (cup,)).fetchone()
        send(cup, kind, "g1", due)
        wait_game(cup, "g1")
    print("PASS: stale closure flags reconciled, only a confirmed deadline permits finalization")


if __name__ == "__main__":
    root = Path(__file__).resolve().parents[1]
    configuration = os.environ.get("RESULTS_TEST_CONFIGURATION", "Debug")
    dll = root / f"src/Results/bin/{configuration}/net10.0/Results.dll"
    tokens = {producer: secrets.token_hex(32) for producer in ("tournament", "scores")}
    with tempfile.TemporaryDirectory(prefix="results-http-") as directory:
        folder = Path(directory)
        with socket.socket() as listener:
            listener.bind(("127.0.0.1", 0))
            base = f"http://127.0.0.1:{listener.getsockname()[1]}"
        env = os.environ | {"Results__DatabasePath": str(folder / "results.db")}
        env.update({f"Results__ProducerTokens__{producer}": token for producer, token in tokens.items()})
        with ThreadingHTTPServer(("127.0.0.1", 0), Recipient) as server, tempfile.TemporaryFile(mode="w+b") as log:
            Thread(target=server.serve_forever, daemon=True).start()
            env["Results__Operator__ApiKey"] = secrets.token_hex(32)
            env["Results__Outbox__MaxAttempts"] = "1"
            for index, name in enumerate(("tournament", "scores")):
                prefix = f"Results__Outbox__Destinations__{index}__"
                env[prefix + "Name"] = name
                env[prefix + "Url"] = f"http://127.0.0.1:{server.server_port}/{name}"
                env[prefix + "EventTypes__0"] = "WinnerDetermined"

            def start():
                return subprocess.Popen([os.environ.get("DOTNET_HOST_PATH", "dotnet"), str(dll), "--urls", base],
                                        cwd=dll.parent, env=env, stdout=log, stderr=subprocess.STDOUT)

            def restart(offline=None):
                global process
                process.kill()
                process.wait(timeout=15)
                if offline:
                    offline()
                process = start()
                wait_ready(process, base)

            process = start()
            try:
                wait_ready(process, base)
                status, openapi = get(base, "/openapi/v1.json")
                assert status == 200 and {
                    "/internal/events",
                    "/ops/outbox/dead-letter",
                    "/ops/outbox/{eventId}/retry",
                    "/ops/quarantine/{eventId}/resolve",
                    "/api/tournaments/{tournamentId}/standings",
                } <= set(openapi["paths"])
                exercise(base, tokens, folder / "results.db", restart, env["Results__Operator__ApiKey"])
            except Exception:
                log.seek(0)
                print(log.read().decode(errors="replace")[-5000:])
                raise
            finally:
                server.shutdown()
                if process.poll() is None:
                    process.kill()
                process.wait(timeout=15)
    print("PASS: Results scopes g1 by tournament, accepts 8192 verdict IDs and publishes winners after the last game.")
