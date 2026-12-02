-- Shared memory documents, one row per (repo, document). repo_key is either
-- "global" or a normalized git remote such as "github.com/owner/repo".
-- A write must send the hash it last read; the store rejects stale writes.

CREATE TABLE memory_documents (
    repo_key text NOT NULL,
    doc_name text NOT NULL,
    content text NOT NULL DEFAULT '',
    content_hash text NOT NULL,
    version bigint NOT NULL DEFAULT 1,
    updated_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (repo_key, doc_name),
    CONSTRAINT memory_documents_name_known CHECK (doc_name IN ('SOUL', 'MEMORY', 'USER')),
    CONSTRAINT memory_documents_version_positive CHECK (version >= 1)
);
