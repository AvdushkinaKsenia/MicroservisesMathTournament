"""Run the Tournament HTTP lifecycle against a real process and SQLite database."""

import concurrent.futures
from contextlib import closing
import json
import os
from pathlib import Path
import secrets
import socket
import sqlite3
import subprocess
import sys
import tempfile
import time
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen


def request(base, method, path, *, token=None, key=None, revision=None, body=None):
    headers = {"Accept": "application/json"}
    if token:
        headers["Authorization"] = f"Bearer {token}"
    if key:
        headers["Idempotency-Key"] = key
    if revision is not None:
        headers["If-Match"] = f'"{revision}"'
    if body is not None:
        headers["Content-Type"] = "application/json"
    data = body if isinstance(body, bytes) else json.dumps(body).encode() if body is not None else None
    try:
        response = urlopen(Request(base + path, data=data, method=method, headers=headers), timeout=10)
    except HTTPError as error:
        response = error
    with response:
        payload = response.read()
        return response.status, json.loads(payload) if payload else None


def expect(base, status, method, path, *, code=None, **options):
    actual, body = request(base, method, path, **options)
    assert actual == status, (method, path, status, actual, body)
    if code:
        assert body == {"code": code}, body
    return body


def launch(dotnet, assembly, scratch, environment, log):
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        port = listener.getsockname()[1]
    base = f"http://127.0.0.1:{port}"
    process = subprocess.Popen(
        [dotnet, str(assembly), "--urls", base], cwd=scratch, env=environment,
        stdout=log, stderr=subprocess.STDOUT,
    )
    for _ in range(120):
        if process.poll() is not None:
            break
        try:
            if request(base, "GET", "/health")[0] == 200:
                return process, base
        except (URLError, TimeoutError):
            pass
        time.sleep(0.25)
    stop(process)
    raise RuntimeError("Tournament did not start.")


def stop(process):
    if process is not None and process.poll() is None:
        process.kill()
        process.wait(timeout=15)


def db_state(database):
    with closing(sqlite3.connect(database)) as db, db:
        return (
            db.execute("SELECT Status, Revision FROM tournaments WHERE Id = 'cup'").fetchone(),
            db.execute("SELECT Destination, Data FROM outbox ORDER BY Destination").fetchall(),
            db.execute("SELECT StatusCode, Response FROM command_receipts WHERE [Key] = 'start'").fetchall(),
        )


def check_game_limits(base, owner, tournament, game):
    """Use a separate draft so rejected writes and exact revisions can be checked."""
    limit = 2 * 1024 * 1024
    path = "/tournaments/limits"
    expect(base, 201, "POST", "/tournaments", token=owner, key="limits",
           body={**tournament, "id": "limits"})
    game_id = "g" * 64
    route = path + "/games/" + game_id
    maximum = {**game, "id": game_id, "type": "И" * 120,
               "modifiers": {f"m{i:063}": 1000000 for i in range(16)},
               "tasks": [{"id": f"t{i:063}", "statement": "Я" * 4096, "reference": "Ю" * 4096,
                          "correct": 1000000, "incorrect": -1000000} for i in range(32)]}
    raw = json.dumps(maximum, ensure_ascii=False).encode("utf-8")
    escaped = json.dumps(maximum, ensure_ascii=True).encode("ascii")
    assert 128 * 1024 < len(raw) < len(escaped) < limit
    for revision, payload in enumerate((raw, escaped, escaped.ljust(limit)), 1):
        saved = expect(base, 200, "PUT", route, token=owner, key=f"max-{revision}",
                       revision=revision, body=payload)
        assert saved["revision"] == revision + 1
        draft = expect(base, 200, "GET", path, token=owner)
        assert draft["games"][0]["config"] == maximum
    expect(base, 413, "PUT", route, token=owner, key="oversize", revision=4,
           body=escaped.ljust(limit + 1))
    expect(base, 413, "PATCH", path, token=owner, key="ordinary-limit", revision=4,
           body=b'{"name":"Changed"}'.ljust(128 * 1024 + 1))
    for field in ("statement", "reference"):
        tasks = [*maximum["tasks"]]
        tasks[0] = {**tasks[0], field: "Я" * 4097}
        expect(base, 400, "PUT", route, token=owner, key="long-" + field, revision=4,
               body={**maximum, "tasks": tasks}, code="invalid_game")
    expect(base, 400, "PUT", route, token=owner, key="too-many", revision=4,
           body={**maximum, "tasks": maximum["tasks"] + [game["tasks"][0]]}, code="invalid_game")
    assert expect(base, 200, "GET", path, token=owner) == draft
    print(f"PASS: game JSON UTF-8 {len(raw)}, escaped {len(escaped)}, {limit} accepted, +1 rejected")


def exercise(assembly, dotnet, scratch):
    tokens = {name: secrets.token_hex(32) for name in ("owner", "other", "captain-a", "captain-b", "captain-c")}
    database = scratch / "tournament.db"
    environment = {key: value for key, value in os.environ.items()
                   if not key.lower().startswith("tournamentauth__")}
    environment.update({"ConnectionStrings__Tournament": f"Data Source={database}", "Demo__Enabled": "false"})
    for actor, token in tokens.items():
        key = f"TournamentAuth__Actors__{actor}"
        environment[f"{key}__Role"] = "Captain" if actor.startswith("captain") else "Organizer"
        environment[f"{key}__Token"] = token

    log_path = scratch / "server.log"
    process = None
    try:
        with log_path.open("wb") as log:
            process, base = launch(dotnet, assembly, scratch, environment, log)
            with urlopen(base, timeout=10) as page:
                assert 'text/html' in page.headers["Content-Type"]
                assert '/app.js' in page.read().decode()
            for asset in ("/app.js", "/ui.js", "/forms.js", "/styles.css"):
                with urlopen(base + asset, timeout=10) as response:
                    assert response.status == 200 and response.read()
            expect(base, 401, "GET", "/session")
            expect(base, 401, "GET", "/session", token=secrets.token_hex(32))
            assert expect(base, 200, "GET", "/session", token=tokens["owner"]) == {
                "id": "owner", "role": "Organizer"}
            assert expect(base, 200, "GET", "/session", token=tokens["captain-a"]) == {
                "id": "captain-a", "role": "Captain"}

            tournament = {
                "id": "cup", "name": "Math Cup", "starts": "2027-01-01T10:00:00Z",
                "ends": "2027-01-01T14:00:00Z", "regulation": "Original rules",
                "jury": ["jury-a", "jury-b"], "senior": "jury-b", "teamSize": 4,
            }
            owner = tokens["owner"]
            other = tokens["other"]
            cup = "/tournaments/cup"
            expect(base, 401, "POST", "/tournaments", body=tournament, key="unauthorized")
            expect(base, 201, "POST", "/tournaments", token=other, key="hidden",
                   body={**tournament, "id": "hidden"})
            created = expect(base, 201, "POST", "/tournaments", token=owner, key="create", body=tournament)
            assert created == {"id": "cup", "status": "Draft", "revision": 1}
            assert expect(base, 200, "GET", "/tournaments") == []
            assert [item["id"] for item in expect(base, 200, "GET", "/tournaments", token=owner)] == ["cup"]
            expect(base, 404, "GET", cup, token=other, code="not_published")
            expect(base, 428, "POST", cup + "/publish", token=owner, key="missing-revision",
                   code="if_match_revision_required")
            expect(base, 409, "POST", cup + "/publish", token=owner, key="early-publish", revision=1,
                   code="not_ready_to_publish")

            game = {
                "id": "g1", "type": "Algebra", "solutionSeconds": 90, "appealSeconds": 120,
                "modifiers": {"normal": 1, "double": 2},
                "tasks": [{"id": "task", "statement": "Private question", "reference": "Private answer",
                           "correct": 10, "incorrect": 0}],
            }
            check_game_limits(base, owner, tournament, game)
            game_path = cup + "/games/g1"
            expect(base, 200, "PUT", game_path, token=owner, key="game", revision=1, body=game)
            revised_game = {**game, "tasks": [{**game["tasks"][0], "correct": 11},
                                              {**game["tasks"][0], "id": "second"}]}
            expect(base, 200, "PUT", game_path, token=owner, key="edit-game", revision=2, body=revised_game)
            expect(base, 200, "PUT", game_path, token=owner, key="trim-game", revision=3, body=game)
            expect(base, 200, "PUT", cup + "/games/g2", token=owner, key="game2", revision=4,
                   body={**game, "id": "g2"})
            expect(base, 200, "DELETE", cup + "/games/g2", token=owner, key="delete-game2", revision=5)
            expect(base, 200, "POST", cup + "/publish", token=owner, key="publish", revision=6)
            expect(base, 403, "PATCH", cup, token=other, key="other-change", revision=7, body={"name": "Other"},
                   code="organizer_required")
            expect(base, 200, "PATCH", cup, token=owner, key="change-rules", revision=7,
                   body={"regulation": "Updated rules", "jury": ["jury-b", "jury-c"], "senior": "jury-c"})
            public = expect(base, 200, "GET", cup)
            private = expect(base, 200, "GET", cup, token=owner)
            assert public["regulation"] == "Updated rules" and public["revision"] == 8
            assert public["games"] == [{
                "id": "g1", "type": "Algebra", "status": "Configured",
                "preparationStatus": None, "solutionsDue": None, "appealsDue": None,
                "solutionsClosed": False, "appealsClosed": False}]
            assert "jury" not in public and "organizer" not in public
            assert sorted(private["jury"]) == ["jury-b", "jury-c"]
            assert private["games"][0]["config"]["tasks"] == game["tasks"]

            team_a = {"id": "a", "name": "Team A", "captain": "captain-a",
                      "members": ["captain-a", "p1", "p2", "p3"]}
            team_b = {"id": "b", "name": "Team B", "captain": "captain-b",
                      "members": ["captain-b", "p4", "p5", "p6"]}
            teams_path = cup + "/teams"
            expect(base, 403, "POST", teams_path, token=owner, key="wrong-role", revision=8, body=team_a)
            expect(base, 403, "POST", teams_path, token=tokens["captain-b"], key="wrong-captain",
                   revision=8, body=team_a, code="captain_required")
            expect(base, 400, "POST", teams_path, token=tokens["captain-a"], key="bad-members",
                   revision=8, body={**team_a, "members": ["captain-a", "p1", "p1", "p3"]},
                   code="exactly_four_distinct_members")
            expect(base, 409, "POST", cup + "/start", token=owner, key="early-start", revision=8,
                   code="two_teams_and_games_required")

            def register_a():
                return expect(base, 200, "POST", teams_path, token=tokens["captain-a"],
                              key="a", revision=8, body=team_a)

            with concurrent.futures.ThreadPoolExecutor(max_workers=2) as pool:
                results = list(pool.map(lambda _: register_a(), range(2)))
            assert results == [{"id": "cup", "status": "Registration", "revision": 9}] * 2
            expect(base, 409, "POST", teams_path, token=tokens["captain-a"], key="a",
                   revision=8, body={**team_a, "name": "Changed"}, code="idempotency_key_reused")
            expect(base, 409, "POST", teams_path, token=tokens["captain-b"], key="stale",
                   revision=8, body=team_b, code="revision_conflict")
            expect(base, 409, "POST", teams_path, token=tokens["captain-b"], key="overlap", revision=9,
                   body={**team_b, "members": ["captain-b", "p1", "p5", "p6"]},
                   code="team_or_member_already_registered")
            expect(base, 200, "POST", teams_path, token=tokens["captain-b"], key="b", revision=9, body=team_b)
            teams = expect(base, 200, "GET", teams_path)
            assert sorted(teams, key=lambda team: team["id"]) == [
                {"id": "a", "name": "Team A"}, {"id": "b", "name": "Team B"}]

            path = teams_path + "/a"
            edit = {**team_a, "captain": "captain-c", "members": ["captain-c", "p1", "p2", "p3"],
                    "name": "New Team"}
            expect(base, 403, "PUT", path, token=other, key="forbidden", revision=10, body=edit)
            expect(base, 409, "PUT", path, token=owner, key="name", revision=10,
                   body={**edit, "name": "team b"}, code="team_name_taken")
            expect(base, 409, "PUT", path, token=owner, key="occupied", revision=10,
                   body={**edit, "members": ["captain-c", "p4", "p2", "p3"]},
                   code="team_or_member_already_registered")
            for _ in range(2):
                assert expect(base, 200, "PUT", path, token=owner, key="edit", revision=10, body=edit)["revision"] == 11
            expect(base, 409, "POST", cup + "/start", token=owner, key="old", revision=10,
                   code="revision_conflict")
            assert {"id": "a", "name": "New Team"} in expect(base, 200, "GET", teams_path)
            assert "captain-c" not in json.dumps(expect(base, 200, "GET", cup))
            with closing(sqlite3.connect(database)) as db:
                assert db.execute("SELECT Renamed,CaptainChanged,RosterChanged FROM team_edits").fetchall() == [(1,1,1)]
            expect(base, 200, "GET", "/health/live")
            expect(base, 200, "GET", "/health/ready")
            expect(base, 401, "GET", "/metrics")
            with closing(sqlite3.connect(database)) as db, db:
                db.execute("CREATE TRIGGER reject_outbox BEFORE INSERT ON outbox "
                           "BEGIN SELECT RAISE(ABORT, 'test write failure'); END")
            expect(base, 500, "POST", cup + "/start", token=owner, key="start", revision=11,
                   code="internal_error")
            assert db_state(database) == (("Registration", 11), [], [])
            with closing(sqlite3.connect(database)) as db, db:
                db.execute("DROP TRIGGER reject_outbox")
            started = expect(base, 200, "POST", cup + "/start", token=owner, key="start", revision=11)
            assert started == {"id": "cup", "status": "Running", "revision": 12}
            expect(base, 503, "POST", cup + "/games/g1/start", token=owner, key="no-preparation-peers",
                   revision=12, code="game_preparation_peers_required")
            expect(base, 409, "PATCH", cup, token=owner, key="locked", revision=12,
                   body={"regulation": "Too late"}, code="tournament_already_started")

            expect(base, 409, "PUT", path, token=owner, key="late", revision=12, body=edit, code="registration_closed")
            state = db_state(database)
            assert state[0] == ("Running", 12)
            assert len(state[2]) == 1 and json.loads(state[2][0][1]) == started
            assert [destination for destination, _ in state[1]] == ["results", "scores"]
            results_event, scores_event = [json.loads(data) for _, data in state[1]]
            assert all("captain-c" not in payload and "New Team" in payload for _, payload in state[1])
            assert results_event["type"] == "TournamentStartedForResults"
            assert scores_event["type"] == "TournamentStartedForScores"
            assert results_event["id"] != scores_event["id"]
            assert results_event["causationId"] == scores_event["causationId"]
            assert scores_event["data"]["seniorJuryId"] == "jury-c"
            assert results_event["data"]["gameIds"] == ["g1"]
            assert all("members" not in team for team in scores_event["data"]["teams"])

            stop(process)
            process, base = launch(dotnet, assembly, scratch, environment, log)
            assert expect(base, 200, "POST", cup + "/start", token=owner, key="start", revision=11) == started
            assert db_state(database) == state
            assert expect(base, 200, "GET", cup)["revision"] == 12
            document = expect(base, 200, "GET", "/openapi/v1.json")
            assert set(document["paths"]["/tournaments/{id}"]) == {"get", "patch"}
            assert "post" in document["paths"]["/tournaments/{id}/start"]
    except Exception:
        if log_path.exists():
            print(log_path.read_text(errors="replace")[-20000:], file=sys.stderr)
        raise
    finally:
        stop(process)


if __name__ == "__main__":
    dll = Path(sys.argv[1] if len(sys.argv) > 1 else "src/Tournament/bin/Debug/net10.0/Tournament.dll").resolve()
    if not dll.is_file():
        raise SystemExit(f"Build Tournament first. Assembly not found: {dll}")
    with tempfile.TemporaryDirectory(prefix="tournament-http-") as directory:
        exercise(dll, os.environ.get("DOTNET_HOST_PATH", "dotnet"), Path(directory))
    print("Tournament HTTP lifecycle, permissions, rollback and restart passed.")