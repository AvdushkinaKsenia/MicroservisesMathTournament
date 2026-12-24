CREATE TABLE load_fixtures (
    tournament TEXT NOT NULL, game TEXT NOT NULL, attempt TEXT NOT NULL,
    request TEXT NOT NULL, expectation TEXT NOT NULL,
    PRIMARY KEY (tournament,game,attempt)
);
PRAGMA user_version=3;
