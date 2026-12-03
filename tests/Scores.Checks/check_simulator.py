"""Local Scores and Simulator, with a Tournament HTTP probe."""
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import urllib.error

from score_harness import Host, Peer, ROOT, event, reserve, running, started, tournament, utc, wait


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

    def start(self, enabled=True, tournament_url=None):
        env = os.environ.copy()
        env.update({
            "Urls": self.url, "Simulator__Enabled": str(enabled).lower(), "Simulator__Database": str(self.db),
            "Simulator__JuryId": "judge", "Simulator__TournamentToken": self.tokens["tournament"],
            "Simulator__FormsToken": self.tokens["scores"], "Simulator__TeamToken": self.scores.tokens["team"],
            "Simulator__CheckingToken": self.scores.tokens["checking"],
            "Simulator__TournamentEvents": tournament_url or f"http://127.0.0.1:{self.forms.server_port}/reply",
            "Simulator__ScoresEvents": self.scores.url + "/internal/events",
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


def exercise():
    with running() as (scores, result_peer), tempfile.TemporaryDirectory(prefix="simulation-check-") as directory:
        forms_peer = Peer()
        sim = Simulator(directory, scores, forms_peer)
        try:
            fixture = dict(tournamentId="cup", gameId="g1", attemptId="attempt", organizerId="owner")
            projection = event("TournamentStartedForSimulator", dict(teamIds=["a", "b"], gameIds=["g1"]), game=None)
            sim.start(enabled=False)
            assert sim.request("/internal/events", projection, "tournament")[0] == 404
            assert sim.request("/internal/fixtures", fixture, "tournament")[0] == 404
            sim.stop()
            sim.start()

            sim.send(event("ReleaseForms", dict(attemptId="expired")))
            stale = event("ReserveForms", dict(attemptId="expired", deadline=utc(60), teamIds=["a", "b"],
                                               taskIds=["task", "other"], formTypes=["normal"]), version=2)
            sim.send(stale)
            sim.send(projection)
            assert sim.query("select status from reservations where attempt='expired'") == [("released",)]

            scores.send(tournament())
            scores.send(reserve())
            start = started()
            scores.send(start)
            s = start["data"]
            simulation_start = event("GameStartedForSimulator", dict(attemptId="attempt", solutionsDue=s["solutionsDue"],
                                     appealsDue=s["appealsDue"], taskIds=["task", "other"], formTypes=["normal"]))
            sim.send(simulation_start)
            assert sim.request("/internal/fixtures", fixture, "tournament")[0] == 403
            sim.send(event("DemoTournamentOwnership", dict(organizerId="owner"), game=None))
            assert sim.request("/internal/fixtures", fixture, "tournament")[0] == 409
            forms = event("ReserveForms", dict(attemptId="attempt", deadline=utc(60), teamIds=["a", "b"],
                                               taskIds=["task", "other"], formTypes=["normal"]), version=2)
            sim.send(forms)
            wait(lambda: forms_peer.received(type="FormsReserved"))
            assert sim.request("/internal/fixtures", fixture, "wrong-token")[0] == 401
            assert sim.request("/internal/fixtures", dict(fixture, organizerId="other"), "tournament")[0] == 403
            assert sim.request("/internal/fixtures", dict(fixture, attemptId="expired"), "tournament")[0] == 409
            assert sim.request("/internal/fixtures", fixture, "tournament")[0] == 202
            sim.stop()
            sim.start()
            assert sim.request("/internal/fixtures", fixture, "tournament")[0] == 202
            assert sim.query("select count(*) from fixture_facts") == [(2,)]

            for kind, field in (("AppealsClosed", "appealsDue"), ("SolutionsClosed", "solutionsDue")):
                closed = event(kind, s[field])
                sim.send(closed)
                scores.send(closed)
            assert sim.request("/internal/fixtures", fixture, "tournament")[0] == 409
            ready = wait(lambda: result_peer.received(type="ScoresReady"))
            assert ready[0][0]["data"]["rows"] == [dict(teamId="a", score=3), dict(teamId="b", score=0)]
            assert set(scores.query("select distinct json_extract(Envelope,'$.producer') from inbox")) == {
                ("tournament",), ("checking",), ("team",)
            }
        finally:
            sim.stop()
            forms_peer.shutdown()
            forms_peer.server_close()

    print("PASS: Demo isolation, authorization, reordered forms Saga, fixture idempotency, restart and real Scores integration")


if __name__ == "__main__":
    exercise()
