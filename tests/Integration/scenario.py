"""Exercise Tournament, Scores, Simulator and, in full mode, Results over their real APIs."""
import argparse
from http.client import HTTPException
import json
import os
from pathlib import Path
import socket
import ssl
import subprocess
import threading
import time
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen
import uuid

STAND = Path(__file__).resolve().parents[2] / "integration/.stand"
URLS = {"tournament": 5101, "scores": 5102, "results": 5103, "simulator": 5104, "frontend": 8443}


def wait(description, condition, timeout=40):
    until = time.monotonic() + timeout
    while time.monotonic() < until:
        result = condition()
        if result:
            return result
        time.sleep(0.25)
    raise AssertionError(f"Timed out: {description}")


class Stand:
    def __init__(self, *, plain=False):
        self.tokens = dict(line.split("=", 1) for line in (STAND / ".env").read_text().splitlines())
        scheme = "http" if plain else "https"
        self.context = None if plain else ssl.create_default_context(cafile=str(STAND / "ca.crt"))
        self.urls = {name: f"{scheme}://127.0.0.1:{port}" for name, port in URLS.items()}
        self.label = "stand-" + uuid.uuid4().hex[:12]
        self.path = "/tournaments/" + self.label
        self.board = self.path + "/scoreboard"
        self.revision = None

    def open(self, service, path, method="GET", token=None, key=None, revision=None, body=None, timeout=7):
        headers = {}
        if token:
            headers["Authorization"] = "Bearer " + self.tokens[token]
        if key:
            headers["Idempotency-Key"] = self.label + "-" + key
        if revision is not None:
            headers["If-Match"] = f'"{revision}"'
        if body is not None:
            headers["Content-Type"] = "application/json"
        request = Request(self.urls[service] + path, method=method, headers=headers,
                          data=body if isinstance(body, bytes) else json.dumps(body).encode() if body is not None else None)
        try:
            return urlopen(request, context=self.context, timeout=timeout)
        except HTTPError as error:
            return error

    def call(self, service, path, **kwargs):
        with self.open(service, path, **kwargs) as result:
            data = result.read()
            return result.status, json.loads(data) if data and "json" in result.headers.get("Content-Type", "") else data

    def healthy(self, service):
        try:
            status, _ = self.call(service, "/health/ready" if service in ("tournament", "results", "scores", "simulator") else "/health")
            return status == 200
        except (URLError, OSError):
            return False

    def command(self, suffix, key, *, method="POST", body=None, token="ORGANIZER_TOKEN", expected=200):
        path = self.path + suffix if key != "create" else "/tournaments"
        code, result = self.call("tournament", path, method=method, token=token,
                                 key=key, revision=self.revision, body=body)
        assert code == expected, (path, code, result)
        if expected in (200, 201):
            self.revision = result["revision"]

    def state(self):
        code, result = self.call("tournament", self.path, token="ORGANIZER_TOKEN")
        assert code == 200, (code, result)
        self.revision = result["revision"]
        return result

    def delivery(self, destination, status):
        code, response = self.call("tournament", f"/internal/outbox/delivery/{destination}/{status}",
                                   method="POST", key=f"{destination}-{status}",
                                   token="OPERATOR_TOKEN", body={"reason": "Integration scenario"})
        assert code == 202, (code, response)

    def replay_after_restart(self):
        attempt = self.preparation("g1")["attemptId"]
        route = f"/internal/demo/deliveries/{self.label}/g1/{attempt}"
        auth = {"token": "SIMULATOR_DELIVERY"}
        status, events = self.call("simulator", route, **auth)
        assert status == 200 and events and all(e["status"] == "sent" for e in events), (status, events)
        ids = [e["id"] for e in reversed(events)]
        command = uuid.uuid4().hex
        status, _ = self.call("simulator", route, method="POST",
                              body={"commandId": command, "eventIds": ids}, **auth)
        assert status == 202, status

        def confirmed():
            code, batch = self.call("simulator", route + "/" + command, **auth)
            assert code == 200 and [row["id"] for row in batch] == ids, (code, batch)
            return all(row["status"] == "sent" for row in batch)

        wait(f"replay {command} after restart", confirmed)
        print(f"PASS: Simulator redelivered {len(ids)} events in reverse order after restart", flush=True)

    def verify_game_limit(self):
        # The normal g1 configuration replaces this draft before publication.
        limit = 2 * 1024 * 1024
        game = dict(id="g1", type="Math", solutionSeconds=18, appealSeconds=23,
                    modifiers={"normal": 1}, tasks=[
                        dict(id=f"task{i}", statement="Я" * 4096, reference="Ю" * 4096,
                             correct=7, incorrect=0) for i in range(32)])
        data = json.dumps(game, ensure_ascii=True).encode("ascii")
        assert 1024 * 1024 < len(data) < limit
        route = self.path + "/games/g1"
        for size, expected in ((limit, 200), (limit + 1, 413)):
            status, result = self.call("frontend", route, method="PUT", token="ORGANIZER_TOKEN",
                                       key=f"body-{size}", revision=self.revision, body=data.ljust(size))
            assert status == expected, (size, status)
            if status == 200:
                self.revision = result["revision"]
        revision = self.revision
        saved = self.state()
        assert self.revision == revision and saved["games"][0]["config"] == game
        print("PASS: gateway accepts 2 MiB game JSON, rejects one extra byte without changing draft", flush=True)

    def prepare(self, *, check_limits=False):
        self.command("", "create", expected=201, body={
            "id": self.label, "name": "Проверка стенда", "starts": "2090-05-01T10:00:00Z",
            "ends": "2090-05-01T18:00:00Z", "regulation": "SharedCompetition",
            "jury": ["east_02", "chair-17", "west_41"], "senior": "chair-17", "isDemo": True,
        })
        if check_limits:
            self.verify_game_limit()
        for game in ("g1", "g2"):
            self.command(f"/games/{game}", f"configure-{game}", method="PUT", body={
                "id": game, "type": "Math", "solutionSeconds": 18, "appealSeconds": 23,
                "modifiers": {"normal": 1},
                "tasks": [
                    {"id": "task", "statement": "Private", "reference": "Answer", "correct": 7, "incorrect": 2},
                    {"id": "z-extra", "statement": "Unsubmitted", "reference": "Answer", "correct": 3, "incorrect": 0},
                ],
            })
        self.command("/publish", "publish")
        for team in ("a", "b"):
            captain = "captain_" + team
            self.command("/teams", "register-" + team, token=f"CAPTAIN_{team.upper()}_TOKEN", body={
                "id": team, "name": "Team " + team, "captain": captain,
                "members": [captain, team + "1", team + "2", team + "3"],
            })

    def verify_cap_and_saga(self):
        code, _ = self.call("tournament", "/internal/diagnostics", token="ORGANIZER_TOKEN")
        assert code == 403
        self.delivery("scores", "pause")
        try:
            self.command("/start", "start")
            assert self.state()["status"] == "Running"
            assert self.call("scores", self.board)[0] == 404
            code, diagnostics = self.call("tournament", "/internal/diagnostics", token="OPERATOR_TOKEN")
            assert code == 200 and (diagnostics["outbox"]["ready"] + diagnostics["outbox"]["deferred"]) > 0
            assert "scores" in diagnostics["pausedDestinations"]
        finally:
            self.delivery("scores", "resume")
        wait("Scores sees committed Tournament start after delivery resumes",
             lambda: self.call("scores", self.board)[0] == 200)

        self.delivery("forms", "pause")
        try:
            self.command("/games/g1/start", "compensate")
            wait("Saga timeout while Forms delivery is paused",
                 lambda: self.preparation("g1")["phase"] in ("Compensating", "Compensated"), 35)
        finally:
            self.delivery("forms", "resume")
        compensated = wait("both resources released", lambda: self.phase("g1", "Compensated"))
        assert compensated["failure"] == "preparation_timeout"
        assert compensated["scoreboardReleased"] and compensated["formsReleased"]
        print("PASS: publication, registration, CAP projection recovery and Saga compensation", flush=True)

    def preparation(self, game):
        code, body = self.call("tournament", f"{self.path}/games/{game}/preparation", token="ORGANIZER_TOKEN")
        assert code == 200
        return body

    def phase(self, game, phase):
        preparation = self.preparation(game)
        return preparation if preparation["phase"] == phase else None

    def cache_hits(self):
        code, body = self.call("scores", "/internal/diagnostics", token="SCORES_OPERATOR")
        assert code == 200, (code, body)
        return body["cache"]["hits"]

    @staticmethod
    def next_snapshot(stream, version=-1, *, predicate=None, timeout=25):
        expired = threading.Event()
        # A socket read timeout restarts when bytes arrive. Interrupt the read at a
        # fixed deadline even if HTTP chunks and SSE heartbeats keep coming.
        connection = stream.fp.raw._sock

        def interrupt():
            expired.set()
            try:
                connection.shutdown(socket.SHUT_RD)
            except OSError:
                pass

        watchdog = threading.Timer(timeout, interrupt)
        watchdog.daemon = True
        watchdog.start()
        try:
            while not expired.is_set() and (line := stream.readline()):
                if line.startswith(b"data: "):
                    snapshot = json.loads(line[6:])
                    if snapshot["version"] > version and (predicate is None or predicate(snapshot)):
                        if not expired.is_set():
                            return snapshot
                        break
        except (OSError, EOFError, HTTPException) as error:
            if not expired.is_set():
                raise
            raise AssertionError(f"SSE snapshot not received within {timeout}s (after version {version})") from error
        finally:
            watchdog.cancel()
            watchdog.join()

        if expired.is_set():
            raise AssertionError(f"SSE snapshot not received within {timeout}s (after version {version})")
        raise AssertionError("The scoreboard SSE stream closed before an updated snapshot")

    def game(self, number, edge):
        game = f"g{number}"
        self.state()
        began = time.monotonic()
        self.command(f"/games/{game}/start", "start-" + game)
        attempt = wait("Saga success", lambda: self.phase(game, "Succeeded"))
        saga = time.monotonic() - began
        assert self.call("tournament", f"{self.path}/games/{game}/answers")[0] == 404
        with self.open(edge, self.score_route(edge) + "/stream", timeout=25) as stream:
            assert stream.status == 200 and "text/event-stream" in stream.headers["Content-Type"]
            before = self.next_snapshot(stream, predicate=lambda snapshot:
                                        snapshot["games"][number - 1]["status"] == "Running")
            assert before["games"][number - 1]["status"] == "Running"
            for row in before["games"][number - 1]["rows"]:
                assert len(row["tasks"]) == 2 and row["score"] == 0
                assert all(cell["status"] == "NotSubmitted" and cell["points"] == 0 for cell in row["tasks"])
            hits = self.cache_hits()
            code, board = self.call(edge, self.score_route(edge))
            assert code == 200 and board["version"] >= before["version"]
            assert self.cache_hits() > hits
            sent = time.monotonic()
            wait("Simulator fixture accepted", lambda: self.fixture(game), 12)
            wait("Simulator fixture accepted", lambda: self.fixture(game), 12)
            snapshot = self.next_snapshot(stream, before["version"])
            assert snapshot["version"] > before["version"]
            print(f"TIMING {game} Saga {saga:.3f}s, fixture to SSE {time.monotonic()-sent:.3f}s, "
                  f"cache hits delta {self.cache_hits()-hits}", flush=True)

        scored = wait("public Scores snapshot with closed windows and points", lambda: self.scored(number))
        assert [row["score"] for row in scored["rows"]] == [7, 2], scored
        print(f"PASS: {game} Saga, repeat fixture, scores, cache and SSE, attempt {attempt['attemptId']}", flush=True)

    def fixture(self, game):
        code, body = self.call("tournament", f"{self.path}/games/{game}/fixture",
                               method="POST", token="ORGANIZER_TOKEN")
        assert code in (202, 403, 409), (code, body)
        return code == 202

    def score_route(self, service):
        return ("/scores-api" if service == "frontend" else "") + self.board

    def scored(self, number):
        code, board = self.call("scores", self.board)
        if code != 200:
            return None
        game = board["games"][number - 1]
        return game if game["status"] in ("Scored", "Finalized") else None

    def game_finalized(self, number):
        game = f"g{number}"
        path = "/api" + self.path + f"/games/{game}/results"
        code, body = self.call("results", path)
        assert code < 500, (path, code, body)
        if code != 200:
            return None
        assert [(row["score"], row["place"], row["points"]) for row in body["results"]] == [(7, 1, 100), (2, 2, 98)]
        return self.state()["games"][number - 1]["status"] == "Completed"


def verify_results_in_browser(stand, *, complete):
    from playwright.sync_api import expect, sync_playwright

    with sync_playwright() as playwright:
        executable = os.environ.get("STAND_BROWSER_EXECUTABLE")
        browser = (playwright.chromium.launch(executable_path=executable)
                   if executable else playwright.chromium.launch(channel="chromium"))
        try:
            page = browser.new_page()
            official_requests = []
            score_requests = []
            if complete:
                page.add_init_script("""
                    window.testStreams = [];
                    window.EventSource = class extends EventSource {
                        constructor(...args) {
                            super(...args);
                            window.testStreams.push(this);
                        }
                    };
                """)
                page.on("request", lambda request: score_requests.append(request.url)
                        if stand.score_route("frontend") in request.url else None)
            page.on("request", lambda request: official_requests.append(request.url)
                    if f"/results-api/api{stand.path}/" in request.url else None)
            if not complete:
                failed_once = False

                def fail_first_game(route):
                    nonlocal failed_once
                    if failed_once:
                        route.continue_()
                    else:
                        failed_once = True
                        route.fulfill(status=503, body="Results temporarily unavailable")

                game_route = f"/results-api/api{stand.path}/games/g1/results"
                page.route(lambda url: url.endswith(game_route), fail_first_game)
            page.goto(stand.urls["frontend"] + "/")
            picker = page.locator("#tournament-select")
            expect(picker.locator(f'option[value="{stand.label}"]')).to_have_count(1, timeout=15000)
            picker.select_option(stand.label)
            section = page.get_by_role("region", name="Баллы и результаты")
            live = section.get_by_role("heading", name="Онлайн-таблица").locator("..")
            official = section.get_by_role("heading", name="Официальные результаты").locator("..")
            final = official.get_by_role("table", name="Турнирный зачёт")
            entries = [["1", "Team a", "200" if complete else "100", "Да" if complete else ""],
                       ["2", "Team b", "196" if complete else "98", ""]]
            for index, row in enumerate(entries, start=1):
                expect(final.get_by_role("row").nth(index).locator("td")).to_have_text(row, timeout=15000)

            games = ["g1", "g2"] if complete else ["g1"]
            for game in games:
                table = official.get_by_role("table", name=game, exact=True)
                expect(table.get_by_role("row").nth(1).locator("td")).to_have_text(["1", "Team a", "7", "100"], timeout=15000)
                expect(table.get_by_role("row").nth(2).locator("td")).to_have_text(["2", "Team b", "2", "98"])

            if not complete:
                assert failed_once
                assert sum(url.endswith(game_route) for url in official_requests) == 2, official_requests
                # Initial Results read and a concurrent Scores finalization may legitimately
                # require two reads. The game retry must not start a standings polling loop.
                count = sum(url.endswith("/standings") for url in official_requests)
                assert 1 <= count <= 2, official_requests
                print("PASS: Results recovered from a 503 on an official game", flush=True)

            first = live.get_by_role("table", name="g1", exact=True)
            upheld = first.locator('[data-score-status="AppealUpheld"]')
            rejected = first.locator('[data-score-status="AppealRejected"]')
            expect(upheld).to_have_text("7 · Апелляция удовлетворена")
            expect(upheld).to_have_css("background-color", "rgb(215, 240, 221)")
            expect(rejected).to_have_text("2 · Апелляция отклонена")
            expect(rejected).to_have_css("background-color", "rgb(249, 209, 207)")
            expect(rejected).to_have_css("border-top-color", "rgb(179, 37, 41)")
            expect(rejected).to_have_css("border-top-width", "2px")
            expect(first.locator('[data-score-status="NotSubmitted"]')).to_have_text(["0 · Не сдано", "0 · Не сдано"])
            if complete:
                second = live.get_by_role("table", name="g2", exact=True)
                expect(second.locator('[data-score-status="Correct"]')).to_have_css("background-color", "rgb(255, 240, 166)")
                expect(second.locator('[data-score-status="Incorrect"]')).to_have_css("background-color", "rgb(249, 209, 207)")
                assert sum(url.endswith("/standings") for url in official_requests) == 1, official_requests
                for game in games:
                    assert sum(url.endswith(f"/games/{game}/results") for url in official_requests) == 1
                section.get_by_text("Разбор заданий", exact=True).click()
                review = section.get_by_role("table", name="Ответы команды")
                expect(review.get_by_text("Answer", exact=True)).to_have_count(2)
                section.get_by_label("Команда", exact=True).select_option("b")
                section.get_by_label("Только ошибки").check()
                expect(review.get_by_text("Answer", exact=True)).to_have_count(1)
                expect(section.get_by_role("table", name="Статистика игры")).to_contain_text("50%")
                print("PASS: reference answers, error filter and submission statistics", flush=True)
                expect(section.locator('[data-mode="completed"]')).to_be_visible(timeout=10000)
                streams = page.evaluate("""path => window.testStreams
                    .filter(source => source.url.endsWith(path))
                    .map(source => source.readyState)""", stand.score_route("frontend") + "/stream")
                assert streams and all(state == 2 for state in streams), streams
                observed_scores = len(score_requests)
                observed = len(official_requests)
                page.wait_for_timeout(5500)
                assert len(official_requests) == observed, official_requests
                assert observed_scores and len(score_requests) == observed_scores, score_requests
                print("PASS: final scoreboard closes SSE and stops Scores requests", flush=True)
                print("PASS: one official standings GET and one GET per game; no repeat for 5.5s", flush=True)
        finally:
            browser.close()
    if complete:
        print("PASS: browser displays all task states, both official games and the winner at 200:196", flush=True)
    else:
        print("PASS: browser shows the intermediate standings without a winner", flush=True)



def verify_official_when_scores_is_late(stand, *, offline):
    from playwright.sync_api import expect, sync_playwright

    with sync_playwright() as playwright:
        executable = os.environ.get("STAND_BROWSER_EXECUTABLE")
        browser = (playwright.chromium.launch(executable_path=executable)
                   if executable else playwright.chromium.launch(channel="chromium"))
        try:
            page = browser.new_page()
            score_route = stand.score_route("frontend")
            page.route(lambda url: url.endswith(score_route + "/stream"),
                       lambda route: route.fulfill(status=503))
            expected = "200" if offline else "100"
            official_path = f"/results-api/api{stand.path}"
            reads = []
            page.on("request", lambda request: reads.append(request.url)
                    if official_path in request.url else None)
            attempts = 0

            if offline:
                other = Stand(plain=stand.context is None)
                other.prepare()
                page.route(lambda url: url.endswith(score_route), lambda route: route.fulfill(status=503))
                status, tournament = stand.call("tournament", stand.path)
                assert status == 200
                tournament["status"] = "Registration"
                for game in tournament["games"]:
                    game["status"] = "Configured"
                response_phase = "not-registered"

                def tournament_state(route):
                    if response_phase != "completed":
                        route.fulfill(json=tournament)
                    else:
                        route.continue_()

                def results_state(route):
                    if response_phase == "not-registered":
                        route.fulfill(status=404)
                    elif response_phase == "unavailable":
                        route.fulfill(status=503)
                    else:
                        route.continue_()

                page.route(lambda url: url.endswith(stand.path), tournament_state)
                page.route(lambda url: url.endswith(official_path + "/standings"), results_state)
            else:
                status, snapshot = stand.call("scores", stand.board)
                assert status == 200
                snapshot["games"][0]["status"] = "Scored"
                page.route(lambda url: url.endswith(score_route),
                           lambda route: route.fulfill(json=snapshot))
                status, tournament = stand.call("tournament", stand.path)
                assert status == 200
                tournament["games"][0]["status"] = "Running"
                page.route(lambda url: url.endswith(stand.path),
                           lambda route: route.fulfill(json=tournament))
                game_route = official_path + "/games/g1/results"

                def game_pending(route):
                    nonlocal attempts
                    attempts += 1
                    if attempts == 1:
                        route.fulfill(status=409)
                    else:
                        route.continue_()

                def summary_pending(route):
                    if attempts < 2:
                        route.fulfill(json={"status": "Active", "standings": []})
                    else:
                        route.continue_()

                page.route(lambda url: url.endswith(game_route), game_pending)
                page.route(lambda url: url.endswith(official_path + "/standings"), summary_pending)

            page.goto(stand.urls["frontend"] + "/")
            picker = page.locator("#tournament-select")
            expect(picker.locator(f'option[value="{stand.label}"]')).to_have_count(1, timeout=15000)
            if offline:
                picker.select_option("")
                expect(picker).to_have_value("")
                expect(picker).to_be_enabled()
                reads.clear()
                with page.expect_response(
                    lambda response: response.status == 404 and response.url.endswith(official_path + "/standings"),
                    timeout=10000,
                ):
                    picker.select_option(stand.label)
            else:
                picker.select_option(stand.label)
            section = page.get_by_role("region", name="Баллы и результаты")
            official = section.get_by_role("heading", name="Официальные результаты").locator("..")
            final = official.get_by_role("table", name="Турнирный зачёт")
            if offline:
                expect(official.get_by_text("Официальный зачёт ещё формируется.", exact=True)).to_be_visible()
                assert len(reads) == 1 and reads[0].endswith(official_path + "/standings"), reads
                response_phase = "unavailable"
                expect(official.get_by_text("Сервис результатов временно недоступен.", exact=True)).to_be_visible(
                    timeout=10000)
                response_phase = "completed"
            expect(final.get_by_role("row").nth(1).locator("td")).to_have_text(
                ["1", "Team a", expected, "Да" if offline else ""], timeout=20000)
            for game in ("g1", "g2") if offline else ("g1",):
                table = official.get_by_role("table", name=game, exact=True)
                expect(table.get_by_role("row").nth(1).locator("td")).to_have_text(["1", "Team a", "7", "100"])
            if offline:
                expect(page.locator(".scoreboard-connection")).to_have_text("Данные временно недоступны")
                observed = len(reads)
                page.wait_for_timeout(5500)
                assert observed == len(reads), reads
                assert sum(url.endswith("/games/g1/results") for url in reads) == 1, reads
                assert sum(url.endswith("/games/g2/results") for url in reads) == 1, reads
                print("PASS: an open Registration page recovers Results after 503 with Scores offline and stops polling",
                      flush=True)

                switch_route = f"/results-api/api{other.path}/standings"
                held_routes = []
                page.route(lambda url: url.endswith(switch_route), lambda route: held_routes.append(route))
                expect(picker.locator(f'option[value="{other.label}"]')).to_have_count(1)
                with page.expect_request(lambda request: request.url.endswith(switch_route), timeout=6000):
                    picker.select_option(other.label)
                with page.expect_event("requestfailed", predicate=lambda request: request.url.endswith(switch_route),
                                       timeout=6000):
                    picker.select_option(stand.label)
                expect(final.get_by_role("row").nth(1).locator("td")).to_have_text(
                    ["1", "Team a", "200", "Да"], timeout=15000)
                page.wait_for_timeout(4500)
                assert len(held_routes) == 1, len(held_routes)
                held_routes[0].abort()
                print("PASS: switching tournaments cancels the previous official request and retries", flush=True)
            else:
                assert attempts == 2, reads
                print("PASS: Results catches up after 409 while Scores stays Scored", flush=True)
        finally:
            browser.close()

def main(args, *, restart=None):
    stand = Stand(plain=args.plain)
    for service in ("tournament", "scores", "simulator") + (("frontend",) if args.frontend else ()):
        wait(f"{service} healthy", lambda: stand.healthy(service))
    if args.frontend:
        with stand.open("frontend", "/") as page:
            document = page.read()
            assert page.status == 200 and b'/integration/results.js' in document
            assert b'/integration/results.css' in document
        with stand.open("frontend", "/integration/results.js") as asset:
            assert asset.status == 200 and b"EventSource" in asset.read()
        assert stand.call("frontend", "/internal/diagnostics")[0] == 404
    if args.full:
        wait("Results ready", lambda: stand.healthy("results"))
        missing = stand.call("results", "/api" + stand.path + "/standings")
        assert missing[0] == 404, missing
        print("PASS: Results readiness and SQLite schema query", flush=True)
    def saga_totals():
        status, metrics = stand.call("tournament", "/metrics", token="OPERATOR_TOKEN")
        assert status == 200
        values = dict(line.split() for line in metrics.decode().splitlines() if line.startswith("tournament_saga_"))
        return tuple(int(values[f"tournament_saga_{key}_total"]) for key in ("succeeded", "compensated"))

    successes, compensations = saga_totals()
    stand.prepare(check_limits=args.frontend)
    stand.verify_cap_and_saga()
    edge = "frontend" if args.frontend else "scores"
    stand.game(1, edge)
    if restart is None and args.restart_command:
        def restart():
            subprocess.run(args.restart_command, check=True)

    if not args.full:
        if restart:
            before = stand.call("scores", stand.board)
            restart()
            for service in ("tournament", "scores", "simulator"):
                wait(f"{service} healthy after restart", lambda: stand.healthy(service))
            assert stand.call("scores", stand.board) == before
            assert stand.state()["status"] == "Running"
            print("PASS: Tournament, Scores and Simulator restart with persistent state", flush=True)
        return
    wait("GameFinalized reaches Tournament", lambda: stand.game_finalized(1))
    status, intermediate = stand.call("results", "/api" + stand.path + "/standings")
    assert status == 200 and intermediate["status"] == "Active"
    assert [row["totalPoints"] for row in intermediate["standings"]] == [100, 98]
    assert not any(row["isWinner"] for row in intermediate["standings"])
    if args.browser:
        verify_results_in_browser(stand, complete=False)
        verify_official_when_scores_is_late(stand, offline=False)
    game_start = time.monotonic()
    stand.game(2, edge)
    scored_at = time.monotonic()
    wait("GameFinalized reaches Tournament for second game", lambda: stand.game_finalized(2))
    wait("WinnerDetermined reaches Tournament", lambda: stand.state()["status"] == "Completed")
    path = "/api" + stand.path + "/standings"
    status, official = stand.call("results", path)
    assert status == 200 and official["status"] == "Completed"
    assert [row["totalPoints"] for row in official["standings"]] == [200, 196]
    assert [row["teamId"] for row in official["standings"] if row["isWinner"]] == ["a"]
    def completed_scoreboard():
        code, board = stand.call("scores", stand.board)
        return board if code == 200 and board["complete"] else None

    board = wait("both GameFinalized events and WinnerDetermined reach Scores", completed_scoreboard)
    assert [game["status"] for game in board["games"]] == ["Finalized", "Finalized"]
    assert [(row["teamId"], row["score"], row["place"], row["points"]) for row in board["standings"]] == [
        ("a", 200, 1, 100), ("b", 196, 2, 98)]
    print("PASS: Tournament completed and Scores accepted accumulated scores 200/196 and placement points 100/98",
          flush=True)
    assert board["winnerTeamIds"] == ["a"]
    print(f"TIMING second game to winner {time.monotonic()-game_start:.3f}s, "
          f"observed Scored/Finalized to winner {time.monotonic()-scored_at:.3f}s", flush=True)
    assert saga_totals() == (successes + 2, compensations + 1)
    if args.frontend:
        assert stand.call("frontend", "/metrics")[0] == 404
    if args.frontend:
        assert stand.call("frontend", "/results-api" + path) == (200, official)
    if restart:
        restart()
        for service in ("tournament", "scores", "results", "simulator"):
            wait(f"{service} healthy after restart", lambda: stand.healthy(service))
        stand.replay_after_restart()
        assert stand.call("results", path) == (200, official)
        assert stand.state()["status"] == "Completed"
        assert wait("Scores still shows the official totals after restart", completed_scoreboard) == board
        for number in (1, 2):
            assert stand.game_finalized(number)
        print("PASS: both games and final table preserved after restart", flush=True)
    if args.browser:
        verify_results_in_browser(stand, complete=True)
        verify_official_when_scores_is_late(stand, offline=True)
        from sse_capacity import verify_sse_capacity
        verify_sse_capacity()
    print("PASS: official game results, next game, final standings and winner", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--full", action="store_true", help="Require Results and official tournament finalization")
    parser.add_argument("--frontend", action="store_true", help="Check gateway HTML, public routes and SSE")
    parser.add_argument("--browser", action="store_true", help="Check rendered official results in Chromium")
    parser.add_argument("--plain", action="store_true", help="Use HTTP loopback for native processes")
    parser.add_argument("--restart-command", nargs=argparse.REMAINDER, help="Restart services before checking persisted results")
    args = parser.parse_args()
    if args.browser and not (args.frontend and args.full):
        parser.error("--browser requires --frontend and --full")
    main(args)
