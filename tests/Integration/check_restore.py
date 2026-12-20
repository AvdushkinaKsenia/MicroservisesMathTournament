"""Run only on a disposable full demo stand immediately after scenario.py."""
import os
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
    with tempfile.TemporaryDirectory() as work:
        folder = Path(work) / "snapshot"
        snapshot(folder, source)
        project = restore(folder)
        try:
            for action in (("up", "-d", "--wait", "--no-build", "tournament", "scores", "results", "simulator"),
                           ("restart", "tournament", "scores", "results", "simulator")):
                compose(project, *action)
                for service in ("tournament", "scores", "results", "simulator"):
                    wait(service + " restored", lambda: stand.healthy(service))
                assert read(stand, path) == before
            print("PASS: verified restored tournament, scoreboard and standings 200/196 after another restart")
        finally:
            compose(project, "down", "--volumes")


if __name__ == "__main__":
    check()
