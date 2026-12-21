from contextlib import closing
import sqlite3

from score_harness import event, reserve, running, started, tournament, wait


def command(reason, **options):
    return dict(commandId=event("unused", None)["id"], reason=reason, **options)


def seed(host, tid="cup"):
    host.send(tournament(tournament_id=tid))
    host.send(reserve(tournament_id=tid))
    start = started(tournament_id=tid)
    host.send(start)
    host.send(event("SolutionBound",
                    dict(anonymousId="anon", teamId="a", taskId="task", formType="enhanced"),
                    tournament=tid, producer="team"))
    host.send(event("SolutionsClosed", start["data"]["solutionsDue"], tournament=tid))
    host.send(event("AppealsClosed", start["data"]["appealsDue"], tournament=tid))
    host.send(event("TeamSealed", dict(anonymousIds=["anon"]), tournament=tid, producer="team"))


def verdict(jury, tid="cup"):
    return event("VerdictRecorded",
                 dict(anonymousId="anon", revision=1, outcome="Correct", juryId=jury, authority="Jury"),
                 tournament=tid, producer="checking")


def seal(verdict_id, tid="cup"):
    return event("ChecksSealed", dict(verdictEventIds=[verdict_id]), tournament=tid, producer="checking")


with running() as (host, peer):
    seed(host)
    bad, good = verdict("unassigned"), verdict("judge")
    host.send(bad)
    host.send(good)
    host.send(seal(good["id"]))
    path = "/internal/quarantine/" + bad["id"] + "/resolve"
    decision = command("Checking confirmed the assigned jury", decision="replace", replacementId=good["id"])
    assert host.request(path, decision, "tournament")[0] == 403
    unrelated = dict(decision, replacementId=event("unused", None)["id"])
    assert host.request(path, unrelated, "operator")[0] == 409
    assert not host.game()["ready"]
    diag = host.request("/internal/diagnostics", role="operator")[1]
    assert diag["quarantine"][0]["id"] == bad["id"] and diag["quarantine"][0]["blocking"]

    def backlog(table, target, key):
        with closing(sqlite3.connect(host.db)) as db, db:
            if table == "inbox":
                sql = """INSERT INTO inbox (Id,TournamentId,GameId,Envelope,Status,Reason,Blocking)
                         SELECT ?, 'other','other',Envelope,Status,Reason,0 FROM inbox WHERE Id=?"""
            else:
                sql = """INSERT INTO outbox (Id,Destination,Envelope,Status,Attempts,NextAttemptMs,LastError)
                         SELECT ?,Destination,json_set(Envelope,'$.tournamentId','other','$.gameId','other'),
                                Status,Attempts,NextAttemptMs,LastError FROM outbox WHERE Id=?"""
            db.executemany(sql, [(f"{i:032x}", target) for i in range(1, 102)])

        def page(query):
            code, data = host.request("/internal/diagnostics" + query, role="operator")
            assert code == 200, (code, data)
            return [x["id"] for x in data[key]]

        first = page("")
        assert len(first) == 100 and target not in first
        assert page("?after=" + first[-1]) == [f"{101:032x}", target]
        assert page("?id=" + target) == [target]
        assert page("?tournamentId=cup&gameId=g1&limit=1") == [target]
        assert page("?tournamentId=cup&gameId=g2") == []
        assert host.request("/internal/diagnostics?limit=101", role="operator")[0] == 400

    backlog("inbox", bad["id"], "quarantine")

    host.stop()
    host.start()
    with peer.lock:
        peer.failure["/results"] = [400]
    assert host.request(path, decision, "operator")[0] == 204
    assert host.request(path, decision, "operator")[0] == 204
    assert host.request(path, dict(decision, reason="different"), "operator")[0] == 409
    assert host.game()["ready"] and host.game()["cells"]["a"]["task"]["points"] == 17.5
    dead, _ = wait(lambda: next(iter(peer.received(type="ScoresReady", tournamentId="cup")), None))
    wait(lambda: host.request("/internal/diagnostics", role="operator")[1]["deadLetters"])
    backlog("outbox", dead["id"], "deadLetters")
    retry = "/internal/outbox/" + dead["id"] + "/retry"
    recovery = command("Results now accepts version 2")
    assert host.request(retry, recovery, "checking")[0] == 403
    host.stop()
    host.start()
    assert host.game()["ready"]
    assert host.request(retry, recovery, "operator")[0] == 204
    wait(lambda: len(peer.received(type="ScoresReady", tournamentId="cup")) == 2)
    deliveries = peer.received(type="ScoresReady", tournamentId="cup")
    assert deliveries == [(dead, 400), (dead, 202)]
    assert host.query("select count(*) from operator_audit") == [(2,)]
    assert host.query("select status, blocking from inbox where id=?", bad["id"]) == [("Resolved", 0)]

    tid = "corrected"
    seed(host, tid)
    applied = verdict("judge", tid)
    original = seal(event("unused", None)["id"], tid)
    corrected = seal(applied["id"], tid)
    host.send(original)
    host.send(applied)
    host.send(corrected)
    assert not host.game(tournament=tid)["ready"]
    new_path = "/internal/quarantine/" + corrected["id"] + "/resolve"
    board = f"/tournaments/{tid}/scoreboard"
    with peer.withhold_success_responses("/results"):
        assert host.request(new_path, command("Checking sent a corrected manifest", decision="adopt-manifest"),
                            "operator")[0] == 204
        accepted = wait(lambda: peer.received(type="ScoresReady", tournamentId=tid))[0][0]
        assert host.game(tournament=tid)["ready"]
        frozen = host.request(board)[1]
        ready_id = accepted["id"]
        stored = host.query("select Status, Envelope from outbox where Id=?", ready_id)
        assert len(stored) == 1 and stored[0][0] == "Pending", stored
        # Results has accepted the request. Stop Scores before it sees an acknowledgement.
        host.stop()

    lost_responses = peer.received(type="ScoresReady", tournamentId=tid)
    assert lost_responses and all(item == (accepted, None) for item in lost_responses), lost_responses
    host.start()
    wait(lambda: host.query("select Status, Envelope from outbox where Id=?", ready_id) == [("Sent", stored[0][1])])
    assert peer.received(type="ScoresReady", tournamentId=tid) == lost_responses + [(accepted, 202)]
    assert host.game(tournament=tid)["ready"] and host.request(board)[1] == frozen
    assert host.query("select count(*) from outbox where json_extract(Envelope,'$.type')='ScoresReady' "
                      "and json_extract(Envelope,'$.tournamentId')=?", tid) == [(1,)]
    assert host.query("select status from inbox where id=?", original["id"]) == [("Resolved",)]

    tid = "conflicting-verdicts"
    seed(host, tid)
    first = verdict("judge", tid)
    alias = verdict("judge", tid)
    correction = verdict("judge", tid)
    correction["data"]["outcome"] = "Incorrect"
    for item in (first, alias, correction, seal(alias["id"], tid)):
        host.send(item)
    assert host.game(tournament=tid)["cells"]["a"]["task"]["points"] == 17.5
    correction_path = "/internal/quarantine/" + correction["id"] + "/resolve"
    selected = command("Checking confirmed the corrected primary verdict", decision="adopt-verdict")
    assert host.request(correction_path, selected, "operator")[0] == 204
    assert host.request(correction_path, selected, "operator")[0] == 204
    assert host.game(tournament=tid)["cells"]["a"]["task"]["points"] == 5
    assert not host.game(tournament=tid)["ready"]
    supersession = "superseded_by_verdict:" + correction["id"]

    host.stop()
    host.start()
    assert not host.game(tournament=tid)["ready"]
    board = f"/tournaments/{tid}/scoreboard"
    corrected_snapshot = host.request(board)[1]
    for original in (first, alias):
        host.send(original)
        assert host.query("select status, reason from inbox where id=?", original["id"]) == [
            ("Resolved", supersession)]
    late_repeat = verdict("judge", tid)
    host.send(late_repeat)
    assert host.query("select status, blocking from inbox where id=?", late_repeat["id"]) == [("Ignored", 0)]
    assert host.request(board)[1] == corrected_snapshot
    assert not peer.received(type="ScoresReady", tournamentId=tid)
    new_seal = seal(correction["id"], tid)
    host.send(new_seal)
    new_path = "/internal/quarantine/" + new_seal["id"] + "/resolve"
    assert host.request(new_path, command("Checking corrected the verdict manifest", decision="adopt-manifest"),
                        "operator")[0] == 204
    delivered = wait(lambda: peer.received(type="ScoresReady", tournamentId=tid))
    assert delivered[0][0]["data"] == dict(rows=[dict(teamId="a", score=5), dict(teamId="b", score=0)],
                                           appliedVerdicts=[correction["id"]])
    # The peer records receipt before sending its HTTP response. Kill the process
    # only after the sender has durably acknowledged this exact envelope.
    ready_id = delivered[0][0]["id"]
    try:
        wait(lambda: host.query("select Status from outbox where Id=?", ready_id) == [("Sent",)])
    except AssertionError as error:
        state = host.query("select Status, Attempts, LastError from outbox where Id=?", ready_id)
        raise AssertionError(f"ScoresReady {ready_id} was not acknowledged before restart: {state}") from error
    frozen = host.request(board)[1]

    host.stop()
    host.start()
    host.send(first)
    late_repeat = verdict("judge", tid)
    host.send(late_repeat)
    assert host.query("select status, blocking from inbox where id=?", late_repeat["id"]) == [("Ignored", 0)]

    conflicting = verdict("senior", tid)
    conflicting["data"]["authority"] = "Senior"
    host.send(conflicting)
    assert host.query("select status, reason, blocking from inbox where id=?", conflicting["id"]) == [
        ("Quarantine", "verdict_conflict", 0)]
    assert host.request(board)[1] == frozen
    assert peer.received(type="ScoresReady", tournamentId=tid) == delivered
    assert host.query("select count(*) from outbox where json_extract(Envelope,'$.type')='ScoresReady' "
                      "and json_extract(Envelope,'$.tournamentId')=?", tid) == [(1,)]

print("PASS: audited recovery, superseded verdicts across restarts, lost ScoresReady response and immutable snapshot")
