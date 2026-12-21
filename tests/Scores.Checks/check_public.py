import json
from contextlib import closing

from score_harness import event, reserve, running, started, tournament, wait

BOARD = "/tournaments/cup/scoreboard"
STREAM = BOARD + "/stream"


def snapshot(stream):
    version = None
    while line := stream.readline().decode().strip("\r\n"):
        if line.startswith("id: "):
            version = int(line[4:])
        if line.startswith("data: "):
            data = json.loads(line[6:])
            assert data["version"] == version
            assert stream.readline() == b"\n"
            return data
    raise AssertionError("Expected complete SSE snapshot")


def play(host, peer, game, first_stream=None):
    attempt = "attempt-" + game
    host.send(reserve(attempt, game))
    start = started(attempt, game)
    host.send(start)
    if first_stream:
        initial = snapshot(first_stream)
        assert initial == host.request(BOARD)[1]
        assert initial["games"][0]["rows"][0]["tasks"][0]["status"] == "NotSubmitted"

    anon = "solution-" + game
    host.send(event("SolutionBound", dict(anonymousId=anon, teamId="a", taskId="task", formType="enhanced"), game,
                    producer="team"))
    correct = event("VerdictRecorded", dict(anonymousId=anon, revision=1, outcome="Correct", juryId="judge",
                                            authority="Jury"), game, producer="checking")
    host.send(correct)
    if first_stream:
        revised = snapshot(first_stream)
        assert revised == host.request(BOARD)[1]
        assert revised["version"] > initial["version"]
        assert revised["games"][0]["rows"][0]["score"] == 17.5
        assert revised["games"][0]["rows"][0]["tasks"][0]["status"] == "Correct"
    host.send(event("SolutionsClosed", start["data"]["solutionsDue"], game))
    host.send(event("AppealsClosed", start["data"]["appealsDue"], game))
    host.send(event("TeamSealed", dict(anonymousIds=[anon]), game, producer="team"))
    host.send(event("ChecksSealed", dict(verdictEventIds=[correct["id"]]), game, producer="checking"))
    wait(lambda: peer.received(gameId=game, type="ScoresReady"))


def official(game):
    return event("GameFinalized",
                 [dict(teamId="a", score=17.5, place=1, points=100), dict(teamId="b", score=0, place=2, points=98)],
                 game, producer="results")


def open_available_slot(host):
    connection, response = host.stream(STREAM)
    if response.status == 200:
        return connection, response
    with closing(connection), response:
        assert response.status == 429
    return None


with running() as (host, peer):
    host.send(tournament(games=("g1", "g2")))
    for game in ("g1", "g2"):
        play(host, peer, game)
        host.send(official(game))
    for first, second in [(99, 98), (200, 98), (100, 196), (100, 98)]:
        winner = event("WinnerDetermined",
                       [dict(teamId="a", score=200, place=1, points=first),
                        dict(teamId="b", score=196, place=2, points=second)], game=None, producer="results")
        host.send(winner)
        board = host.request(BOARD)[1]
        if (first, second) == (100, 98):
            assert board["complete"] and board["winnerTeamIds"] == ["a"]
        else:
            assert not board["complete"] and board["standings"] is None
            assert host.query("select status, reason from inbox where id=?", winner["id"]) == [
                ("Quarantine", "official_winner_points_mismatch")]
    print("PASS: invalid and mixed winner points rejected before publication, valid winner accepted")

with running() as (host, peer):
    assert host.request(BOARD)[0] == 404
    host.send(tournament(games=("g1", "g2")))
    assert host.request(BOARD)[0] == 200
    before = host.request("/internal/diagnostics", role="operator")[1]["cache"]
    assert host.request("/internal/diagnostics", role="tournament")[0] == 403
    assert host.request(BOARD) == host.request(BOARD)
    after = host.request("/internal/diagnostics", role="operator")[1]["cache"]
    assert after["hits"] >= before["hits"] + 2 and after["misses"] == before["misses"]

    c1, s1 = host.stream(STREAM)
    c2, s2 = host.stream(STREAM)
    c3, s3 = host.stream(STREAM)
    try:
        assert s1.status == s2.status == 200 and s3.status == 429
        assert s1.getheader("Content-Type").startswith("text/event-stream")
        assert snapshot(s1) == snapshot(s2) == host.request(BOARD)[1]
        play(host, peer, "g1", s1)

        # A viewer without an SSE slot can read the current projection from the cache.
        cached = host.request("/internal/diagnostics", role="operator")[1]["cache"]
        code, current = host.request(BOARD)
        assert code == 200 and current["games"][0]["rows"][0]["score"] == 17.5
        assert host.request("/internal/diagnostics", role="operator")[1]["cache"]["hits"] > cached["hits"]

        # Keep the second subscriber connected and reuse the slot released by the first.
        s1.close()
        c1.close()
        connection, response = wait(lambda: open_available_slot(host), seconds=25)
        with closing(connection), response:
            assert snapshot(response) == current
    finally:
        for response, connection in ((s1, c1), (s2, c2), (s3, c3)):
            response.close()
            connection.close()

    game = host.request("/tournaments/cup/games/g1/scores")[1]
    assert game == host.request(BOARD)[1]["games"][0]
    assert host.request("/tournaments/cup/games/missing/scores")[0] == 404
    host.send(event("WinnerDetermined",
                    [dict(teamId="a", score=200, place=1, points=200), dict(teamId="b", score=196, place=2, points=196)],
                    game=None, producer="results"))
    host.send(official("g1"))
    interim = host.request(BOARD)[1]
    assert not interim["complete"] and interim["standings"] is None and interim["winnerTeamIds"] is None
    assert interim["games"][0]["rows"][0]["points"] == 100
    play(host, peer, "g2")
    host.send(official("g2"))
    finished = host.request(BOARD)[1]
    assert finished["complete"] and finished["winnerTeamIds"] == ["a"]
    assert [row["score"] for row in finished["standings"]] == [200, 196]

    host.stop()
    host.start()
    for points, reason in [(100, None), (99, "official_winner_conflict")]:
        replay = event("WinnerDetermined",
                       [dict(teamId="a", score=200, place=1, points=points),
                        dict(teamId="b", score=196, place=2, points=98)], game=None, producer="results")
        host.send(replay)
        assert host.query("select reason from inbox where id=?", replay["id"]) == [(reason,)]
    c4, s4 = host.stream(STREAM)
    try:
        assert snapshot(s4) == finished == host.request(BOARD)[1]
    finally:
        s4.close()
        c4.close()
    host.send(tournament(tournament_id="other"))
    assert host.request("/tournaments/other/scoreboard")[1]["tournamentId"] == "other"
    assert host.request(BOARD)[1] == finished
    public = json.dumps(finished)
    assert all(field not in public for field in ("anonymousId", "solution-g1", "seniorJuryId", "juryIds",
                                                   "members", "reference", "enhanced"))
    code, openapi = host.request("/openapi/v1.json")
    assert code == 200
    assert set(openapi["paths"]) == {"/health", "/health/live", "/health/ready", "/metrics", "/internal/events", "/internal/diagnostics",
                                    "/internal/outbox/{id}/retry", "/internal/quarantine/{id}/resolve",
                                    "/tournaments/{id}/scoreboard", "/tournaments/{id}/games/{gameId}/scores",
                                    "/tournaments/{id}/scoreboard/stream"}

print("PASS: public GET/SSE projection, cache hits, SSE quota, consistent reconnect, privacy and two official games at 200:196")
