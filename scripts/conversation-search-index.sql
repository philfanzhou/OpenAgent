-- Optional PostgreSQL optimization for EfConversationDirectory keyword searches.
-- Run with psql -v ON_ERROR_STOP=1 outside a transaction, after the application migrations.
CREATE EXTENSION IF NOT EXISTS pg_trgm;

CREATE INDEX CONCURRENTLY IF NOT EXISTS ix_conversation_messages_content_trgm
    ON openagent.conversation_messages USING gin (lower("Content") gin_trgm_ops);

-- A cancelled concurrent build may leave an invalid index. Check before assuming it is usable.
SELECT i.indisvalid AS valid, pg_get_indexdef(i.indexrelid) AS definition
FROM pg_index AS i
WHERE i.indexrelid = 'openagent.ix_conversation_messages_content_trgm'::regclass;
