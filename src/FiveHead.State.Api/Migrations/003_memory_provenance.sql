-- Fact history for shared memory. Same row semantics as the local SQLite provenance table: a write
-- inserts one row, each retraction marks the old row and inserts its own retraction row. Every row
-- belongs to one repo_key, and no query crosses repos.

CREATE TABLE memory_provenance (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    repo_key text NOT NULL,
    target text NOT NULL,
    mode text NOT NULL,
    source_kind text NOT NULL,
    content text NOT NULL,
    fact_keys text NULL,
    thread_id text NULL,
    task_id text NULL,
    created_at timestamptz NOT NULL,
    confirmed_at timestamptz NULL,
    retracted_at timestamptz NULL,
    retracts_id bigint NULL REFERENCES memory_provenance (id),
    CONSTRAINT memory_provenance_target_known CHECK (target IN ('SOUL.md', 'MEMORY.md', 'USER.md')),
    CONSTRAINT memory_provenance_mode_known CHECK (mode IN ('append', 'replace', 'remove', 'retract'))
);

CREATE INDEX memory_provenance_repo_target_idx ON memory_provenance (repo_key, target, created_at, id);
CREATE INDEX memory_provenance_retracts_idx ON memory_provenance (retracts_id);
