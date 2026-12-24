"""Local Scores and Simulator, with a Tournament HTTP probe."""
from contextlib import closing
import json
import os
from pathlib import Path
import secrets
import socket
import sqlite3
import subprocess
import tempfile
import urllib.error

from score_harness import Host, Peer, ROOT, event, reserve, running, started, tournament, utc, wait

JURY = ["chair-79", "panel_37", "circuit-01"]
SENIOR = "chair-79"


def free_port():
    with socket.socket() as test_socket:
        test_socket.bind(("127.0.0.1", 0))
        return test_socket.getsockname()[1]


class Simulator(Host):
    def __init__(self, path, scores, forms):
        super().__init__(path, forms)
        self.db = Path(path) / "simulator.db"
        self.log = Path(path) / "simulator.log"
        self.forms = forms
        self.scores = scores
        self.forms.token = self.tokens["scores"]
        self.tokens["delivery"] = secrets.token_urlsafe(32)
        self.tokens["metrics"] = secrets.token_urlsafe(32)

    def start(self, enabled=True, tournament_url=None, manual_delivery=False, scores_events_url=None):
        env = os.environ.copy()
        env.update({
            "Urls": self.url, "Simulator__Enabled": str(enabled).lower(), "Simulator__Database": str(self.db),
            "Simulator__TournamentToken": self.tokens["tournament"],
            "Simulator__FormsToken": self.tokens["scores"], "Simulator__TeamToken": self.scores.tokens["team"],
            "Simulator__CheckingToken": self.scores.tokens["checking"],
            "Simulator__TournamentEvents": tournament_url or f"http://127.0.0.1:{self.forms.server_port}/reply",
            "Simulator__ScoresEvents": scores_events_url or self.scores.url + "/internal/events",
            "Simulator__ScoresContextToken": self.scores.tokens["simulator-context"],
            "Simulator__DeliveryToken": self.tokens["delivery"],
            "Simulator__MetricsToken": self.tokens["metrics"],
            "Simulator__ManualScoresDelivery": str(manual_delivery).lower(),
        })
        self.file = self.log.open("ab")
        dll = ROOT / "src/Simulator/bin/Debug/net10.0/Simulator.dll"
        self.process = subprocess.Popen([os.environ.get("SCORES_DOTNET", "dotnet"), str(dll)],
                                        cwd=ROOT / "src/Simulator", env=env, stdout=self.file, stderr=subprocess.STDOUT,
                                        creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0)

        def healthy():
            if self.process.poll() is not None:
                raise RuntimeError(self.log.read_text(encoding="utf-8", errors="replace"))
            try:
                return self.request("/health")[0] == 200
            except (urllib.error.URLError, OSError):
                return False
        wait(healthy)


def roster(games, tournament_id="cup"):
    projection = tournament(games=games, tournament_id=tournament_id)
    projection["data"].update(juryIds=JURY, seniorJuryId=SENIOR)
    return projection


def forms_reservation(attempt, game="g1", tournament_id="cup", task_ids=("task", "other")):
    return event("ReserveForms", dict(attemptId=attempt, deadline=utc(120), teamIds=["a", "b"],
                 taskIds=list(task_ids), formTypes=["normal"]), game, tournament_id, version=2)


def simulator_start(start):
    settings = start["data"]
    return event("GameStartedForSimulator", dict(
        attemptId=settings["attemptId"], solutionsDue=settings["solutionsDue"], appealsDue=settings["appealsDue"],
        taskIds=[task["id"] for task in settings["tasks"]], formTypes=["normal"]),
        start["gameId"], start["tournamentId"])


def close_game(sim, scores_recipients, start):
    for kind, field in (("AppealsClosed", "appealsDue"), ("SolutionsClosed", "solutionsDue")):
        closed = event(kind, start["data"][field], start["gameId"], start["tournamentId"])
        sim.send(closed)
        for scores in scores_recipients:
            scores.send(closed)


def exercise():
    with running(simulator_context=True) as (scores, result_peer), tempfile.TemporaryDirectory(prefix="simulation-check-") as directory:
        forms_peer = Peer()
        sim = Simulator(directory, scores, forms_peer)
        try:
            fixture = dict(tournamentId="cup", gameId="g1", attemptId="attempt", organizerId="owner")
            games = ["g1", "g2", "g3", "g4"]
            projection = event("TournamentStartedForSimulator", dict(teamIds=["a", "b"], gameIds=games), game=None)
            sim.start(enabled=False)
            assert sim.request("/health/ready") == (200, {"status": "ready", "enabled": False})
            assert not sim.db.exists()
            assert sim.metrics()[0] == 401 and sim.metrics("tournament")[0] == 401
            assert sim.metrics("metrics")[0] == 200
            assert sim.request("/internal/events", projection, "tournament")[0] == 404
            assert sim.request("/internal/fixtures", fixture, "tournament")[0] == 404
            sim.stop()
            sim.start()
            assert sim.request("/health/live")[0] == sim.request("/health/ready")[0] == 200
            if os.name != "nt":
                offline = sim.db.with_suffix(".offline")
                sim.db.rename(offline)
                try:
                    assert sim.request("/health/ready") == (503, {"status": "unready", "reason": "database_unavailable"})
                    assert not sim.db.exists()
                finally:
                    offline.rename(sim.db)
            with closing(sqlite3.connect(sim.db)) as database, database:
                database.execute("ALTER TABLE fixture_appeals RENAME TO incomplete_appeals")
                assert sim.request("/health/ready") == (503, {"status": "unready", "reason": "schema_incomplete"})
                database.execute("ALTER TABLE incomplete_appeals RENAME TO fixture_appeals")

            sim.send(event("ReleaseForms", dict(attemptId="expired")))
            stale = event("ReserveForms", dict(attemptId="expired", deadline=utc(60), teamIds=["a", "b"],
                                               taskIds=["task", "other"], formTypes=["normal"]), version=2)
            sim.send(stale)
            sim.send(projection)
            assert sim.query("select status from reservations where attempt='expired'") == [("released",)]

            scores.send(roster(games))
            scores.send(reserve())
            start = started()
            sim.send(simulator_start(start))
            assert sim.request("/internal/fixtures", fixture, "tournament")[0] == 403
            sim.send(event("DemoTournamentOwnership", dict(organizerId="owner"), game=None))
            assert sim.request("/internal/fixtures", fixture, "tournament")[0] == 409
            sim.send(forms_reservation("attempt"))
            wait(lambda: forms_peer.received(type="FormsReserved"))
            assert sim.request("/internal/fixtures", fixture, "wrong-token")[0] == 401
            assert sim.request("/internal/fixtures", dict(fixture, organizerId="other"), "tournament")[0] == 403
            assert sim.request("/internal/fixtures", dict(fixture, attemptId="expired"), "tournament")[0] == 409
            assert sim.request("/internal/fixtures", fixture, "tournament") == (409, {"code": "jury_context_not_ready"})
            assert sim.query("select count(*) from fixtures") == [(0,)]
            scores.send(start)
            jury_path = "/internal/simulator/tournaments/cup/games/g1/attempts/attempt/jury"
            assert scores.request(jury_path, role="checking")[0] == 401
            assert scores.request(jury_path.replace("/attempt/", "/expired/"), role="simulator-context")[0] == 404
            assert scores.request(jury_path, role="simulator-context")[1] == {
                "juryIds": sorted(JURY), "seniorJuryId": SENIOR,
            }
            assert sim.request("/internal/fixtures", fixture, "tournament")[0] == 202
            sim.stop()
            sim.start()
            assert sim.request("/internal/fixtures", fixture, "tournament")[0] == 202
            assert sim.query("select count(*) from fixture_facts") == [(2,)]

            close_game(sim, [scores], start)
            assert sim.request("/internal/fixtures", fixture, "tournament")[0] == 409
            ready = wait(lambda: result_peer.received(type="ScoresReady"))
            assert ready[0][0]["data"]["rows"] == [dict(teamId="a", score=3), dict(teamId="b", score=0)]
            assert scores.game()["cells"]["a"]["other"]["status"] == "AppealUpheld"
            assert scores.game()["cells"]["b"]["other"]["status"] == "AppealRejected"
            verdicts = [json.loads(body) for (body,) in sim.query(
                "select envelope from outbox where json_extract(envelope,'$.type')='VerdictRecorded'")]
            by_solution = {v["data"]["anonymousId"]: [] for v in verdicts}
            for verdict in verdicts:
                body = verdict["data"]
                assert set(body) == {"anonymousId", "revision", "outcome", "juryId", "authority"}
                assert body["juryId"] in JURY
                assert (body["juryId"] == SENIOR) == (body["authority"] == "Senior")
                by_solution[body["anonymousId"]].append(verdict)
            assert len(verdicts) == 4 and len(by_solution) == 2
            for sent in by_solution.values():
                primary, appeal = sorted(sent, key=lambda x: x["data"]["revision"])
                assert primary["data"]["outcome"] == "Incorrect"
                assert primary["data"]["juryId"] != appeal["data"]["juryId"]
                assert appeal["causationId"] == primary["id"]
            assert {v["id"] for v in verdicts} == set(ready[0][0]["data"]["appliedVerdicts"])
            assert {v["data"]["juryId"] for v in verdicts} == set(JURY)
            assert set(scores.query("select distinct json_extract(Envelope,'$.producer') from inbox")) == {
                ("tournament",), ("checking",), ("team",)
            }

            repeated_task = started("second", "g2")
            scores.send(reserve("second", "g2"))
            scores.send(repeated_task)
            sim.send(forms_reservation("second", "g2"))
            sim.send(simulator_start(repeated_task))
            second = dict(fixture, attemptId="second", gameId="g2")
            assert sim.request("/internal/fixtures", second, "tournament")[0] == 202
            close_game(sim, [scores], repeated_task)
            final = wait(lambda: result_peer.received(type="ScoresReady", gameId="g2"))[0][0]
            assert len(final["data"]["appliedVerdicts"]) == 2
            assert scores.game("g2")["cells"]["a"]["other"]["status"] == "Correct"
            assert scores.game("g2")["cells"]["b"]["other"]["status"] == "Incorrect"
            assert sim.query("select count(*) from fixture_appeals") == [(2,)]

            # Use a new task to isolate the closed window from the per-task appeal limit.
            after_window = started("third", "g3")
            after_window["data"]["tasks"] = [dict(id="new-task", correct=7, incorrect=2)]
            reservation = reserve("third", "g3")
            reservation["data"]["taskIds"] = ["new-task"]
            scores.send(reservation)
            scores.send(after_window)
            sim.send(forms_reservation("third", "g3", task_ids=["new-task"]))
            sim.send(simulator_start(after_window))
            sim.send(event("AppealsClosed", after_window["data"]["appealsDue"], "g3"))
            assert sim.request("/internal/fixtures", dict(fixture, attemptId="third", gameId="g3"), "tournament")[0] == 202
            close_game(sim, [scores], after_window)
            final = wait(lambda: result_peer.received(type="ScoresReady", gameId="g3"))[0][0]
            assert len(final["data"]["appliedVerdicts"]) == 2
            assert sim.query("select count(*) from fixture_appeals") == [(2,)]

            elapsed = started("fourth", "g4")
            elapsed["data"]["solutionsDue"] = utc(-1)
            sim.send(forms_reservation("fourth", "g4"))
            sim.send(simulator_start(elapsed))
            missed_deadline = dict(fixture, attemptId="fourth", gameId="g4")
            assert sim.request("/internal/fixtures", missed_deadline, "tournament") == (409, {"code": "solutions_closed"})
            assert sim.query("select count(*) from fixtures where game='g4'") == [(0,)]
        finally:
            sim.stop()
            forms_peer.shutdown()
            forms_peer.server_close()

    print("PASS: Demo isolation, forms Saga, jury projection, both appeals, per-task limit, closed window and restart")


if __name__ == "__main__":
    exercise()
