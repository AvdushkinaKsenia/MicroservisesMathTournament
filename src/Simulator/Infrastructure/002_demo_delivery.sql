ALTER TABLE fixture_facts ADD COLUMN appeal_verdict TEXT;

CREATE TABLE fixture_appeals (
    tournament TEXT NOT NULL, team TEXT NOT NULL, task TEXT NOT NULL,
    PRIMARY KEY (tournament,team,task)
);

CREATE TABLE demo_delivery_batches (
    id TEXT PRIMARY KEY, tournament TEXT NOT NULL, game TEXT NOT NULL, attempt TEXT NOT NULL
);
CREATE TABLE demo_delivery_items (
    batch TEXT NOT NULL REFERENCES demo_delivery_batches(id),
    position INTEGER NOT NULL,
    event_id TEXT NOT NULL REFERENCES outbox(id),
    status TEXT NOT NULL DEFAULT 'pending',
    attempts INTEGER NOT NULL DEFAULT 0,
    due INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (batch,position)
);
CREATE INDEX demo_delivery_pending ON demo_delivery_items(status,batch,position);
CREATE INDEX demo_delivery_event_scope ON outbox(destination,
    json_extract(envelope,'$.tournamentId'), json_extract(envelope,'$.gameId'));
PRAGMA user_version=2;
