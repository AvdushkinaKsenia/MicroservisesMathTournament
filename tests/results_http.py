"""Check game identity, winner publication and the ScoresReady size over real HTTP."""

from datetime import datetime, timezone
import json
import os
from pathlib import Path
import secrets
import socket
import subprocess
import tempfile
import time
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen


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


def exercise(base, tokens):
    next_id = 0

    def send(tournament, kind, game, data, producer="tournament", version=1):
        nonlocal next_id
        next_id += 1
        event = {"id": f"{next_id:032x}", "version": version, "type": kind, "producer": producer,
                 "tournamentId": tournament, "gameId": game, "occurredAt": NOW,
                 "correlationId": tournament, "causationId": None, "data": data}
        http = Request(base + "/internal/events", data=json.dumps(event).encode(),
                       headers={"Authorization": "Bearer " + tokens[producer],
                                "Content-Type": "application/json"})
        with urlopen(http, timeout=10) as response:
            assert response.status == 202, (kind, response.status)
            assert json.load(response)["status"] == "Pending", event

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
    assert final["status"] == "Completed"
    assert [(row["teamId"], row["totalPoints"], row["isWinner"]) for row in final["standings"]] == [
        ("a", 200, True), ("b", 196, False)]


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
        with tempfile.TemporaryFile(mode="w+b") as log:
            process = subprocess.Popen([os.environ.get("DOTNET_HOST_PATH", "dotnet"), str(dll), "--urls", base],
                                       cwd=dll.parent, env=env, stdout=log, stderr=subprocess.STDOUT)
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
                exercise(base, tokens)
            except Exception:
                log.seek(0)
                print(log.read().decode(errors="replace")[-5000:])
                raise
            finally:
                if process.poll() is None:
                    process.kill()
                process.wait(timeout=15)
    print("PASS: Results scopes g1 by tournament, accepts 8192 verdict IDs and publishes winners after the last game.")
