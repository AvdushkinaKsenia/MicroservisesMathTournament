from contextlib import closing
import os
import sqlite3

from score_harness import event, reserve, running, started, tournament, wait

with running() as (host, peer):
    tables = {row[0].lower() for row in host.query("select name from sqlite_master where type='table'")}
    assert {"__efmigrationshistory", "games", "inbox", "operator_audit", "outbox", "tournaments"} <= tables
    assert any("InitialScores" in migration for (migration,) in host.query("select migrationid from __efmigrationshistory"))
    assert host.request("/health/live")[0] == host.request("/health/ready")[0] == 200
    assert host.metrics()[0] == host.metrics("tournament")[0] == 403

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

    zero_matrix = {team: {task: dict(status="NotSubmitted", points=0) for task in ("task", "other")}
                   for team in ("a", "b")}
    game = host.game()
    assert game["attempts"]["attempt"]["status"] == "Activated"
    assert game["cells"] == zero_matrix
    host.send(early)
    host.send(dict(early, id=event("unused", None)["id"]))
    host.send(dict(early, data=dict(early["data"], modifiers={"normal": 3})), status=409)
    assert host.game() == game

    for conflict, reason in [
        (dict(early, id=event("unused", None)["id"], data=dict(early["data"], appealsDue=early["data"]["solutionsDue"])),
         "game_start_conflict"),
        (event("SolutionsClosed", early["data"]["appealsDue"]), "closure_deadline_mismatch"),
        (event("AppealsClosed", early["data"]["solutionsDue"]), "closure_deadline_mismatch"),
    ]:
        host.send(conflict)
        assert host.query("select reason from inbox where id=?", conflict["id"]) == [(reason,)]
    host.send(event("SolutionsClosed", early["data"]["solutionsDue"]))
    host.send(event("AppealsClosed", early["data"]["appealsDue"]))
    assert host.game()["solutionsClosed"] and host.game()["appealsClosed"]
    host.stop()
    host.start()
    assert host.game()["cells"] == game["cells"] and host.game()["appealsClosed"]

    tournament_id = "restart-before-start"
    attempt_id = "reserved-attempt"
    host.send(tournament(tournament_id=tournament_id))
    host.send(reserve(attempt_id, tournament_id=tournament_id))
    reserved = host.game(tournament=tournament_id)
    assert reserved["attempts"] == {attempt_id: {"status": "Reserved"}}
    assert reserved["started"] is None and not reserved["cells"]
    assert "scores_reservation_seconds" in host.metrics("operator")[1]

    host.stop()
    host.start()
    assert host.game(tournament=tournament_id) == reserved

    start = started(attempt_id, tournament_id=tournament_id)
    host.send(start)
    activated = host.game(tournament=tournament_id)
    assert activated["started"] == attempt_id
    assert activated["attempts"] == {attempt_id: {"status": "Activated"}}
    assert activated["cells"] == zero_matrix
    host.send(start)
    host.send(dict(start, id=event("unused", None)["id"]))
    assert host.game(tournament=tournament_id) == activated
    code, metrics = host.metrics("operator")
    assert code == 200 and "scores_sql_commands" in metrics and "scores_snapshot_seconds" in metrics
    assert "reserved-attempt" not in metrics and host.tokens["operator"] not in metrics
    if os.name != "nt":
        moved = host.db.with_suffix(".offline")
        host.db.rename(moved)
        try:
            assert host.request("/health/ready") == (503, {"status": "unready", "reason": "database_unavailable"})
            assert not host.db.exists()
        finally:
            moved.rename(host.db)
    with closing(sqlite3.connect(host.db)) as database, database:
        database.execute("ALTER TABLE score_cells RENAME TO incomplete_cells")
    assert host.request("/health/live")[0] == 200
    assert host.request("/health/ready") == (503, {"status": "unready", "reason": "schema_incomplete"})

print("PASS: EF migration, authenticated HTTP, pending and reserved restart, release tombstone, 2x2 matrix, retries and stable start")
