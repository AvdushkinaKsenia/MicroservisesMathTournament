"""Check the Results HTTP body limit on the boundary and just beyond it.

Sends ScoresReady v2 for 500 teams with 25 000 verdict IDs, a body of exactly
the configured limit, and a body one byte over it. The oversized request must
be rejected and nothing from it may reach the Inbox.
"""

from datetime import datetime, timezone
import json
import os
from pathlib import Path
import secrets
import socket
import sqlite3
import subprocess
import tempfile
import time
import uuid
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen

LIMIT = int(os.environ.get("RESULTS_BODY_LIMIT", "1572864"))
TEAMS = 500
VERDICTS = 25000
NOW = datetime(2090, 5, 1, 10, tzinfo=timezone.utc).isoformat()
SOLUTIONS = datetime(2090, 5, 1, 11, tzinfo=timezone.utc).isoformat()
APPEALS = datetime(2090, 5, 1, 12, tzinfo=timezone.utc).isoformat()


def encode(event):
    return json.dumps(event, separators=(",", ":"), ensure_ascii=False).encode("utf-8")


def event(tournament, kind, game, data, producer="tournament", version=1):
    return {"id": uuid.uuid4().hex, "version": version, "type": kind, "producer": producer,
            "tournamentId": tournament, "gameId": game, "occurredAt": NOW,
            "correlationId": tournament, "causationId": None, "data": data}


def scores_ready(tournament, game, teams, verdicts, pad):
    rows = [{"teamId": team, "score": TEAMS - i} for i, team in enumerate(teams)]
    ids = [uuid.uuid4().hex for _ in range(verdicts)] + ["x" * pad]
    return event(tournament, "ScoresReady", game,
                 {"rows": rows, "appliedVerdicts": ids}, "scores", 2)


def sized(tournament, game, teams, verdicts, size):
    base = len(encode(scores_ready(tournament, game, teams, verdicts, 1)))
    body = encode(scores_ready(tournament, game, teams, verdicts, size - base + 1))
    assert len(body) == size, (len(body), size)
    return body


def post(base, token, body):
    request = Request(base + "/internal/events", data=body, headers={
        "Authorization": "Bearer " + token, "Content-Type": "application/json"})
    try:
        with urlopen(request, timeout=120) as response:
            return response.status
    except HTTPError as error:
        error.read()
        return error.code
    except (URLError, ConnectionError, TimeoutError):
        # Сервер может закрыть соединение, пока клиент ещё передаёт тело.
        return None


def get_status(base, path):
    try:
        with urlopen(base + path, timeout=5) as response:
            return response.status
    except HTTPError as error:
        return error.code


def wait_ready(process, base):
    until = time.monotonic() + 30
    while process.poll() is None and time.monotonic() < until:
        try:
            if get_status(base, "/health/ready") == 200:
                return
        except (URLError, TimeoutError, ConnectionError):
            pass
        time.sleep(0.2)
    raise RuntimeError("Results did not become ready")


def count(database, sql):
    with sqlite3.connect(f"file:{database}?mode=ro", uri=True) as connection:
        return connection.execute(sql).fetchone()[0]


def wait_until(predicate, what, seconds=60):
    until = time.monotonic() + seconds
    while time.monotonic() < until:
        if predicate():
            return
        time.sleep(0.5)
    raise AssertionError("timeout waiting for " + what)


def main():
    root = Path(__file__).resolve().parents[1]
    configuration = os.environ.get("RESULTS_TEST_CONFIGURATION", "Debug")
    dll = root / f"src/Results/bin/{configuration}/net10.0/Results.dll"
    tokens = {name: secrets.token_hex(32) for name in ("tournament", "scores")}
    tournament, games = uuid.uuid4().hex, [uuid.uuid4().hex, uuid.uuid4().hex]
    teams = [uuid.uuid4().hex for _ in range(TEAMS)]

    with tempfile.TemporaryDirectory(prefix="results-limit-") as directory:
        database = Path(directory) / "results.db"
        with socket.socket() as listener:
            listener.bind(("127.0.0.1", 0))
            base = f"http://127.0.0.1:{listener.getsockname()[1]}"
        env = os.environ | {"Results__DatabasePath": str(database),
                            "Results__MaxRequestBodySizeBytes": str(LIMIT)}
        env.update({f"Results__ProducerTokens__{k}": v for k, v in tokens.items()})

        with tempfile.TemporaryFile(mode="w+b") as log:
            process = subprocess.Popen(
                [os.environ.get("DOTNET_HOST_PATH", "dotnet"), str(dll), "--urls", base],
                cwd=dll.parent, env=env, stdout=log, stderr=subprocess.STDOUT)
            try:
                wait_ready(process, base)
                send = lambda body, producer="tournament": post(base, tokens[producer], body)

                start = encode(event(tournament, "TournamentStartedForResults", None, {
                    "teams": [{"id": t, "name": t} for t in teams],
                    "gameIds": games, "tiePolicy": "SharedCompetition"}))
                assert send(start) == 202, "tournament start"
                for game in games:
                    body = encode(event(tournament, "GameStartedForResults", game,
                                        {"solutionsDue": SOLUTIONS, "appealsDue": APPEALS}))
                    assert send(body) == 202, "game start"

                natural = encode(scores_ready(tournament, games[0], teams, VERDICTS, 1))
                print(f"ScoresReady v2: {TEAMS} rows, {VERDICTS} verdict IDs = {len(natural)} bytes (limit {LIMIT})")
                assert len(natural) <= LIMIT, "25 000 IDs do not fit the configured limit"
                assert send(natural, "scores") == 202, "25 000 verdict IDs must be accepted"

                exact = sized(tournament, games[1], teams, VERDICTS, LIMIT)
                assert send(exact, "scores") == 202, "a body of exactly the limit must be accepted"

                stored = count(database, "SELECT COUNT(*) FROM InboxMessages WHERE Type = 'ScoresReady'")
                assert stored == 2, stored

                over = sized(tournament, games[0], teams, VERDICTS, LIMIT + 1)
                result = send(over, "scores")
                assert result in (413, None), f"oversized body must be rejected, got {result}"
                time.sleep(1)
                assert count(database, "SELECT COUNT(*) FROM InboxMessages WHERE Type = 'ScoresReady'") == stored, \
                    "rejected request left a partial record"

                wait_until(lambda: count(database, "SELECT COUNT(*) FROM ScoresSnapshots") == 2,
                           "accepted snapshots to be processed")
                print(f"PASS: exactly {LIMIT} bytes accepted, {LIMIT + 1} rejected ({result}), no partial write.")
            except Exception:
                log.seek(0)
                print(log.read().decode(errors="replace")[-5000:])
                raise
            finally:
                if process.poll() is None:
                    process.kill()
                process.wait(timeout=15)


if __name__ == "__main__":
    main()