"""Exercise the actual Scores subscription limit through the browser and the public gateway."""
from contextlib import ExitStack
import os
import time

from scenario import Stand, wait


def verify_sse_capacity():
    from playwright.sync_api import expect, sync_playwright

    stand = Stand()
    stand.prepare()
    stand.command("/start", "start")
    wait("Scores projection for the SSE capacity check", lambda: stand.call("scores", stand.board)[0] == 200)
    route = stand.score_route("frontend")
    results_route = f"/results-api/api{stand.path}/"
    limit = int(os.environ.get("STAND_SSE_LIMIT", "16"))
    assert limit >= 2

    def open_stream():
        return stand.open("frontend", route + "/stream", timeout=25)

    with sync_playwright() as playwright, ExitStack() as stack:
        executable = os.environ.get("STAND_BROWSER_EXECUTABLE")
        browser = (playwright.chromium.launch(executable_path=executable)
                   if executable else playwright.chromium.launch(channel="chromium"))
        stack.callback(browser.close)

        def viewer():
            page = browser.new_page()
            logs = {"get": [], "sse": [], "429": [], "results": [], "http_bytes": []}
            def requested(request):
                if request.url.endswith(route):
                    logs["get"].append(time.monotonic())
                elif request.url.endswith(route + "/stream"):
                    logs["sse"].append(time.monotonic())
                elif results_route in request.url:
                    logs["results"].append(time.monotonic())

            def finished(request):
                response = request.response()
                if (request.url.endswith(route) or results_route in request.url or
                        (request.url.endswith(route + "/stream") and response and response.status == 429)):
                    sizes = request.sizes()
                    logs["http_bytes"].append(sum(sizes.values()))

            def responded(response):
                if response.url.endswith(route + "/stream") and response.status == 429:
                    logs["429"].append(time.monotonic())

            page.on("request", requested)
            page.on("response", responded)
            page.on("requestfinished", finished)
            page.goto(stand.urls["frontend"] + "/")
            picker = page.locator("#tournament-select")
            expect(picker.locator(f'option[value="{stand.label}"]')).to_have_count(1, timeout=15000)
            picker.select_option(stand.label)
            status = page.locator(".scoreboard-connection")
            return page, status, logs

        def holder():
            stream = stack.enter_context(open_stream())
            assert stream.status == 200
            snapshot = stand.next_snapshot(stream)
            return stream, snapshot["version"]

        # Start below the limit, then fill every slot with real connections.
        holders = [holder() for _ in range(limit // 2)]
        live, live_status, live_logs = viewer()
        expect(live_status).to_have_text("Прямой эфир")
        holders.extend(holder() for _ in range(limit - 1 - len(holders)))
        retries_started = time.monotonic()
        extra = [viewer() for _ in range(3)]
        for _, status, _ in extra:
            expect(status).to_have_text("Периодическое обновление")
        deadline = time.monotonic() + 16
        while not all(len(log["429"]) >= 2 and len(log["get"]) >= 2 for _, _, log in extra):
            assert time.monotonic() < deadline, extra
            live.wait_for_timeout(100)
        intervals = [log["sse"][1] - log["sse"][0] for _, _, log in extra]
        assert all(3 <= interval <= 7 for interval in intervals), intervals
        assert max(intervals) - min(intervals) >= 0.02, intervals
        fallback_gets = sum(len(log["get"]) for _, _, log in extra)
        fallback_429s = sum(len(log["429"]) for _, _, log in extra)
        fallback_results = sum(len(log["results"]) for _, _, log in extra)
        fallback_bytes = sum(sum(log["http_bytes"]) for _, _, log in extra)
        live_gets = len(live_logs["get"])
        live_results = len(live_logs["results"])
        live_bytes = sum(live_logs["http_bytes"])
        observation_seconds = time.monotonic() - retries_started

        stand.state()
        stand.command("/games/g1/start", "capacity-game")
        wait("capacity scenario Saga", lambda: stand.phase("g1", "Succeeded"))
        # Arm only after selection. The initial page may show a different, completed cup.
        # Both endpoints of the measurement use the same tab's monotonic clock.
        for page in [live, *(entry[0] for entry in extra)]:
            expect(page.locator("#tournament-select")).to_have_value(stand.label)
            expect(page.locator('[data-score-status="AppealUpheld"]')).to_have_count(0)
            page.evaluate("""label => {
                const started = performance.now();
                const observer = new MutationObserver(() => {
                    if (document.querySelector('#tournament-select').value !== label) return;
                    if (document.querySelector('[data-score-status="AppealUpheld"]')) {
                        window.appealDelay = (performance.now() - started) / 1000;
                        observer.disconnect();
                    }
                });
                observer.observe(document, {childList: true, subtree: true});
            }""", stand.label)
        wait("capacity scenario Simulator fixture", lambda: stand.fixture("g1"), 12)
        delays = []
        for page, status, _ in extra:
            expect(page.locator('[data-score-status="AppealUpheld"]')).to_have_text(
                "7 · Апелляция удовлетворена", timeout=18000)
            delays.append(page.wait_for_function("window.appealDelay", timeout=3000).json_value())
            expect(status).to_have_text("Периодическое обновление")
        expect(live.locator('[data-score-status="AppealUpheld"]')).to_have_count(1)
        live_delay = live.wait_for_function("window.appealDelay", timeout=3000).json_value()
        assert min(live_delay, *delays) >= 0, (live_delay, delays)
        for stream, initial in holders:
            stand.next_snapshot(stream, initial, predicate=lambda snapshot:
                                snapshot["games"][0]["rows"][0]["score"] == 7)

        # Keep one fallback viewer so it has exclusive access to the released slot.
        recovered, status, log = extra[0]
        for page, _, _ in extra[1:]:
            page.close()
        released_at = time.monotonic()
        holders[0][0].close()
        expect(status).to_have_text("Прямой эфир", timeout=25000)
        recovery = time.monotonic() - released_at
        get_count = len(log["get"])
        live_get_count = len(live_logs["get"])
        recovered.wait_for_timeout(5500)
        assert len(log["get"]) == get_count
        assert len(live_logs["get"]) == live_get_count

        # Exercise pagehide while the browser is still available for request observation.
        recovered.evaluate("""() => {
            window.dispatchEvent(new PageTransitionEvent('pagehide'));
            const selector = document.querySelector('#tournament-select');
            selector.append(new Option('Background update', 'background-update'));
        }""")
        get_count, sse_count = len(log["get"]), len(log["sse"])
        recovered.wait_for_timeout(5500)
        assert len(log["get"]) == get_count and len(log["sse"]) == sse_count
        recovered.close()
        live.close()
        for stream, _ in holders:
            stream.close()
        with ExitStack() as after:
            for _ in range(limit):
                stream = after.enter_context(open_stream())
                assert stream.status == 200, "Closed pages must release all their subscriptions"
            with open_stream() as overflow:
                assert overflow.status == 429
        print(
            f"PASS: SSE with {limit // 2 + 1} and {limit + len(extra)} viewers; {limit} live slots. "
            f"Three fallback pages: {fallback_gets} scoreboard GET, {fallback_results} Results GET, "
            f"{fallback_429s} HTTP 429 and {fallback_bytes} HTTP bytes (headers and bodies; no open SSE) "
            f"in {observation_seconds:.1f}s; retry intervals {[round(value, 2) for value in intervals]}s; "
            f"one live page: {live_gets} scoreboard GET, {live_results} Results GET, {live_bytes} HTTP bytes; "
            f"update delays fallback {[round(value, 2) for value in delays]}s, live {live_delay:.2f}s; "
            f"SSE recovered in {recovery:.2f}s; no GET for 5.5s after recovery.",
            flush=True,
        )
