
"""Run a real Results process against controlled HTTP endpoints and a private SQLite file."""
from contextlib import closing, contextmanager
from datetime import datetime, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import secrets
import socket
import sqlite3
import subprocess
import tempfile
from threading import Event, Thread
import time
from urllib.error import HTTPError
from urllib.request import Request, urlopen

from results_http import wait_ready


class Peer(BaseHTTPRequestHandler):
    def do_GET(self):
        self.server.followed.set()
        self.send_response(200)
        self.end_headers()

    def do_POST(self):
        body = self.rfile.read(int(self.headers["Content-Length"]))

        if self.path == "/redirect-target":
            self.do_GET()
            return

        key = json.loads(body)["id"]
        self.server.calls.append((key, self.path, body, time.time()))

        status = 202

        if key == "slow" and self.path == "/tournament":
            self.server.started.set()

            if not self.server.release.wait(24):
                self.server.expired.set()
                status = 503

        elif key.startswith("redirect-"):
            status = int(key.split("-")[1])

        elif (
            key.startswith("auto-")
            and self.path == "/tournament"
            and not self.server.ready.is_set()
        ):
            status = 503

        self.send_response(status)

        if 300 <= status < 400:
            self.send_header("Location", "/redirect-target")

        self.end_headers()

    def log_message(self, *_):
        pass


@contextmanager
def process(folder, server, operator, recipients, attempts=1):
    root = Path(__file__).resolve().parents[1]
    configuration = os.environ.get("RESULTS_TEST_CONFIGURATION", "Debug")

    dll = root / f"src/Results/bin/{configuration}/net10.0/Results.dll"

    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        base = f"http://127.0.0.1:{listener.getsockname()[1]}"

    env = os.environ | {
        "Results__DatabasePath": str(folder / "results.db"),
        "Results__Operator__ApiKey": operator,
        "Results__Outbox__MaxAttempts": str(attempts),
        "Results__Outbox__AttemptTimeoutSeconds": "26",
        "Results__Outbox__InitialRetryDelaySeconds": "8",
        "Results__Outbox__PollingIntervalSeconds": "1",
    }

    for index, name in enumerate(recipients):
        prefix = f"Results__Outbox__Destinations__{index}__"

        env[prefix + "Name"] = name
        env[prefix + "Url"] = (
            f"http://127.0.0.1:{server.server_port}/{name}"
        )
        env[prefix + "BearerToken"] = secrets.token_hex(24)

    with tempfile.TemporaryFile() as log:
        proc = subprocess.Popen(
            [
                os.environ.get("DOTNET_HOST_PATH", "dotnet"),
                str(dll),
                "--urls",
                base,
            ],
            cwd=dll.parent,
            env=env,
            stdout=log,
            stderr=subprocess.STDOUT,
        )

        try:
            wait_ready(proc, base)
            yield base

        finally:
            proc.kill()
            proc.wait(timeout=10)


def seed(db, key, recipients, server, status="Pending"):
    """
    Seed only the transport queue.

    DestinationUrl is mandatory for the production OutboxPublisher.
    The publisher sends requests using the URL persisted in OutboxDeliveries,
    so the test must populate this field when creating delivery records.
    """

    stamp = "2026-01-01 00:00:00"

    with db:
        db.execute(
            "INSERT INTO OutboxMessages "
            "(Id, Type, Version, Producer, TournamentId, CorrelationId, "
            "PayloadJson, Status, Attempts, CreatedAtUtc, NextAttemptAtUtc) "
            "VALUES (?, 'WinnerDetermined', 1, 'results', 'cup', 'cup', ?, ?, 0, ?, ?)",
            (
                key,
                json.dumps({"id": key}),
                status,
                stamp,
                stamp,
            ),
        )

        db.executemany(
            "INSERT INTO OutboxDeliveries "
            "(EventId, Destination, DestinationUrl, Status, Attempts, NextAttemptAtUtc) "
            "VALUES (?, ?, ?, ?, 0, ?)",
            [
                (
                    key,
                    name,
                    f"http://127.0.0.1:{server.server_port}/{name}",
                    status,
                    stamp,
                )
                for name in recipients
            ],
        )


def states(db, key):
    return {
        name: (status, attempts, due)
        for name, status, attempts, due in db.execute(
            "SELECT Destination, Status, Attempts, NextAttemptAtUtc "
            "FROM OutboxDeliveries WHERE EventId=?",
            (key,),
        )
    }


def wait_for(db, key, expected, deadline):
    while True:
        rows = states(db, key)

        if all(
            rows.get(name, (None,))[0] == status
            for name, status in expected.items()
        ):
            return rows

        if time.monotonic() >= deadline:
            raise AssertionError(
                f"{key}: expected {expected}, observed {rows}"
            )

        time.sleep(0.05)


def ops(base, token, path, status=200, method="GET"):
    request = Request(
        base + "/ops/outbox/" + path,
        method=method,
        headers={"Authorization": "Bearer " + token},
    )

    try:
        response = urlopen(request, timeout=5)

    except HTTPError as error:
        response = error

    with response:
        assert response.status == status, (path, response.status)
        return json.load(response)


def verify_independence(db, server):
    deadline = time.monotonic() + 16

    seed(db, "slow", ["scores", "tournament"], server)

    try:
        assert server.started.wait(7), (
            "Tournament request did not start"
        )

        wait_for(
            db,
            "slow",
            {"scores": "Published"},
            deadline,
        )

        seed(db, "fresh", ["scores"], server)

        wait_for(
            db,
            "fresh",
            {"scores": "Published"},
            deadline,
        )

        assert (
            not server.expired.is_set()
            and states(db, "slow")["tournament"][0] == "Pending"
        )

    finally:
        server.release.set()

    wait_for(
        db,
        "slow",
        {"tournament": "Published"},
        deadline,
    )

    print(
        "PASS: Scores accepted a second batch while Tournament was still waiting",
        flush=True,
    )


def verify_pages(db, base, operator, server):
    expected = [
        (f"page-{n:03}", name)
        for n in range(160)
        for name in ("scores", "tournament")
    ]

    for n in range(160):
        seed(
            db,
            f"page-{n:03}",
            ["tournament", "scores"],
            server,
            "DeadLetter",
        )

    assert len(
        ops(base, operator, "dead-letter")["items"]
    ) == 100

    for invalid in (
        "limit=0",
        "limit=101",
        "limit=bad",
        "cursor=bad!",
        "cursor=e30",
    ):
        ops(
            base,
            operator,
            "dead-letter?" + invalid,
            400,
        )

    seen = []
    path = "dead-letter?limit=37"

    for index in range(10):
        page = ops(base, operator, path)

        seen.extend(
            (item["id"], item["destination"])
            for item in page["items"]
        )

        assert len(page["items"]) <= 37

        if index == 0:
            key, name = seen[-1]

            ops(
                base,
                operator,
                f"{key}/retry?destination={name}",
                202,
                "POST",
            )

        if not page.get("nextCursor"):
            break

        path = (
            "dead-letter?limit=37&cursor="
            + page["nextCursor"]
        )

    assert seen == expected, (
        len(seen),
        seen[:4],
        seen[-4:],
    )

    print(
        "PASS: 320 tied DeadLetter rows, validated cursors and retry at page boundary",
        flush=True,
    )


def verify_redirects(db, server):
    deadline = time.monotonic() + 15

    for code in (301, 302, 307, 308):
        key = f"redirect-{code}"

        seed(db, key, ["scores"], server)

        wait_for(
            db,
            key,
            {"scores": "DeadLetter"},
            deadline,
        )

        assert not server.followed.is_set(), code

        assert (
            db.execute(
                "SELECT Status FROM OutboxMessages WHERE Id=?",
                (key,),
            ).fetchone()
            == ("DeadLetter",)
        )

    print(
        "PASS: HTTP 301/302/307/308 rejected without contacting redirect target",
        flush=True,
    )



def verify_retry(db, folder, server, operator, restart):
    key = "auto-restart" if restart else "auto-live"

    server.ready.clear()
    deadline = time.monotonic() + 40

    with process(
        folder,
        server,
        operator,
        ["tournament", "scores"],
        attempts=3,
    ):
        seed(
            db,
            key,
            ["tournament", "scores"],
            server,
        )

        while True:
            rows = states(db, key)

            if (
                rows["scores"][0] == "Published"
                and rows["tournament"][:2] == ("Pending", 1)
            ):
                break

            assert time.monotonic() < deadline, (key, rows)
            time.sleep(0.05)

        # .NET может сохранять 7 знаков дробной части секунды,
        # а Python datetime поддерживает 6.
        due_value = rows["tournament"][2]

        if "." in due_value:
            date_part, fraction = due_value.split(".", 1)
            fraction = "".join(
                char for char in fraction if char.isdigit()
            )[:6]

            due_datetime = datetime.strptime(
                f"{date_part}.{fraction}",
                "%Y-%m-%d %H:%M:%S.%f",
            )
        else:
            due_datetime = datetime.fromisoformat(due_value)

        due = due_datetime.replace(
            tzinfo=timezone.utc
        ).timestamp()

        assert due > time.time(), rows

        server.ready.set()

        if not restart:
            wait_for(
                db,
                key,
                {"tournament": "Published"},
                deadline,
            )

    if restart:
        with process(
            folder,
            server,
            operator,
            ["tournament", "scores"],
            attempts=3,
        ):
            assert states(db, key) == rows, (
                key,
                states(db, key),
            )

            wait_for(
                db,
                key,
                {"tournament": "Published"},
                deadline,
            )

    calls = [
        call
        for call in server.calls
        if call[0] == key
    ]

    assert sorted(
        call[1] for call in calls
    ) == [
        "/scores",
        "/tournament",
        "/tournament",
    ], calls

    assert (
        len({call[2] for call in calls}) == 1
        and calls[-1][3] >= due
    ), calls

    assert (
        states(db, key)["tournament"][:2]
        == ("Published", 2)
    )

    assert (
        db.execute(
            "SELECT Status FROM OutboxMessages WHERE Id=?",
            (key,),
        ).fetchone()
        == ("Published",)
    )

    print(
        f"PASS: automatic 503 retry with restart={restart} "
        "preserved deadline, payload and successful recipient",
        flush=True,
    )



def run():
    operator = secrets.token_hex(32)

    with (
        tempfile.TemporaryDirectory() as directory,
        ThreadingHTTPServer(("127.0.0.1", 0), Peer) as server,
    ):
        folder = Path(directory)

        server.calls = []

        (
            server.started,
            server.release,
            server.expired,
            server.ready,
            server.followed,
        ) = (Event() for _ in range(5))

        Thread(
            target=server.serve_forever,
            daemon=True,
        ).start()

        try:
            with closing(
                sqlite3.connect(folder / "results.db")
            ) as db:

                with process(
                    folder,
                    server,
                    operator,
                    ["scores", "tournament"],
                ) as base:

                    verify_independence(db, server)

                    verify_pages(
                        db,
                        base,
                        operator,
                        server,
                    )

                    verify_redirects(db, server)

                seed(
                    db,
                    "orphan",
                    [],
                    server,
                )

                seed(
                    db,
                    "removed",
                    ["tournament", "scores"],
                    server,
                )

                with db:
                    db.execute(
                        "UPDATE OutboxDeliveries "
                        "SET Status='Published' "
                        "WHERE EventId='removed' "
                        "AND Destination='scores'"
                    )

                with process(
                    folder,
                    server,
                    operator,
                    [],
                ) as base:

                    assert (
                        states(db, "orphan")[""][0]
                        == "DeadLetter"
                    )

                    assert (
                        states(db, "removed")["tournament"][0]
                        == "DeadLetter"
                    )

                    ops(
                        base,
                        operator,
                        "orphan/retry",
                        409,
                        "POST",
                    )

                    ops(
                        base,
                        operator,
                        "removed/retry?destination=tournament",
                        409,
                        "POST",
                    )

                with process(
                    folder,
                    server,
                    operator,
                    ["scores", "tournament"],
                ) as base:

                    assert (
                        states(db, "orphan")[""][0]
                        == "DeadLetter"
                    )

                    assert (
                        states(db, "removed")["scores"][0]
                        == "Published"
                    )

                    ops(
                        base,
                        operator,
                        "removed/retry?destination=tournament",
                        202,
                        "POST",
                    )

                    ops(
                        base,
                        operator,
                        "orphan/retry",
                        202,
                        "POST",
                    )

                    deadline = time.monotonic() + 12

                    wait_for(
                        db,
                        "orphan",
                        {
                            "scores": "Published",
                            "tournament": "Published",
                        },
                        deadline,
                    )

                    wait_for(
                        db,
                        "removed",
                        {"tournament": "Published"},
                        deadline,
                    )

                    assert [
                        c[1]
                        for c in server.calls
                        if c[0] == "removed"
                    ] == ["/tournament"]

                print(
                    "PASS: explicit recovery after missing routes "
                    "and removed destinations",
                    flush=True,
                )

                for restart in (False, True):
                    verify_retry(
                        db,
                        folder,
                        server,
                        operator,
                        restart,
                    )

        finally:
            server.shutdown()


if __name__ == "__main__":
    run()
