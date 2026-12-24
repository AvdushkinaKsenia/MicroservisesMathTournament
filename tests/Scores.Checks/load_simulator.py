"""Reproduce the two-game Simulator/Scores load over authenticated loopback HTTP."""

import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack, closing
import json
import math
import os
from pathlib import Path
import platform
import re
import secrets
import subprocess
import tempfile
import time
import urllib.error
import urllib.request

from check_simulator import Simulator, close_game, forms_reservation, free_port, roster, simulator_start
from score_harness import Peer, event, reserve, running, started, utc

PRESETS = ((10, 10), (50, 20), (100, 25), (128, 32), (500, 25))
POINTS = {"N": 0, "C": 11, "I": -2, "U": 11, "R": -2}
STATUSES = {"N": "NotSubmitted", "C": "Correct", "I": "Incorrect", "U": "AppealUpheld", "R": "AppealRejected"}


def request(base, path, body=None, token=None, timeout=30):
    headers = {"Content-Type": "application/json"}
    if token:
        headers["Authorization"] = "Bearer " + token
    data = json.dumps(body, separators=(",", ":")).encode() if isinstance(body, dict) else body
    try:
        response = urllib.request.urlopen(urllib.request.Request(base + path, data=data, headers=headers), timeout=timeout)
    except urllib.error.HTTPError as error:
        response = error
    with response:
        return response.status, response.read()


def wait_for(predicate, deadline, description):
    while time.monotonic() < deadline:
        if result := predicate():
            return result
        time.sleep(0.1)
    raise AssertionError(f"Deadline exceeded: {description}")


def sse_snapshot(response, deadline):
    while time.monotonic() < deadline:
        line = response.readline()
        if line.startswith(b"data: "):
            return json.loads(line[6:]), len(line)
        if not line:
            break
    raise AssertionError("Expected complete SSE snapshot")


def statistic(metrics, metric):
    values = re.findall(rf"^{re.escape(metric)}(?:\{{[^\n]*?\}})? ([^ \n]+)", metrics, re.MULTILINE)
    return sum(float(value) for value in values)


def cache_misses(metrics):
    return statistic("\n".join(line for line in metrics.splitlines() if 'result="miss"' in line),
                     "scores_scores_cache")


def verify_live_commit(scores, board_path, deadline, complete):
    stream_path = board_path + "/stream"
    with ExitStack() as stack:
        connections = [scores.stream(stream_path) for _ in range(3)]
        for connection, response in connections:
            stack.enter_context(closing(connection))
            stack.enter_context(response)
        first, second, excess = (response for _, response in connections)
        assert first.status == second.status == 200 and excess.status == 429
        initial = sse_snapshot(first, deadline)[0]
        assert initial == sse_snapshot(second, deadline)[0] and not initial["complete"]
        started = time.perf_counter()
        complete()
        new, byte_count = sse_snapshot(first, deadline)
        elapsed = time.perf_counter() - started
        assert new == sse_snapshot(second, deadline)[0] == scores.request(board_path)[1]
        assert new["complete"] and new["version"] > initial["version"]
        first.close()
        connections[0][0].close()

        def reconnected():
            conn, response = scores.stream(stream_path)
            with closing(conn), response:
                return sse_snapshot(response, deadline)[0] if response.status == 200 else None

        assert wait_for(reconnected, deadline, "released SSE slot") == new
        return elapsed, byte_count


def standings(rows, ordering_scores):
    ordered = sorted(rows, key=lambda row: (-ordering_scores[row["teamId"]], row["teamId"]))
    last_score, place = None, 0
    ranked = []
    for index, row in enumerate(ordered, 1):
        rank_score = ordering_scores[row["teamId"]]
        if rank_score != last_score:
            place, last_score = index, rank_score
        ranked.append(dict(row, place=place, points=100 - 2 * (place - 1)))
    return ranked


def check_snapshot(board, game_id, summary):
    game = next(game for game in board["games"] if game["gameId"] == game_id)
    assert game["status"] in ("Scored", "Finalized"), game["status"]
    assert game["taskIds"] == summary["taskIds"]
    assert len(game["rows"]) == len(summary["teams"])
    for row, expected in zip(game["rows"], summary["teams"]):
        assert row["teamId"] == expected["teamId"]
        expected_cells = [
            {"taskId": task, "status": STATUSES[state], "points": POINTS[state]}
            for task, state in zip(summary["taskIds"], expected["outcomes"])
        ]
        assert row["tasks"] == expected_cells, (game_id, row["teamId"])
        assert row["score"] == sum(cell["points"] for cell in expected_cells)


def real_results(stack, dll, peer, scores, deadline):
    base = f"http://127.0.0.1:{free_port()}"
    token = secrets.token_hex(32)
    outgoing = Peer()
    outgoing.token = scores.tokens["results"]
    stack.callback(outgoing.server_close)
    stack.callback(outgoing.shutdown)
    directory = stack.enter_context(tempfile.TemporaryDirectory(prefix="scores-real-results-"))
    env = os.environ | {
        "Results__DatabasePath": str(Path(directory) / "results.db"),
        "Results__ProducerTokens__tournament": token,
        "Results__ProducerTokens__scores": scores.tokens["scores"],
        "Results__Outbox__Destinations__0__Name": "scores",
        "Results__Outbox__Destinations__0__Url": f"http://127.0.0.1:{outgoing.server_port}/scores",
        "Results__Outbox__Destinations__0__BearerToken": outgoing.token,
    }
    log = stack.enter_context(open(Path(directory) / "results.log", "w+b"))
    process = subprocess.Popen([os.environ.get("SCORES_DOTNET", "dotnet"), str(dll), "--urls", base],
                               cwd=dll.parent, env=env, stdout=log, stderr=subprocess.STDOUT,
                               creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0)

    def stop():
        if process.poll() is None:
            process.kill()
        process.wait(timeout=10)

    def ready():
        if process.poll() is not None:
            log.seek(0)
            raise RuntimeError(log.read().decode(errors="replace")[-12000:])
        try:
            return request(base, "/health/ready", timeout=2)[0] == 200
        except OSError:
            return False

    stack.callback(stop)
    wait_for(ready, min(deadline, time.monotonic() + 30), "Results readiness")
    peer.forward = lambda path, payload: request(
        base, "/internal/events", payload, scores.tokens["scores"])[0] if path == "/results" else 202
    return base, token, outgoing


def exercise(args):
    count, task_count = (int(value) for value in args.size.split("x"))
    assert (count, task_count) in PRESETS
    os.environ.update({
        "Scores__LargeGamesEnabled": "true", "Scores__CacheSeconds": "5",
        "Simulator__LoadEnabled": "true", "Simulator__LoadParallelism": str(args.parallelism),
        "Simulator__LoadEventsPerSecond": str(args.rate),
    })
    deadline = time.monotonic() + args.deadline
    ids = [f"team-{i:03d}" for i in range(count)]
    tasks = [f"task-{i:02d}" for i in range(task_count)]
    game_ids = ("g1", "g2")
    board_path = "/tournaments/cup/scoreboard"
    expected_totals = dict.fromkeys(ids, 0)
    all_appeals = set()
    all_ready_ids = set()
    with ExitStack() as stack:
        scores, peer = stack.enter_context(running(simulator_context=True))
        directory = stack.enter_context(tempfile.TemporaryDirectory(prefix="simulator-load-"))
        forms = Peer()
        stack.callback(forms.server_close)
        stack.callback(forms.shutdown)
        sim = Simulator(directory, scores, forms)
        stack.callback(sim.stop)
        sim.start(manual_delivery=True)
        target = real_results(stack, args.results_dll.resolve(), peer, scores, deadline) if args.results_dll else None

        def tournament_event(kind, body, game_id=None):
            if target:
                status, response = request(target[0], "/internal/events", event(kind, body, game_id), target[1])
                assert status == 202, (kind, status, response)

        def official_event(kind, rows, game_id=None):
            if not target:
                scores.send(event(kind, rows, game_id, producer="results"))
                return
            outgoing = target[2]
            deliveries = wait_for(lambda: outgoing.received(type=kind, gameId=game_id), deadline, f"Results outbox {kind}")
            assert len(deliveries) == 1 and deliveries[0][1] == 202
            message = deliveries[0][0]
            assert message["data"] == rows
            status, response = request(scores.url, "/internal/events", outgoing.payloads[message["id"]], scores.tokens["results"])
            assert status == 202, (kind, status, response)

        projection = roster(game_ids)
        projection["data"]["teams"] = [dict(id=team, name=f"Team {i+1}") for i, team in enumerate(ids)]
        scores.send(projection)
        sim.send(event("TournamentStartedForSimulator", dict(teamIds=ids, gameIds=game_ids), game=None))
        sim.send(event("DemoTournamentOwnership", dict(organizerId="owner"), game=None))
        tournament_event("TournamentStartedForResults", dict(teams=projection["data"]["teams"],
                                                              gameIds=game_ids, tiePolicy="SharedCompetition"))
        measurements = []
        for offset, game_id in enumerate(game_ids):
            attempt = f"attempt-{game_id}"
            reservation = reserve(attempt, game_id)
            reservation["data"].update(teamIds=ids, taskIds=tasks)
            forms_event = forms_reservation(attempt, game_id, task_ids=tasks)
            forms_event["data"]["teamIds"] = ids
            start_reserve = time.perf_counter()
            scores.send(reservation)
            sim.send(forms_event)
            wait_for(lambda: peer.received(type="ScoreboardReserved", gameId=game_id) and
                     forms.received(type="FormsReserved", gameId=game_id), deadline, f"both reservations {game_id}")
            reserve_seconds = time.perf_counter() - start_reserve
            start = started(attempt, game_id)
            start["data"].update(tasks=[dict(id=task, correct=11, incorrect=-2) for task in tasks],
                                 modifiers={"normal": 1}, solutionsDue=utc(300), appealsDue=utc(2100))
            scores.send(start)
            sim.send(simulator_start(start))
            tournament_event("GameStartedForResults", {k: start["data"][k] for k in ("solutionsDue", "appealsDue")}, game_id)
            case = dict(game=dict(tournamentId="cup", gameId=game_id, attemptId=attempt, organizerId="owner"),
                        seed=args.seed + offset, correctPercent=args.correct, incorrectPercent=args.incorrect,
                        appealUpheldPercent=args.upheld, appealRejectedPercent=args.rejected,
                        repeatPercent=args.repeat, reorder=args.reorder)
            started_at = time.perf_counter()
            status, data = request(sim.url, "/internal/load-fixtures", case, sim.tokens["tournament"], timeout=120)
            assert status == 200, (status, data)
            summary = json.loads(data)
            if args.restart and offset == 0:
                sim.stop()
                sim.start(manual_delivery=True)
                repeat_status, repeat_data = request(sim.url, "/internal/load-fixtures", case, sim.tokens["tournament"])
                assert repeat_status == 200 and json.loads(repeat_data) == summary
            close_at = time.perf_counter()
            close_game(sim, [scores], start)
            for kind, field in (("SolutionsClosed", "solutionsDue"), ("AppealsClosed", "appealsDue")):
                tournament_event(kind, start["data"][field], game_id)
            denied, _ = request(sim.url, "/internal/load-fixtures", case, sim.tokens["tournament"])
            assert denied == 409, "fixture requests after closing the window must be rejected"
            deliveries = wait_for(lambda: peer.received(type="ScoresReady", gameId=game_id), deadline, f"ScoresReady {game_id}")
            assert len(deliveries) == 1 and deliveries[0][1] == 202, deliveries
            delivered = time.perf_counter()
            ready = deliveries[0][0]
            assert ready["version"] == 2 and ready["id"] not in all_ready_ids
            all_ready_ids.add(ready["id"])
            payload = peer.payloads[ready["id"]]
            if args.payload_dir:
                args.payload_dir.mkdir(parents=True, exist_ok=True)
                (args.payload_dir / f"scores-ready-{game_id}.json").write_bytes(payload)

            expected_rows = []
            seen = set()
            for team in summary["teams"]:
                expected_rows.append(dict(teamId=team["teamId"], score=sum(POINTS[state] for state in team["outcomes"])))
                seen.update((team["teamId"], task) for task, state in zip(tasks, team["outcomes"]) if state in "UR")
            assert not seen.intersection(all_appeals)
            all_appeals.update(seen)
            assert len(seen) == summary["appeals"]
            primary = sum(state != "N" for team in summary["teams"] for state in team["outcomes"])
            assert primary == summary["solutions"] and primary + len(seen) == summary["verdicts"]
            assert ready["data"]["rows"] == expected_rows
            verdict_ids = ready["data"]["appliedVerdicts"]
            assert verdict_ids == sorted(set(verdict_ids)) and len(verdict_ids) == summary["verdicts"]
            seals = sim.query("select envelope from outbox where json_extract(envelope,'$.type')='ChecksSealed' "
                              "and json_extract(envelope,'$.gameId')=?", game_id)
            assert len(seals) == 1 and json.loads(seals[0][0])["data"]["verdictEventIds"] == verdict_ids
            board = scores.request(board_path)[1]
            check_snapshot(board, game_id, summary)
            ranked = standings(expected_rows, {row["teamId"]: row["score"] for row in expected_rows})
            if target:
                path = f"/api/tournaments/cup/games/{game_id}/results"

                def official():
                    code, response = request(target[0], path)
                    return json.loads(response)["results"] if code == 200 else None

                assert wait_for(official, deadline, f"Results finalizes {game_id}") == ranked
            official_event("GameFinalized", ranked, game_id)
            for row in ranked:
                expected_totals[row["teamId"]] += row["points"]
            metrics = scores.metrics("operator")[1]
            measurements.append(dict(
                game=game_id, reserveSeconds=round(reserve_seconds, 3), solutions=primary,
                verdicts=len(verdict_ids), appeals=len(seen), replays=summary["repeatedDeliveries"],
                factsPerSecond=round((primary + len(verdict_ids)) / (delivered - started_at), 1),
                readySecondsAfterClose=round(delivered - close_at, 3), readyBytes=len(payload),
                lowestPlacementPoints=min(row["points"] for row in ranked),
                sqlCommands=statistic(metrics, "scores_scores_sql_commands"),
                snapshotSerializationSeconds=statistic(metrics, "scores_scores_snapshot_seconds_sum"),
                scoresWorkingSet=statistic(metrics, "system_runtime_dotnet_process_memory_working_set"),
                expectedScores=expected_rows))
            print(json.dumps(measurements[-1], separators=(",", ":")), flush=True)

        final = standings([dict(teamId=team, score=score) for team, score in expected_totals.items()], expected_totals)
        commit_latency, commit_bytes = verify_live_commit(scores, board_path, deadline,
                                                          lambda: official_event("WinnerDetermined", final))
        before_expiry = cache_misses(scores.metrics("operator")[1])
        time.sleep(5.1)
        with ThreadPoolExecutor(max_workers=8) as clients:
            def read_snapshot(_):
                begin = time.perf_counter()
                code, payload = request(scores.url, board_path)
                assert code == 200
                return time.perf_counter() - begin, payload

            before = statistic(scores.metrics("operator")[1], "scores_scores_sql_commands")
            snapshots = list(clients.map(read_snapshot, range(16)))
            after = statistic(scores.metrics("operator")[1], "scores_scores_sql_commands")
        assert cache_misses(scores.metrics("operator")[1]) == before_expiry + 1
        versions = [json.loads(payload)["version"] for _, payload in snapshots]
        assert len(set(versions)) == 1
        rendered = json.loads(snapshots[0][1])
        assert rendered["complete"] and rendered["standings"] == final
        assert not any(key in snapshots[0][1] for key in (b"anonymousId", b"juryIds", b"seniorJuryId", b"reference"))
        sse_start = time.perf_counter()
        connection, response = scores.stream(board_path + "/stream")
        with closing(connection), response:
            sse, sse_bytes = sse_snapshot(response, deadline)
            assert sse["version"] == rendered["version"] and sse == rendered
        latencies = sorted(elapsed for elapsed, _ in snapshots)
        print(json.dumps(dict(size=args.size, seed=args.seed, platform=platform.platform(), cpuCount=os.cpu_count(),
                              parallelism=args.parallelism, rate=args.rate, actualResults=bool(target),
                              finalSnapshotBytes=len(snapshots[0][1]), getTrafficBytes=sum(len(body) for _, body in snapshots),
                              sseDataLineBytes=sse_bytes, getP95Ms=round(latencies[math.ceil(.95 * len(latencies))-1] * 1000, 1),
                              sseCommitMs=round(commit_latency*1000, 1), sseCommitDataLineBytes=commit_bytes,
                              sseConnectSnapshotMs=round((time.perf_counter()-sse_start)*1000, 1), getSqlCommands=after-before)),
              flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--size", choices=[f"{x}x{y}" for x, y in PRESETS], default="10x10")
    for name, value in (("seed", 2026), ("correct", 45), ("incorrect", 45), ("upheld", 10), ("rejected", 10),
                        ("repeat", 5), ("parallelism", 32), ("rate", 0), ("deadline", 900)):
        parser.add_argument("--" + name, type=int, default=value)
    parser.add_argument("--reorder", action="store_true")
    parser.add_argument("--restart", action="store_true")
    parser.add_argument("--results-dll", type=Path)
    parser.add_argument("--payload-dir", type=Path)
    exercise(parser.parse_args())


if __name__ == "__main__":
    main()
