
"""Process-level HTTP and SQLite checks for Results Quarantine."""

from contextlib import closing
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
import time
from threading import Thread
from urllib.error import HTTPError
from urllib.parse import urlencode
from urllib.request import Request, urlopen

from results_http import wait_ready


STAMP = "2090-05-01 10:00:00"
MAX_DATE = "9999-12-31 23:59:59"


class IdleHandler(BaseHTTPRequestHandler):
    def do_GET(self):
        self.send_response(200)
        self.end_headers()

    def do_POST(self):
        self.send_response(202)
        self.end_headers()

    def log_message(self, *_):
        pass


def call(base, path, token=None, method="GET", body=None):
    headers = {}

    if token is not None:
        headers["Authorization"] = "Bearer " + token

    data = None

    if body is not None:
        data = json.dumps(body).encode()
        headers["Content-Type"] = "application/json"

    request = Request(
        base + path,
        data=data,
        headers=headers,
        method=method,
    )

    try:
        response = urlopen(request, timeout=10)
    except HTTPError as error:
        response = error

    with response:
        payload = response.read()
        return (
            response.status,
            json.loads(payload) if payload else None,
        )


def quarantine_path(**parameters):
    return "/ops/quarantine/?" + urlencode(parameters)


def seed_quarantine(database, count=137):
    with closing(sqlite3.connect(database)) as connection, connection:
        for index in range(count):
            tournament = f"tournament-{index % 3}"
            game = f"game-{index % 4}"
            original_id = f"origin-{index:03d}"
            conflict_id = f"conflict-{index:064X}"

            last_error = (
                f"Conflicting payload for event ID '{original_id}'."
            )

            payload = json.dumps({
                "id": original_id,
                "type": "ScoresReady",
                "data": {"rows": []},
            })

            fingerprint = f"{index:064X}"

            connection.execute(
                """
                INSERT INTO InboxMessages (
                    Id,
                    Type,
                    Version,
                    Producer,
                    TournamentId,
                    GameId,
                    CorrelationId,
                    OccurredAtUtc,
                    ReceivedAtUtc,
                    PayloadJson,
                    Fingerprint,
                    Status,
                    Attempts,
                    NextAttemptAtUtc,
                    LastError
                )
                VALUES (
                    ?, 'ScoresReady', 2, 'scores',
                    ?, ?, ?, ?, ?, ?, ?,
                    'Quarantined', 0, ?, ?
                )
                """,
                (
                    conflict_id,
                    tournament,
                    game,
                    tournament,
                    STAMP,
                    STAMP,
                    payload,
                    fingerprint,
                    MAX_DATE,
                    last_error,
                ),
            )

        # Отдельные Quarantine-записи, похожие на восстановленные
        # LegacyHistory сообщения. Они не должны теряться в выдаче.
        for index in range(4):
            connection.execute(
                """
                INSERT INTO InboxMessages (
                    Id,
                    Type,
                    Version,
                    Producer,
                    TournamentId,
                    GameId,
                    CorrelationId,
                    OccurredAtUtc,
                    ReceivedAtUtc,
                    PayloadJson,
                    Fingerprint,
                    Status,
                    Attempts,
                    NextAttemptAtUtc,
                    LastError
                )
                VALUES (
                    ?, 'SolutionsClosed', 1, 'tournament',
                    ?, ?, ?, ?, ?, '{}', ?,
                    'Quarantined', 0, ?, ?
                )
                """,
                (
                    f"legacy-bad-{index:03d}",
                    f"legacy-tournament-{index}",
                    "legacy-game",
                    f"legacy-tournament-{index}",
                    STAMP,
                    STAMP,
                    f"{index:064X}",
                    MAX_DATE,
                    "Legacy closure not confirmed by the accepted game deadline.",
                ),
            )

        rows = connection.execute(
            """
            SELECT Id
            FROM InboxMessages
            WHERE Status = 'Quarantined'
            ORDER BY ReceivedAtUtc, Id
            """
        ).fetchall()

    return [row[0] for row in rows]


def assert_bad_parameters(base, token):
    for query in (
        "limit=0",
        "limit=101",
        "limit=abc",
        "limit=",
        "limit=10&limit=20",
        "cursor=bad!",
        "cursor=e30",
        "eventId=",
        "gameId=&tournamentId=tournament-1",
    ):
        status, _ = call(
            base,
            "/ops/quarantine/?" + query,
            token,
        )
        assert status == 400, (query, status)


def assert_filters(base, token):
    # Фильтры tournamentId и gameId комбинируются через AND.
    parameters = {
        "tournamentId": "tournament-1",
        "gameId": "game-2",
        "limit": 100,
    }

    status, body = call(
        base,
        quarantine_path(**parameters),
        token,
    )

    assert status == 200, body
    assert body["items"]

    assert all(
        item["tournamentId"] == "tournament-1"
        and item["gameId"] == "game-2"
        for item in body["items"]
    )

    # Исходный ID находит служебную запись conflict-*.
    status, body = call(
        base,
        quarantine_path(eventId="origin-129"),
        token,
    )

    assert status == 200, body
    assert len(body["items"]) == 1
    assert body["items"][0]["id"].startswith("conflict-")

    # Служебный ID тоже можно указать непосредственно.
    conflict_id = body["items"][0]["id"]

    status, by_service_id = call(
        base,
        quarantine_path(eventId=conflict_id),
        token,
    )

    assert status == 200, by_service_id
    assert [x["id"] for x in by_service_id["items"]] == [conflict_id]

    # Комбинация всех трёх фильтров.
    item = body["items"][0]

    status, combined = call(
        base,
        quarantine_path(
            tournamentId=item["tournamentId"],
            gameId=item["gameId"],
            eventId="origin-129",
        ),
        token,
    )

    assert status == 200, combined
    assert [x["id"] for x in combined["items"]] == [conflict_id]

    print("PASS: tournamentId, gameId and eventId filters", flush=True)


def resolve(base, token, event_id, action="dismiss"):
    return call(
        base,
        f"/ops/quarantine/{event_id}/resolve",
        token,
        method="POST",
        body={
            "action": action,
            "reason": "Process-level Quarantine verification",
        },
    )


def verify_pagination(base, token, database, expected):
    # Без параметров сохраняется прежний размер первой страницы.
    status, default_page = call(
        base,
        "/ops/quarantine/",
        token,
    )

    assert status == 200, default_page
    assert len(default_page["items"]) == 100
    assert "nextCursor" in default_page
    assert default_page["nextCursor"]

    # Берём запись за первой страницей по исходному ID.
    status, selected = call(
        base,
        quarantine_path(eventId="origin-129"),
        token,
    )

    assert status == 200, selected
    assert len(selected["items"]) == 1

    target = selected["items"][0]["id"]

    # Retry конфликтного дубля запрещён.
    status, result = resolve(
        base,
        token,
        target,
        action="retry",
    )

    assert status == 409, (status, result)
    assert result["error"] == "conflicting_duplicate_cannot_be_retried"

    # Dismiss разрешён, но не изменяет официальный результат.
    status, result = resolve(
        base,
        token,
        target,
        action="dismiss",
    )

    assert status == 200, (status, result)
    assert result["status"] == "Resolved"

    with closing(sqlite3.connect(database)) as connection:
        audit_count = connection.execute(
            """
            SELECT COUNT(*)
            FROM InboxResolutionAudits
            WHERE InboxMessageId = ?
              AND Action = 'dismiss'
            """,
            (target,),
        ).fetchone()[0]

    assert audit_count == 1

    # После первого запроса сохраняем курсор первой страницы.
    status, first = call(
        base,
        "/ops/quarantine/?" + urlencode({"limit": 40}),
        token,
    )

    assert status == 200, first
    assert len(first["items"]) == 40
    assert first["nextCursor"]

    seen = [item["id"] for item in first["items"]]

    # Разрешаем запись уже просмотренной страницы.
    # Продолжение по ранее полученному курсору не должно
    # повторить эту запись или пропустить следующие записи.
    previous_page_id = first["items"][0]["id"]

    status, result = resolve(
        base,
        token,
        previous_page_id,
        action="dismiss",
    )

    assert status == 200, (status, result)

    cursor = first["nextCursor"]
    pages = 1

    while cursor:
        status, page = call(
            base,
            "/ops/quarantine/?" + urlencode({
                "limit": 40,
                "cursor": cursor,
            }),
            token,
        )

        assert status == 200, page
        assert len(page["items"]) <= 40

        seen.extend(item["id"] for item in page["items"])

        cursor = page["nextCursor"]
        pages += 1

        assert pages < 10, "Cursor pagination did not terminate"

    # Запись target была разрешена до начала обхода.
    expected_after_target = [
        item for item in expected if item != target
    ]

    assert seen == expected_after_target, (
        "Pagination skipped or duplicated rows",
        len(seen),
        len(expected_after_target),
        seen[:5],
        seen[-5:],
    )

    assert len(seen) == len(set(seen))

    # Последняя страница должна завершать обход.
    assert cursor is None

    with closing(sqlite3.connect(database)) as connection:
        for event_id in (target, previous_page_id):
            status_value = connection.execute(
                "SELECT Status FROM InboxMessages WHERE Id = ?",
                (event_id,),
            ).fetchone()[0]

            assert status_value == "Resolved"

        audit_count = connection.execute(
            """
            SELECT COUNT(*)
            FROM InboxResolutionAudits
            WHERE Action = 'dismiss'
            """
        ).fetchone()[0]

    assert audit_count == 2

    print(
        f"PASS: {len(seen)} rows traversed in {pages} pages without skips or duplicates",
        flush=True,
    )

    return target


def main():
    root = Path(__file__).resolve().parents[1]
    configuration = os.environ.get(
        "RESULTS_TEST_CONFIGURATION",
        "Debug",
    )

    dll = (
        root
        / f"src/Results/bin/{configuration}/net10.0/Results.dll"
    )

    assert dll.exists(), (
        f"Results assembly not found: {dll}. "
        "Build the solution before running this check."
    )

    operator = secrets.token_hex(32)

    with tempfile.TemporaryDirectory(
        prefix="results-quarantine-"
    ) as directory:
        folder = Path(directory)
        database = folder / "results.db"

        with socket.socket() as listener:
            listener.bind(("127.0.0.1", 0))
            base = f"http://127.0.0.1:{listener.getsockname()[1]}"

        env = os.environ | {
            "Results__DatabasePath": str(database),
            "Results__Operator__ApiKey": operator,
            "Results__Outbox__PollingIntervalSeconds": "1",
        }

        with tempfile.TemporaryFile() as log:
            def start():
                process = subprocess.Popen(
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

                wait_ready(process, base)
                return process

            process = start()

            try:
                # Неавторизованный доступ закрыт.
                status, _ = call(base, "/ops/quarantine/")
                assert status == 401

                status, _ = call(
                    base,
                    "/ops/quarantine/example/resolve",
                    method="POST",
                    body={
                        "action": "dismiss",
                        "reason": "unauthorized",
                    },
                )

                assert status == 401

                expected = seed_quarantine(database)

                assert len(expected) > 100

                # Все записи имеют одинаковое ReceivedAtUtc.
                # Порядок должен определяться вторым ключом Id.
                assert expected == sorted(expected)

                assert_bad_parameters(base, operator)
                assert_filters(base, operator)

                target = verify_pagination(
                    base,
                    operator,
                    database,
                    expected,
                )

                # Проверяем повтор той же команды после рестарта.
                process.kill()
                process.wait(timeout=15)

                process = start()

                status, result = resolve(
                    base,
                    operator,
                    target,
                    action="dismiss",
                )

                assert status == 409, (status, result)
                assert result["error"] == "event_is_not_quarantined"
                assert result["status"] == "Resolved"

                with closing(sqlite3.connect(database)) as connection:
                    audit_count = connection.execute(
                        """
                        SELECT COUNT(*)
                        FROM InboxResolutionAudits
                        WHERE InboxMessageId = ?
                          AND Action = 'dismiss'
                        """,
                        (target,),
                    ).fetchone()[0]

                assert audit_count == 1

                # Разрешённые события больше не выдаются в Quarantine.
                status, result = call(
                    base,
                    quarantine_path(eventId="origin-129"),
                    operator,
                )

                assert status == 200, result
                assert result["items"] == []

                print(
                    "PASS: operator authorization, conflict ID lookup, "
                    "audit, restart idempotency and Quarantine pagination",
                    flush=True,
                )

            except Exception:
                log.seek(0)
                print(
                    log.read().decode(errors="replace")[-8000:],
                    flush=True,
                )
                raise

            finally:
                if process.poll() is None:
                    process.kill()

                process.wait(timeout=15)


if __name__ == "__main__":
    main()
