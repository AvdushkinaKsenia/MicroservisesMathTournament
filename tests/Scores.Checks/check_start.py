from score_harness import event, reserve, running, started, tournament, wait

with running() as (host, peer):
    tables = {row[0].lower() for row in host.query("select name from sqlite_master where type='table'")}
    assert {"__efmigrationshistory", "games", "inbox", "operator_audit", "outbox", "tournaments"} <= tables
    assert any("InitialScores" in migration for (migration,) in host.query("select migrationid from __efmigrationshistory"))

    projection = tournament()
    assert host.request("/internal/events", projection)[0] == 401
    host.send(projection, "operator", 401)
    host.send(projection, "team", 403)
    assert host.query("select count(*) from inbox") == [(0,)]

    abandoned = reserve("abandoned")
    host.send(event("ReleaseScoreboard", dict(attemptId="abandoned")))
    host.send(abandoned)
    early = started()
    host.send(early)
    assert host.game()["started"] is None
    assert host.game()["attempts"]["abandoned"]["status"] == "Released"
    host.stop()
    host.start()

    host.send(projection)
    reservation = reserve()
    with peer.lock:
        peer.failure["/tournament"] = [None]
    host.send(reservation)
    host.send(reservation)  # Simulate the Tournament client retrying after losing the response.
    wait(lambda: len(peer.received(causationId=reservation["id"])) == 2)
    attempts = peer.received(causationId=reservation["id"])
    assert attempts[0][0] == attempts[1][0] and attempts[0][1] is None and attempts[1][1] == 202
    assert attempts[1][0]["type"] == "ScoreboardReserved" and attempts[1][0]["data"]["attemptId"] == "attempt"

    game = host.game()
    assert game["attempts"]["attempt"]["status"] == "Activated"
    assert game["cells"] == {team: {task: dict(status="NotSubmitted", points=0) for task in ("task", "other")}
                             for team in ("a", "b")}
    host.send(early)
    host.send(dict(early, id=event("unused", None)["id"]))
    host.send(dict(early, data=dict(early["data"], modifiers={"normal": 3})), status=409)
    assert host.game() == game

    host.send(event("SolutionsClosed", early["data"]["solutionsDue"]))
    host.send(event("AppealsClosed", early["data"]["appealsDue"]))
    assert host.game()["solutionsClosed"] and host.game()["appealsClosed"]
    host.stop()
    host.start()
    assert host.game()["cells"] == game["cells"] and host.game()["appealsClosed"]

print("PASS: EF migration, authenticated HTTP, pending/restart, release tombstone, 2x2 matrix, retries and stable start")
