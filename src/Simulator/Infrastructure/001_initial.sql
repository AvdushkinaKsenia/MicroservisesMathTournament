CREATE TABLE IF NOT EXISTS tournaments (
    id TEXT PRIMARY KEY, owner TEXT, has_projection INTEGER NOT NULL DEFAULT 0
);
CREATE TABLE IF NOT EXISTS teams (
    tournament TEXT NOT NULL, id TEXT NOT NULL, PRIMARY KEY (tournament,id)
);
CREATE TABLE IF NOT EXISTS games (
    tournament TEXT NOT NULL, game TEXT NOT NULL, listed INTEGER NOT NULL DEFAULT 0,
    attempt TEXT, solutions_due TEXT, appeals_due TEXT, demo_started INTEGER NOT NULL DEFAULT 0,
    solutions_closed INTEGER NOT NULL DEFAULT 0, appeals_closed INTEGER NOT NULL DEFAULT 0,
    team_sealed INTEGER NOT NULL DEFAULT 0, checks_sealed INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (tournament,game)
);
CREATE TABLE IF NOT EXISTS reservations (
    tournament TEXT NOT NULL, game TEXT NOT NULL, attempt TEXT NOT NULL, status TEXT NOT NULL, deadline TEXT, reason TEXT,
    PRIMARY KEY (tournament,game,attempt)
);
CREATE TABLE IF NOT EXISTS reservation_items (
    tournament TEXT NOT NULL, game TEXT NOT NULL, attempt TEXT NOT NULL, kind TEXT NOT NULL, value TEXT NOT NULL,
    PRIMARY KEY (tournament,game,attempt,kind,value)
);
CREATE TABLE IF NOT EXISTS receipts (
    id TEXT PRIMARY KEY, tournament TEXT NOT NULL, envelope TEXT NOT NULL, status TEXT NOT NULL DEFAULT 'pending', reason TEXT
);
CREATE INDEX IF NOT EXISTS receipts_pending ON receipts(tournament,status);
CREATE TABLE IF NOT EXISTS fixtures (
    tournament TEXT NOT NULL, game TEXT NOT NULL, attempt TEXT NOT NULL,
    PRIMARY KEY (tournament,game,attempt)
);
CREATE TABLE IF NOT EXISTS fixture_facts (
    tournament TEXT NOT NULL, game TEXT NOT NULL, attempt TEXT NOT NULL, anonymous TEXT NOT NULL, verdict TEXT NOT NULL,
    PRIMARY KEY (tournament,game,attempt,anonymous)
);
CREATE TABLE IF NOT EXISTS outbox (
    id TEXT PRIMARY KEY, destination TEXT NOT NULL, producer TEXT NOT NULL, envelope TEXT NOT NULL,
    status TEXT NOT NULL DEFAULT 'pending', attempts INTEGER NOT NULL DEFAULT 0, due INTEGER NOT NULL DEFAULT 0
);
CREATE INDEX IF NOT EXISTS outbox_due ON outbox(destination,status,due);
PRAGMA user_version=1;
