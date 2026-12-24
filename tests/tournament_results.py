"""Verify game windows, buffered results, and completion with a real Tournament process."""

from datetime import datetime, timezone
import os
from pathlib import Path
import secrets
import sys
import tempfile
import threading
import time
import uuid

sys.dont_write_bytecode = True
from tournament_http import expect, launch, stop
from tournament_saga import IntegrationProbe, tournament_environment, wait_for


CUP = "/tournaments/cup"


def configure(base, tokens, *, is_demo=False, windows=((3, 10), (2, 2))):
    owner = tokens["owner"]
    expect(base, 201, "POST", "/tournaments", token=owner, key="create", body={
        "id": "cup", "name": "Closing Cup", "starts": "2027-01-01T10:00:00Z",
        "ends": "2027-01-01T14:00:00Z", "regulation": "Tournament rules",
        "jury": ["jury-a", "jury-b"], "senior": "jury-b", "isDemo": is_demo,
    })
    for index, (solutions, appeals) in enumerate(windows, start=1):
        game_id = f"g{index}"
        expect(base, 200, "PUT", f"{CUP}/games/{game_id}", token=owner, key=f"configure-{index}",
               revision=index, body={
                   "id": game_id, "type": "Algebra", "solutionSeconds": solutions, "appealSeconds": appeals,
                   "modifiers": {"normal": 1},
                   "tasks": [{"id": "task", "statement": "Question", "reference": "Answer",
                              "correct": 10, "incorrect": 0}],
               })
    expect(base, 200, "POST", CUP + "/publish", token=owner, key="publish", revision=3)
    for index, team in enumerate(("a", "b"), start=4):
        actor = f"captain-{team}"
        expect(base, 200, "POST", CUP + "/teams", token=tokens[actor], key=f"register-{team}",
               revision=index, body={"id": team, "name": f"Team {team}", "captain": actor,
                                     "members": [actor, f"{team}1", f"{team}2", f"{team}3"]})
    expect(base, 200, "POST", CUP + "/start", token=owner, key="tournament-start", revision=6)


def exercise(dotnet, assembly, scratch, probe, replies, *, invalid_early=False, correction=False):
    tokens = {name: secrets.token_hex(32) for name in ("owner", "captain-a", "captain-b", "operator")}
    environment = tournament_environment(scratch, probe, replies, tokens)
    environment["TournamentAuth__Actors__operator__Role"] = "Operator"
    first_places = [{"teamId": "a", "score": 10, "place": 1, "points": 100},
                    {"teamId": "b", "score": 0, "place": 2, "points": 98}]
    final_places = [{"teamId": "a", "score": 200, "place": 1, "points": 100},
                    {"teamId": "b", "score": 196, "place": 2, "points": 98}]
    process = None
    log_path = scratch / "results.log"
    try:
        with log_path.open("wb") as log:
            process, base = launch(dotnet, assembly, scratch, environment, log)
            configure(base, tokens)

            def tournament():
                return expect(base, 200, "GET", CUP, token=tokens["owner"])

            def game(game_id):
                return next(item for item in tournament()["games"] if item["config"]["id"] == game_id)

            def event(producer, kind, game_id, data, *, status=202, token=None, identifier=None, code=None):
                message = {
                    "id": identifier or uuid.uuid4().hex, "version": 1, "type": kind, "producer": producer,
                    "tournamentId": "cup", "gameId": game_id, "correlationId": "cup",
                    "causationId": None, "occurredAt": datetime.now(timezone.utc).isoformat(), "data": data,
                }
                expect(base, status, "POST", "/internal/events", token=token or replies[producer],
                       body=message, code=code)
                return message

            def delivery(kind, game_id):
                return wait_for(
                    lambda: [message for message in probe.messages(kind) if message["gameId"] == game_id],
                    lambda messages: len(messages) >= 2, f"{kind} for {game_id} sent to Scores and Results")

            def start_game(game_id):
                expect(base, 200, "POST", f"{CUP}/games/{game_id}/start", token=tokens["owner"],
                       key=f"start-{game_id}", revision=tournament()["revision"])
                reserve = wait_for(lambda: [msg for msg in probe.messages("ReserveScoreboard") if msg["gameId"] == game_id],
                                   bool, f"scoreboard reserve for {game_id}")[0]
                attempt_id = reserve["data"]["attemptId"]
                event("scores", "ScoreboardReserved", game_id, {"attemptId": attempt_id})
                wait_for(lambda: probe.messages("ReserveForms", attempt_id), bool, f"forms reserve for {game_id}")
                event("forms", "FormsReserved", game_id, {"attemptId": attempt_id})
                return wait_for(lambda: game(game_id), lambda value: value["status"] == "Running", "running game")

            answers = CUP + "/games/g1/answers"
            expect(base, 404, "GET", answers)
            started = start_game("g1")
            expect(base, 404, "GET", answers)
            assert not started["solutionsClosed"] and not started["appealsClosed"]
            event("results", "GameFinalized", "g1", first_places, status=401,
                  token=replies["scores"], code="integration_authentication_required")
            event("results", "GameFinalized", "g1", [first_places[0], {**first_places[1], "teamId": "unknown"}],
                  status=409, code="incomplete_result_teams")
            missing_points = {key: value for key, value in first_places[0].items() if key != "points"}
            event("results", "GameFinalized", "g1", [missing_points, first_places[1]], status=400,
                  code="invalid_standings")
            event("results", "GameFinalized", "g2", first_places, status=409, code="game_not_started")
            legacy = [dict(row, points=row["score"]) for row in final_places]
            for invalid in ([legacy[0], final_places[1]], [dict(final_places[0], points=99), final_places[1]]):
                event("results", "WinnerDetermined", None, invalid, status=409, code="official_winner_points_mismatch")
            wrong_totals = [dict(final_places[0], score=201), dict(final_places[1], score=195)]
            if invalid_early:
                winner = event("results", "WinnerDetermined", None, wrong_totals)
                duplicate = event("results", "WinnerDetermined", None, list(reversed(wrong_totals)))
            else:
                winner = event("results", "WinnerDetermined", None, legacy)
                event("results", "WinnerDetermined", None, final_places)
                expect(base, 409, "POST", "/internal/events", token=replies["results"],
                       body={**winner, "data": final_places}, code="event_id_payload_conflict")
            event("results", "WinnerDetermined", None, [dict(final_places[0], points=99), final_places[1]],
                  status=409, code="official_winner_points_mismatch")
            finalized = event("results", "GameFinalized", "g1", first_places)
            event("results", "GameFinalized", "g1", [dict(first_places[0], points=99), first_places[1]],
                  status=409, code="official_game_points_mismatch")
            expect(base, 202, "POST", "/internal/events", token=replies["results"], body=finalized)
            expect(base, 409, "POST", "/internal/events", token=replies["results"],
                   body={**finalized, "data": [{**first_places[0], "score": 15}, first_places[1]]},
                   code="event_id_payload_conflict")
            expect(base, 409, "POST", CUP + "/games/g2/start", token=tokens["owner"], key="too-early",
                   revision=tournament()["revision"], code="previous_game_not_completed_or_wrong_order")
            conflict = event("results", "GameFinalized", "g1", [{**first_places[0], "score": 42}, first_places[1]],
                             status=409, code="result_already_recorded")
            expect(base, 409, "POST", "/internal/events", token=replies["results"], body=conflict,
                   code="result_already_recorded")
            assert game("g1")["status"] == "Running" and tournament()["status"] == "Running"

            stop(process)
            solution_deadline = datetime.fromisoformat(started["solutionsDue"])
            time.sleep(max(0, (solution_deadline - datetime.now(timezone.utc)).total_seconds()) + 0.1)
            process, base = launch(dotnet, assembly, scratch, environment, log)
            closed_solutions = wait_for(lambda: game("g1"), lambda value: value["solutionsClosed"], "solutions close")
            assert expect(base, 200, "GET", answers) == [{"id":"task","statement":"Question","reference":"Answer"}]
            expect(base, 404, "GET", CUP + "/games/g2/answers")
            assert not closed_solutions["appealsClosed"] and closed_solutions["status"] == "Running"
            assert all(datetime.fromisoformat(message["data"]) == solution_deadline
                       for message in delivery("SolutionsClosed", "g1"))

            blocked = wait_for(lambda: game("g1"), lambda value: value["appealsClosed"], "appeals close despite conflict")
            assert blocked["status"] == "Running"
            path = "/internal/results/conflicts"
            expect(base, 403, "GET", path, token=tokens["owner"])
            rows = expect(base, 200, "GET", path, token=tokens["operator"])
            assert len(rows) == 1 and rows[0]["incomingEventId"] == conflict["id"]
            assert rows[0]["acceptedEventId"] == finalized["id"] and rows[0]["resolvedAt"] is None
            resolution = f"{path}/{rows[0]['id']}/keep-accepted"
            reason = {"reason": "Results confirmed the originally accepted standings"}
            expect(base, 403, "POST", resolution, token=tokens["owner"], body=reason)
            expect(base, 202, "POST", resolution, token=tokens["operator"], body=reason)
            expect(base, 202, "POST", resolution, token=tokens["operator"], body=reason)
            audit = expect(base, 200, "GET", path, token=tokens["operator"])[0]
            assert audit["resolvedBy"] == "operator" and audit["resolutionReason"] == reason["reason"]
            completed = wait_for(lambda: game("g1"), lambda value: value["status"] == "Completed", "audited result applied")
            assert completed["appealsClosed"] and tournament()["status"] == "Running"
            assert all(datetime.fromisoformat(message["data"]) == datetime.fromisoformat(started["appealsDue"])
                       for message in delivery("AppealsClosed", "g1"))

            if correction:
                repeated = event("results", "WinnerDetermined", None, list(reversed(final_places)),
                                 status=409, code="result_already_recorded")
                corrected = event("results", "WinnerDetermined", None, final_places,
                                  status=409, code="result_already_recorded")
                stop(process)
                process, base = launch(dotnet, assembly, scratch, environment, log)
            if not invalid_early:
                incorrect = event("results", "WinnerDetermined", None, wrong_totals,
                                  status=409, code="result_already_recorded")
            second = start_game("g2")
            assert second["solutionsDue"] == second["appealsDue"]
            both_closed = wait_for(lambda: game("g2"),
                                   lambda value: value["solutionsClosed"] and value["appealsClosed"], "both windows close")
            assert both_closed["status"] == "Running"
            delivery("SolutionsClosed", "g2")
            delivery("AppealsClosed", "g2")
            event("results", "GameFinalized", "g2", first_places)
            if correction:
                assert tournament()["status"] == "Completed"
                expect(base, 409, "POST", "/internal/events", token=replies["results"],
                       body=winner, code="official_total_mismatch")
                stop(process)
                process, base = launch(dotnet, assembly, scratch, environment, log)
                for accepted in (repeated, corrected):
                    expect(base, 202, "POST", "/internal/events", token=replies["results"], body=accepted)
                expect(base, 409, "POST", "/internal/events", token=replies["results"],
                       body={**corrected, "data": wrong_totals}, code="event_id_payload_conflict")
                audit = expect(base, 200, "GET", path, token=tokens["operator"])
                assert {repeated["id"], corrected["id"]} <= {
                    row["incomingEventId"] for row in audit if row["resolvedBy"] == "system"}
                winner = corrected
            elif invalid_early:
                assert tournament()["status"] == "Running"
                expect(base, 409, "POST", "/internal/events", token=replies["results"],
                       body=winner, code="official_total_mismatch")
                stop(process)
                process, base = launch(dotnet, assembly, scratch, environment, log)
                assert tournament()["status"] == "Running"
                expect(base, 409, "POST", "/internal/events", token=replies["results"],
                       body=winner, code="official_total_mismatch")
                event("results", "WinnerDetermined", None, wrong_totals,
                      status=409, code="official_total_mismatch")
                winner = event("results", "WinnerDetermined", None, final_places)
            if invalid_early:
                expect(base, 409, "POST", "/internal/events", token=replies["results"],
                       body=duplicate, code="official_total_mismatch")
                expect(base, 409, "POST", "/internal/events", token=replies["results"],
                       body={**duplicate, "data": final_places}, code="event_id_payload_conflict")
            if not invalid_early:
                audit = expect(base, 200, "GET", path, token=tokens["operator"])
                assert any(row["incomingEventId"] == incorrect["id"] and row["resolvedBy"] == "system" for row in audit)
            last = tournament()
            assert last["status"] == "Completed" and all(game["status"] == "Completed" for game in last["games"])
            event("results", "GameFinalized", "g2", list(reversed(first_places)))
            event("results", "WinnerDetermined", None, list(reversed(final_places)))
            expect(base, 202, "POST", "/internal/events", token=replies["results"], body=winner)
            event("results", "GameFinalized", "g2", [{**first_places[0], "score": 42}, first_places[1]],
                  status=409, code="result_already_recorded")

            stop(process)
            process, base = launch(dotnet, assembly, scratch, environment, log)
            assert expect(base, 200, "GET", answers)[0]["reference"] == "Answer"
            assert tournament()["revision"] == last["revision"]
            event("results", "WinnerDetermined", None, [dict(final_places[0], points=99), final_places[1]],
                  status=409, code="official_winner_points_mismatch")
            for kind in ("SolutionsClosed", "AppealsClosed"):
                assert len({msg["id"] for msg in probe.messages(kind)}) == 4, (kind, probe.messages(kind))
    except Exception:
        if log_path.exists():
            print(log_path.read_text(errors="replace")[-14000:], file=sys.stderr)
        raise
    finally:
        stop(process)


if __name__ == "__main__":
    dll = Path(sys.argv[1] if len(sys.argv) > 1 else "src/Tournament/bin/Debug/net10.0/Tournament.dll").resolve()
    if not dll.is_file():
        raise SystemExit(f"Build Tournament first. Assembly not found: {dll}")
    peer_tokens = {peer: secrets.token_hex(32) for peer in ("scores", "forms", "results")}
    reply_tokens = {peer: secrets.token_hex(32) for peer in peer_tokens}
    for invalid_early, correction in ((False, False), (True, False), (True, True)):
        with IntegrationProbe(peer_tokens) as probe, tempfile.TemporaryDirectory(prefix="tournament-results-") as directory:
            probe.failed_reserve = True
            server = threading.Thread(target=probe.serve_forever, daemon=True)
            server.start()
            try:
                exercise(os.environ.get("DOTNET_HOST_PATH", "dotnet"), dll, Path(directory), probe, reply_tokens,
                         invalid_early=invalid_early, correction=correction)
            finally:
                probe.shutdown()
                server.join()
    print("Tournament results passed: deadline recovery, pending and reordered results, deduplication, and completion.")
