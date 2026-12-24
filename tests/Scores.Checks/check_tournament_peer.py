"""Run a real Tournament checkout with Scores and Simulator, using Results as an HTTP test peer."""
import json
import os
from pathlib import Path
import secrets
import sqlite3
from contextlib import closing
import subprocess
import tempfile
import urllib.error
import urllib.request

from check_simulator import Simulator, free_port
from score_harness import Host, Peer, event, wait


def request(base, method, path, *, token=None, key=None, revision=None, body=None):
    headers = {"Accept": "application/json"}
    if token:
        headers["Authorization"] = "Bearer " + token
    if key:
        headers["Idempotency-Key"] = key
    if revision is not None:
        headers["If-Match"] = f'"{revision}"'
    if body is not None:
        headers["Content-Type"] = "application/json"
    req = urllib.request.Request(base + path, method=method, headers=headers,
                                 data=json.dumps(body).encode() if body is not None else None)
    try:
        response = urllib.request.urlopen(req, timeout=5)
    except urllib.error.HTTPError as error:
        response = error
    with response:
        payload = response.read()
        return response.status, json.loads(payload) if payload else None


def main(first_points):
    dll = Path(os.environ["SCORES_TOURNAMENT_DLL"]).resolve()
    assert dll.is_file(), dll
    with tempfile.TemporaryDirectory(prefix="scores-real-tournament-") as directory:
        root = Path(directory)
        results = Peer()
        unused_forms = Peer()
        scores = Host(root, results)
        sim = Simulator(root, scores, unused_forms)
        actor = {key: secrets.token_urlsafe(32) for key in ("owner", "captain-a", "captain-b")}
        result_outgoing = secrets.token_urlsafe(32)
        results.producer_tokens["tournament"] = result_outgoing
        tour = f"http://127.0.0.1:{free_port()}"
        results_url = f"http://127.0.0.1:{results.server_port}/api/events"
        env = os.environ.copy()
        env.update({"ConnectionStrings__Tournament": "Data Source=" + str(root / "tournament.db"),
                    "Demo__Enabled": "true", "TournamentIntegration__PreparationTimeoutSeconds": "12"})
        for name, token in actor.items():
            env["TournamentAuth__Actors__" + name + "__Role"] = "Organizer" if name == "owner" else "Captain"
            env["TournamentAuth__Actors__" + name + "__Token"] = token
        for role, endpoint, outgoing, reply in (
            ("scores", scores.url + "/internal/events", scores.tokens["tournament"], scores.tokens["scores"]),
            ("forms", sim.url + "/internal/events", sim.tokens["tournament"], sim.tokens["scores"]),
            ("results", results_url, result_outgoing, scores.tokens["results"]),
        ):
            prefix = "TournamentIntegration__Peers__" + role + "__"
            env.update({prefix + "Endpoint": endpoint, prefix + "OutgoingToken": outgoing, prefix + "ReplyToken": reply})
        env["TournamentIntegration__Peers__forms__Producer"] = "simulator"
        env["TournamentIntegration__Peers__forms__FixtureEndpoint"] = sim.url + "/internal/fixtures"
        log_path = root / "tournament.log"
        process = None
        try:
            scores.start(tour + "/internal/events", results_url, simulator_context=True)
            sim.start(tournament_url=tour + "/internal/events")
            with log_path.open("wb") as log:
                process = subprocess.Popen([os.environ.get("SCORES_DOTNET", "dotnet"), str(dll), "--urls", tour],
                                           cwd=root, env=env, stdout=log, stderr=subprocess.STDOUT,
                                           creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0)

                def healthy():
                    if process.poll() is not None:
                        raise RuntimeError(log_path.read_text(encoding="utf-8", errors="replace"))
                    try:
                        return request(tour, "GET", "/health")[0] == 200
                    except (urllib.error.URLError, OSError):
                        return False
                wait(healthy)

                cup = "/tournaments/cup"
                owner = actor["owner"]
                board = "/tournaments/cup/scoreboard"

                def cmd(method, path, key, revision=None, body=None, token=owner):
                    status, payload = request(tour, method, path, token=token, key=key, revision=revision, body=body)
                    assert status == (201 if key == "create" else 200), (method, path, status, payload)
                    return payload["revision"]

                def state():
                    status, payload = request(tour, "GET", cup, token=owner)
                    assert status == 200
                    return payload

                revision = cmd("POST", "/tournaments", "create", body=dict(
                    id="cup", name="Compatibility Cup", starts="2032-05-01T10:00:00Z", ends="2032-05-01T18:00:00Z",
                    regulation="SharedCompetition", jury=["east_02", "chair-17", "west_41"], senior="chair-17", isDemo=True))
                for number in (1, 2):
                    game_id = f"g{number}"
                    revision = cmd("PUT", f"{cup}/games/{game_id}", "configure-" + game_id, revision, dict(
                        id=game_id, type="Math", solutionSeconds=4, appealSeconds=6, modifiers={"normal": 1},
                        tasks=[dict(id="task", statement="Private", reference="Answer", correct=7, incorrect=2)]))
                revision = cmd("POST", cup + "/publish", "publish", revision)
                for team in ("a", "b"):
                    captain = "captain-" + team
                    revision = cmd("POST", cup + "/teams", "register-" + team, revision,
                                   dict(id=team, name="Team " + team, captain=captain,
                                        members=[captain, team + "1", team + "2", team + "3"]), actor[captain])
                cmd("POST", cup + "/start", "start-tournament", revision)

                for number in (1, 2):
                    game_id = f"g{number}"
                    path = f"{cup}/games/{game_id}"
                    if number == 1:
                        with results.lock:
                            results.blocked_producers.update(("scores", "tournament"))
                    cmd("POST", path + "/start", "start-" + game_id, state()["revision"])

                    def fixture():
                        status, payload = request(tour, "POST", path + "/fixture", token=owner)
                        assert status in (202, 403, 409), (status, payload)
                        return status == 202

                    wait(fixture, seconds=10)
                    assert request(tour, "POST", path + "/fixture", token=owner)[0] == 202
                    if number == 1:
                        delayed = wait(lambda: results.received(type="ScoresReady", gameId=game_id))
                        assert delayed[0][1] == 503
                        current = state()
                        assert current["games"][0]["solutionsClosed"] and current["games"][0]["appealsClosed"]
                        public_status, visible = scores.request(board)
                        assert public_status == 200 and visible["games"][0]["status"] == "Scored"
                        assert visible["games"][0]["rows"][0]["score"] == 7 and not visible["complete"]
                        blocked = request(tour, "POST", cup + "/games/g2/start", token=owner,
                                          key="wait-for-final", revision=current["revision"])
                        assert blocked[0] == 409, blocked
                        with results.lock:
                            results.blocked_producers.clear()
                    received = wait(lambda: [entry for entry in results.received(type="ScoresReady", gameId=game_id)
                                             if entry[1] == 202])
                    if number == 1:
                        assert received[0][0] == delayed[0][0]
                    assert received[0][0]["data"]["rows"] == [dict(teamId="a", score=7), dict(teamId="b", score=2)]
                    assert len(received[0][0]["data"]["appliedVerdicts"]) == (4 if number == 1 else 2)
                    result = event("GameFinalized",
                                   [dict(teamId="a", score=7, place=1, points=100),
                                    dict(teamId="b", score=2, place=2, points=98)],
                                   game=game_id, producer="results", cause=received[0][0]["id"])
                    for places, points, reason in [
                        ((1, 2), (99, 98), "official_game_points_mismatch"),
                        ((2, 1), (98, 100), "official_place_mismatch"),
                        ((1, 1), (100, 100), "official_place_mismatch"),
                    ]:
                        invalid = event("GameFinalized",
                                        [dict(row, place=place, points=value)
                                         for row, place, value in zip(result["data"], places, points)],
                                        game=game_id, producer="results", cause=received[0][0]["id"])
                        scores.send(invalid)
                        code, error = request(tour, "POST", "/internal/events", token=scores.tokens["results"], body=invalid)
                        assert code == 409 and error["code"] == reason, (code, error)
                        assert scores.query("select status, reason from inbox where id=?", invalid["id"]) == [
                            ("Quarantine", reason)]
                        assert state()["games"][number - 1]["status"] != "Completed"
                        assert scores.request(board)[1]["games"][number - 1]["status"] == "Scored"
                    scores.send(result)
                    assert request(tour, "POST", "/internal/events", token=scores.tokens["results"], body=result)[0] == 202
                    wait(lambda: state()["games"][number - 1]["status"] == "Completed")
                def publish(points, expected, totals=(200, 196), code="official_winner_points_mismatch", places=(1, 2)):
                    winners = event("WinnerDetermined",
                                    [dict(teamId="a", score=totals[0], place=places[0], points=points[0]),
                                     dict(teamId="b", score=totals[1], place=places[1], points=points[1])],
                                    game=None, producer="results")
                    scores.send(winners)
                    status, body = request(tour, "POST", "/internal/events", token=scores.tokens["results"], body=winners)
                    assert status == expected, (status, body)
                    if expected == 409:
                        assert body["code"] == code
                        assert scores.query("select status, reason from inbox where id=?", winners["id"]) == [
                            ("Quarantine", body["code"])]
                        assert state()["status"] == "Running" and not scores.request(board)[1]["complete"]
                    else:
                        assert scores.query("select status from inbox where id=?", winners["id"]) == [("Applied",)]

                for invalid in [(200, 98), (100, 196), (99, 98)]:
                    publish(invalid, 409)
                publish((100, 98), 409, (201, 195), "official_total_mismatch")
                publish((201, 195), 409, (201, 195), "official_total_mismatch")
                publish((98, 100), 409, code="official_place_mismatch", places=(2, 1))
                publish((200, 196), 409, code="official_place_mismatch", places=(2, 1))
                publish((100, 100), 409, code="official_place_mismatch", places=(1, 1))
                publish(first_points, 202)
                with closing(sqlite3.connect(root / "tournament.db")) as db:
                    payload, = db.execute("SELECT Payload FROM tournament_outcomes WHERE GameKey=''").fetchone()
                    assert [row["points"] for row in json.loads(payload)] == [100, 98]
                publish((100, 98) if first_points == (200, 196) else (200, 196), 202)
                wait(lambda: state()["status"] == "Completed")
                public = wait(lambda: (data if data.get("complete") else None)
                              if (data := scores.request(board)[1]) else None)
                assert [row["score"] for row in public["standings"]] == [200, 196]
                assert public["winnerTeamIds"] == ["a"]
                assert [row["points"] for row in public["standings"]] == [100, 98]
        except Exception:
            if log_path.is_file():
                print(log_path.read_text(encoding="utf-8", errors="replace")[-6000:])
            raise
        finally:
            if process and process.poll() is None:
                process.kill()
                process.wait(timeout=15)
            sim.stop()
            scores.stop()
            for peer in (results, unused_forms):
                peer.shutdown()
                peer.server_close()
    print("PASS: real Tournament, Scores and Simulator, temporary Results outage and two complete games at 200:196")


if __name__ == "__main__":
    main((200, 196))
    main((100, 98))
