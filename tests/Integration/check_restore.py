"""Run only on a disposable full demo stand immediately after scenario.py."""
from contextlib import closing
import json
import os
import sqlite3
from pathlib import Path
import sys
import tempfile

from scenario import Stand, wait
sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "integration"))
from backup import compose, restore, snapshot


def read(stand, path):
    return (stand.call("scores", path + "/scoreboard"),
            stand.call("results", "/api" + path + "/standings"),
            stand.call("tournament", path))


def interrupt_delivery(stand, source):
    stand.prepare()
    stand.command("/start", "start")
    wait("second tournament visible", lambda: stand.call("scores", stand.board)[0] == 200)
    stand.game(1, "scores")
    wait("first official game", lambda: stand.game_finalized(1))
    # Hold the last game for Results until ScoresReady is durable at Results.
    stand.delivery("results", "pause")
    stand.game(2, "scores")
    wait("ScoresReady acknowledged", lambda: stand.call(
        "scores", "/internal/diagnostics", token="SCORES_OPERATOR")[1]["outboxPending"] == 0)
    compose(source, "stop", "scores")
    stand.delivery("results", "resume")
    wait("Tournament receives winner while Scores is down", lambda: stand.state()["status"] == "Completed")
    status, official = stand.call("results", "/api" + stand.path + "/standings")
    assert status == 200 and [row["totalPoints"] for row in official["standings"]] == [200, 196]
    return official


def winner(folder, label):
    with closing(sqlite3.connect(folder / "results.db")) as db:
        rows = db.execute("""
            SELECT m.PayloadJson, d.Destination, d.Status, d.Attempts
            FROM OutboxMessages m JOIN OutboxDeliveries d ON d.EventId=m.Id
            WHERE m.TournamentId=? AND m.Type='WinnerDetermined'
        """, (label,)).fetchall()
    assert len(rows) == 2 and rows[0][0] == rows[1][0]
    return json.loads(rows[0][0]), {dest: (status, attempts) for _, dest, status, attempts in rows}


def verify_pending(stand, official, event):
    def completed():
        code, board = stand.call("scores", stand.board)
        return board if code == 200 and board["complete"] else None

    board = wait("restored Scores receives pending results", completed, timeout=90)
    assert [row["score"] for row in board["standings"]] == [200, 196]
    assert board["winnerTeamIds"] == ["a"]
    assert stand.call("scores", "/internal/events", method="POST", token="RESULTS_TOKEN", body=event)[0] == 202
    assert stand.call("scores", stand.board) == (200, board)
    assert stand.call("results", "/api" + stand.path + "/standings") == (200, official)
    assert stand.state()["status"] == "Completed"


def check():
    source = os.environ["COMPOSE_PROJECT_NAME"]
    if not source.startswith("math-tournament-ci-"):
        raise ValueError("Requires a disposable CI project")
    stand = Stand()
    status, items = stand.call("tournament", "/tournaments")
    assert status == 200
    path = "/tournaments/" + next(t["id"] for t in items if t["status"] == "Completed")
    before = read(stand, path)
    assert all(code == 200 for code, _ in before)
    assert [r["totalPoints"] for r in before[1][1]["standings"]] == [200, 196]
    official = interrupt_delivery(stand, source)
    with tempfile.TemporaryDirectory() as work:
        folder = Path(work) / "snapshot"
        snapshot(folder, source)
        event, pending = winner(folder, stand.label)
        assert pending["tournament"][0] == "Published" and pending["scores"][0] == "Pending", pending
        project = restore(folder)
        try:
            for action in (("up", "-d", "--wait", "--no-build", "tournament", "scores", "results", "simulator"),
                           ("restart", "tournament", "scores", "results", "simulator")):
                compose(project, *action)
                for service in ("tournament", "scores", "results", "simulator"):
                    wait(service + " restored", lambda: stand.healthy(service))
                assert read(stand, path) == before
                verify_pending(stand, official, event)
            after = Path(work) / "after"
            snapshot(after, project)
            restored, delivered = winner(after, stand.label)
            assert restored == event and delivered["tournament"] == pending["tournament"], delivered
            assert delivered["scores"][0] == "Published" and delivered["scores"][1] > pending["scores"][1], delivered
            print("PASS: pending WinnerDetermined recovered, no repeated Tournament delivery or double scoring")
            print("PASS: verified restored tournament, scoreboard and standings 200/196 after another restart")
        finally:
            compose(project, "down", "--volumes")


if __name__ == "__main__":
    check()
