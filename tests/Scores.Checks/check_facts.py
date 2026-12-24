import random

from score_harness import event, reserve, running, started, tournament, wait


def send_pair(host, start):
    host.send(event("SolutionsClosed", start["data"]["solutionsDue"], start["gameId"], start["tournamentId"]))
    host.send(event("AppealsClosed", start["data"]["appealsDue"], start["gameId"], start["tournamentId"]))


def binding(anon, team, tour="cup", game="g1"):
    return event("SolutionBound", dict(anonymousId=anon, teamId=team, taskId="task", formType="enhanced"),
                 game, tour, "team")


def verdict(anon, revision, outcome, tour="cup", game="g1", jury="judge", authority="Jury"):
    return event("VerdictRecorded", dict(anonymousId=anon, revision=revision, outcome=outcome, juryId=jury,
                                         authority=authority), game, tour, "checking")


def team_seal(ids, tour="cup", game="g1"):
    return event("TeamSealed", dict(anonymousIds=ids), game, tour, "team")


def check_seal(ids, tour="cup", game="g1"):
    return event("ChecksSealed", dict(verdictEventIds=ids), game, tour, "checking")


def result(kind, scores, points, tour="cup", game=None):
    rows = [dict(teamId=team, score=score, place=index + 1, points=point)
            for index, (team, score, point) in enumerate(zip(("a", "b"), scores, points))]
    return event(kind, rows, game, tour, "results")


def outputs(peer, tour, game="g1"):
    return peer.received(tournamentId=tour, gameId=game, type="ScoresReady")


with running() as (host, peer):
    host.send(tournament(games=("g1", "g2")))
    host.send(reserve())
    start = started()
    host.send(start)
    primary_a = verdict("one", 1, "Incorrect")
    primary_b = verdict("two", 1, "Incorrect", jury="senior", authority="Senior")
    accepted = verdict("one", 2, "AppealUpheld")
    rejected = verdict("two", 2, "AppealRejected", jury="senior", authority="Senior")
    alias = event("VerdictRecorded", primary_a["data"], producer="checking")
    sealed_ids = [accepted["id"], rejected["id"], alias["id"], primary_b["id"]]
    before = host.query("select count(*) from inbox")
    host.send(primary_a, "team", 403)
    assert host.query("select count(*) from inbox") == before
    host.send(accepted)
    host.send(primary_a)
    host.send(check_seal(sealed_ids))
    host.send(team_seal(["one", "two"]))
    host.send(binding("one", "a"))
    assert host.game()["cells"]["a"]["task"] == {"status": "AppealUpheld", "points": 17.5}
    host.send(dict(start, id=event("unused", None)["id"]))
    assert host.game()["cells"]["a"]["task"]["points"] == 17.5
    with peer.lock:
        peer.failure["/results"] = [503]
    send_pair(host, start)
    assert not host.game()["ready"] and not outputs(peer, "cup")
    host.send(alias)
    host.send(binding("two", "b"))
    host.send(primary_b)
    host.send(rejected)
    wait(lambda: len(outputs(peer, "cup")) >= 1)
    host.stop()
    host.start()
    wait(lambda: len(outputs(peer, "cup")) >= 2)
    sent = outputs(peer, "cup")
    assert len(sent) == 2 and sent[0][0] == sent[1][0] and [item[1] for item in sent] == [503, 202]
    message = sent[1][0]
    assert message["version"] == 2 and message["producer"] == "scores"
    assert message["data"] == dict(rows=[dict(teamId="a", score=17.5), dict(teamId="b", score=5)],
                                  appliedVerdicts=sorted(sealed_ids))
    assert host.game()["cells"]["b"]["task"] == {"status": "AppealRejected", "points": 5}

    winner = result("WinnerDetermined", [200, 196], [100, 98])
    host.send(winner)
    host.send(result("GameFinalized", [17.5, 5], [100, 98], game="g1"))
    assert host.query("select completed from tournaments where id='cup'") == [(0,)]
    host.send(reserve("second", "g2"))
    second = started("second", "g2")
    host.send(second)
    host.send(binding("three", "a", game="g2"))
    third = verdict("three", 1, "Incorrect", game="g2")
    host.send(third)
    host.stop()
    host.start()
    occupied = binding("occupied", "a", game="g2")
    host.send(occupied)
    assert host.query("select reason from inbox where id=?", occupied["id"]) == [("task_already_bound",)]
    forbidden = verdict("three", 2, "AppealUpheld", game="g2")
    host.send(forbidden)
    assert host.query("select reason from inbox where id=?", forbidden["id"]) == [("appeal_already_used",)]
    late = verdict("one", 1, "Correct")
    host.send(late)
    assert host.query("select reason, blocking from inbox where id=?", late["id"]) == [("verdict_conflict", 0)]
    assert host.game()["cells"]["a"]["task"]["points"] == 17.5 and host.game()["ready"]

    for i in range(5):
        tid = f"order-{i}"
        start = started(tournament_id=tid)
        zero = verdict("x", 1, "Correct", tour=tid)
        facts = [tournament(tournament_id=tid), reserve(tournament_id=tid), start,
                 event("SolutionsClosed", start["data"]["solutionsDue"], tournament=tid),
                 event("AppealsClosed", start["data"]["appealsDue"], tournament=tid),
                 binding("x", "a", tour=tid), zero, team_seal(["x"], tour=tid), check_seal([zero["id"]], tour=tid)]
        for j, fact in enumerate(facts):
            fact["id"] = f"{1000 * (i + 1) + j:032x}"
            fact["occurredAt"] = "2099-01-01T00:00:00Z"
        start["data"].update(solutionsDue="2099-01-01T00:01:00Z", appealsDue="2099-01-01T00:02:00Z")
        facts[1]["data"]["deadline"] = "2099-01-01T00:00:30Z"
        facts[3]["data"] = start["data"]["solutionsDue"]
        facts[4]["data"] = start["data"]["appealsDue"]
        facts[-1]["data"]["verdictEventIds"] = [zero["id"]]
        random.Random(i).shuffle(facts)
        for fact in facts + [zero, start]:
            host.send(fact)
        wait(lambda: outputs(peer, tid))
        assert outputs(peer, tid)[0][0]["data"]["rows"] == [dict(teamId="a", score=17.5), dict(teamId="b", score=0)]

    empty = "empty"
    host.send(tournament(tournament_id=empty))
    host.send(reserve(tournament_id=empty))
    empty_start = started(tournament_id=empty)
    host.send(empty_start)
    send_pair(host, empty_start)
    host.send(team_seal([], tour=empty))
    assert not host.game(tournament=empty)["ready"]
    host.send(check_seal([], tour=empty))
    wait(lambda: outputs(peer, empty))
    assert outputs(peer, empty)[0][0]["data"] == dict(
        rows=[dict(teamId="a", score=0), dict(teamId="b", score=0)], appliedVerdicts=[])

    extra = "extra"
    host.send(tournament(tournament_id=extra))
    host.send(reserve(tournament_id=extra))
    extra_start = started(tournament_id=extra)
    host.send(extra_start)
    host.send(binding("unnamed", "b", tour=extra))
    send_pair(host, extra_start)
    host.send(team_seal([], tour=extra))
    host.send(check_seal([], tour=extra))
    assert not host.game(tournament=extra)["ready"] and not outputs(peer, extra)

print("PASS: score modifiers, upheld/rejected appeal, tournament appeal limit, semantic duplicates, shuffled input, closed manifests and durable ScoresReady")
