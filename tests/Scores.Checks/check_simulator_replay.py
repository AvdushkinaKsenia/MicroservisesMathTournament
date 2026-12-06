"""Check exact ordered replay against two Scores processes with identical input facts."""
import json
import sqlite3
import tempfile
import threading
import urllib.error
import urllib.request
from contextlib import closing
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

from check_simulator import Simulator, close_game, forms_reservation, roster, simulator_start
from score_harness import Host, Peer, ROOT, event, reserve, running, started, wait


class ForwardingPeer(ThreadingHTTPServer):
    def __init__(self, target):
        super().__init__(("127.0.0.1", 0), Forward)
        self.target = target
        self.blocked = False
        self.records = []
        self.lock = threading.Lock()
        threading.Thread(target=self.serve_forever, daemon=True).start()

    def deliveries(self, target, status):
        with self.lock:
            return [body for destination, body, code in self.records if destination == target and code == status]


class Forward(BaseHTTPRequestHandler):
    def dispatch(self, data=None):
        with self.server.lock:
            target = self.server.target
            blocked = self.server.blocked
        if data and blocked:
            status, content = 503, b""
        else:
            request = urllib.request.Request(target + self.path, data=data,
                                             headers={key: self.headers[key] for key in ("Content-Type", "Authorization")
                                                      if self.headers.get(key)}, method=self.command)
            try:
                response = urllib.request.urlopen(request, timeout=5)
            except urllib.error.HTTPError as error:
                response = error
            with response:
                status, content = response.status, response.read()
        if data:
            with self.server.lock:
                self.server.records.append((target, data, status))
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(content)))
        self.end_headers()
        if content:
            self.wfile.write(content)

    def do_GET(self):
        self.dispatch()

    def do_POST(self):
        self.dispatch(self.rfile.read(int(self.headers["Content-Length"])))

    def log_message(self, *_):
        pass


def ids(events):
    return [event["id"] for event in events]


def raw_ids(envelopes):
    return [json.loads(body)["id"] for body in envelopes]


def wait_batch(sim, route, command):
    def complete():
        status, batch = sim.request(route + "/" + command, role="delivery")
        assert status == 200
        assert all(item["status"] in ("pending", "sent") for item in batch), batch
        return batch if all(item["status"] == "sent" for item in batch) else None

    return wait(complete)


def legacy_database(sim):
    # A v1 database already contains sent envelopes; the upgrade must keep them available for replay.
    data = event("TeamSealed", dict(anonymousIds=[]), "old-game", "old-tournament", "team")
    with closing(sqlite3.connect(sim.db)) as database, database:
        database.executescript((ROOT / "src/Simulator/Infrastructure/001_initial.sql").read_text(encoding="utf-8"))
        database.execute("INSERT INTO games(tournament,game,attempt,demo_started) VALUES ('old-tournament','old-game','old-attempt',1)")
        database.execute("INSERT INTO outbox(id,destination,producer,envelope,status) VALUES (?, 'scores','team',?, 'sent')",
                         (data["id"], json.dumps(data)))
    return data["id"]


with running(simulator_context=True) as (original, original_results), tempfile.TemporaryDirectory(prefix="scores-replay-") as directory:
    alternate_results, forms = Peer(), Peer()
    alternate = Host(directory, alternate_results)
    alternate.tokens = original.tokens
    alternate_results.token = original.tokens["scores"]
    proxy = ForwardingPeer(original.url)
    sim = Simulator(directory, original, forms)
    target = f"http://127.0.0.1:{proxy.server_port}/internal/events"
    route = "/internal/demo/deliveries/cup/g1/attempt"
    try:
        archived = legacy_database(sim)
        sim.start(enabled=False)
        assert sim.request(route, role="delivery")[0] == 404
        sim.stop()
        alternate.start(simulator_context=True)
        sim.start(manual_delivery=True, scores_events_url=target)
        status, history = sim.request("/internal/demo/deliveries/old-tournament/old-game/old-attempt", role="delivery")
        assert status == 200 and history == [dict(id=archived, type="TeamSealed", revision=None, status="sent")]
        assert sim.query("pragma user_version") == [(2,)]

        projection = roster(["g1"])
        reservation = reserve()
        start = started()
        for scores in (original, alternate):
            scores.send(projection)
            scores.send(reservation)
            scores.send(start)
        sim.send(event("TournamentStartedForSimulator", dict(teamIds=["a", "b"], gameIds=["g1"]), game=None))
        sim.send(event("DemoTournamentOwnership", dict(organizerId="owner"), game=None))
        sim.send(forms_reservation("attempt"))
        sim.send(simulator_start(start))
        fixture = dict(tournamentId="cup", gameId="g1", attemptId="attempt", organizerId="owner")
        assert sim.request("/internal/fixtures", fixture, "tournament")[0] == 202
        close_game(sim, [original, alternate], start)

        assert sim.request(route, role="tournament")[0] == 401
        listing = sim.request(route, role="delivery")[1]
        assert len(listing) == 8 and all(e["status"] == "pending" for e in listing)
        assert sim.request(route.replace("/attempt", "/old-attempt"), role="delivery")[0] == 404
        first = dict(commandId=event("unused", None)["id"], eventIds=ids(listing))
        assert sim.request(route, dict(first, eventIds=[archived]), "delivery")[0] == 409
        assert sim.request(route, first, "delivery")[0] == 202
        wait_batch(sim, route, first["commandId"])
        baseline = wait(lambda: original_results.received(type="ScoresReady"))[0][0]["data"]
        initial_deliveries = proxy.deliveries(original.url, 202)
        assert raw_ids(initial_deliveries) == first["eventIds"]

        # Replay the same facts to a fresh receiver, with seals and appeals ahead of their dependencies.
        def order(e):
            return {"ChecksSealed": 0, "TeamSealed": 1, "VerdictRecorded": 2 if e["revision"] == 2 else 3,
                    "SolutionBound": 4}[e["type"]]

        changed_order = ids(sorted(listing, key=order))
        assert changed_order != first["eventIds"]
        second = dict(commandId=event("unused", None)["id"], eventIds=changed_order)
        with proxy.lock:
            proxy.target = alternate.url
            proxy.blocked = True
        assert sim.request(route, second, "delivery")[0] == 202
        assert sim.request(route, second, "delivery")[0] == 202
        assert sim.request(route, dict(second, eventIds=first["eventIds"]), "delivery")[0] == 409
        wait(lambda: proxy.deliveries(alternate.url, 503))
        assert set(raw_ids(proxy.deliveries(alternate.url, 503))) == {changed_order[0]}
        assert not alternate_results.received(type="ScoresReady")

        sim.stop()
        with proxy.lock:
            proxy.blocked = False
        sim.start(manual_delivery=True, scores_events_url=target)
        wait_batch(sim, route, second["commandId"])
        delivered = proxy.deliveries(alternate.url, 202)
        assert raw_ids(delivered) == changed_order
        assert {k: body for k, body in zip(raw_ids(delivered), delivered)} == {
            k: body for k, body in zip(raw_ids(initial_deliveries), initial_deliveries)
        }
        assert wait(lambda: alternate_results.received(type="ScoresReady"))[0][0]["data"] == baseline
        assert alternate.game()["cells"] == original.game()["cells"]
        assert alternate.game()["cells"]["a"]["other"]["status"] == "AppealUpheld"
        assert alternate.game()["cells"]["b"]["other"]["status"] == "AppealRejected"

        third = dict(commandId=event("unused", None)["id"], eventIds=first["eventIds"])
        assert sim.request(route, third, "delivery")[0] == 202
        wait_batch(sim, route, third["commandId"])
        assert proxy.deliveries(alternate.url, 202)[-8:] == initial_deliveries
        assert len(alternate_results.received(type="ScoresReady")) == 1
        assert alternate.query("select count(*) from outbox where json_extract(Envelope,'$.type')='ScoresReady'") == [(1,)]
        assert alternate.game()["cells"] == original.game()["cells"]
    finally:
        sim.stop()
        alternate.stop()
        for peer in (proxy, forms, alternate_results):
            peer.shutdown()
            peer.server_close()

print("PASS: migrated delivered events, exact byte replay, ordered retry after restart and identical Scores state")
