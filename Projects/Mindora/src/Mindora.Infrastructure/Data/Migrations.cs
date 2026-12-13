namespace Mindora.Infrastructure.Data;

/// <summary>Ordered, append-only schema migrations. Never edit an applied migration: add a new one (checksum enforced).</summary>
public static class Migrations
{
    public sealed record Migration(int Version, string Name, string Sql);

    public static readonly IReadOnlyList<Migration> All =
    [
        new(1, "foundation", """
            CREATE TABLE sources (
                id INTEGER PRIMARY KEY,
                identity TEXT NOT NULL UNIQUE,
                kind TEXT NOT NULL,
                uri TEXT NOT NULL,
                path TEXT,
                url TEXT,
                title TEXT NOT NULL DEFAULT '',
                content_hash TEXT NOT NULL,
                fingerprint TEXT NOT NULL,
                simhash INTEGER NOT NULL DEFAULT 0,
                size_bytes INTEGER NOT NULL DEFAULT 0,
                modified_at TEXT,
                status TEXT NOT NULL,
                media_status TEXT,
                evidence_status TEXT NOT NULL DEFAULT 'Unverified',
                linked_to_source_id INTEGER REFERENCES sources(id),
                version INTEGER NOT NULL DEFAULT 1,
                mindora_id TEXT,
                metadata_json TEXT NOT NULL DEFAULT '{}',
                error TEXT,
                attempts INTEGER NOT NULL DEFAULT 0,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            CREATE INDEX ix_sources_hash ON sources(content_hash);
            CREATE INDEX ix_sources_fp ON sources(fingerprint);
            CREATE INDEX ix_sources_title ON sources(title COLLATE NOCASE);
            CREATE INDEX ix_sources_status ON sources(status);

            -- Raw extracted text, kept separate from normalized knowledge (SRS 7).
            CREATE TABLE source_text (
                source_id INTEGER PRIMARY KEY REFERENCES sources(id) ON DELETE CASCADE,
                raw_text TEXT NOT NULL,
                extractor TEXT NOT NULL,
                extracted_at TEXT NOT NULL
            );

            -- Every prior version of a source's raw text (history/conflict traceability).
            CREATE TABLE source_versions (
                id INTEGER PRIMARY KEY,
                source_id INTEGER NOT NULL REFERENCES sources(id) ON DELETE CASCADE,
                version INTEGER NOT NULL,
                content_hash TEXT NOT NULL,
                fingerprint TEXT NOT NULL,
                raw_text TEXT NOT NULL,
                created_at TEXT NOT NULL,
                UNIQUE(source_id, version)
            );

            CREATE TABLE chunks (
                id INTEGER PRIMARY KEY,
                source_id INTEGER NOT NULL REFERENCES sources(id) ON DELETE CASCADE,
                ordinal INTEGER NOT NULL,
                text TEXT NOT NULL,
                chunk_hash TEXT NOT NULL,
                section TEXT,
                page INTEGER,
                sheet TEXT,
                ts TEXT,
                provenance_json TEXT NOT NULL,
                created_at TEXT NOT NULL,
                UNIQUE(source_id, ordinal)
            );
            CREATE INDEX ix_chunks_hash ON chunks(chunk_hash);

            CREATE VIRTUAL TABLE chunks_fts USING fts5(text, title, section, tokenize = 'unicode61 remove_diacritics 2');

            -- Embedding cache keyed by content hash: identical text is never embedded twice (SRS 13).
            CREATE TABLE embeddings (
                chunk_hash TEXT NOT NULL,
                model TEXT NOT NULL,
                dim INTEGER NOT NULL,
                vector BLOB NOT NULL,
                created_at TEXT NOT NULL,
                PRIMARY KEY (chunk_hash, model)
            );

            -- Which chunks are present in the vector store, and under which model.
            CREATE TABLE vector_sync (
                chunk_id INTEGER PRIMARY KEY REFERENCES chunks(id) ON DELETE CASCADE,
                chunk_hash TEXT NOT NULL,
                model TEXT NOT NULL,
                synced_at TEXT NOT NULL
            );

            -- Chunk ids deleted locally whose vectors must be removed from the vector store.
            CREATE TABLE vector_tombstones (chunk_id INTEGER PRIMARY KEY);
            CREATE TRIGGER chunks_tombstone AFTER DELETE ON chunks BEGIN
                INSERT OR IGNORE INTO vector_tombstones(chunk_id) VALUES (old.id);
            END;

            CREATE TABLE dedup_decisions (
                id INTEGER PRIMARY KEY,
                source_id INTEGER REFERENCES sources(id) ON DELETE SET NULL,
                identity TEXT NOT NULL,
                action TEXT NOT NULL,
                layer TEXT NOT NULL,
                reason TEXT NOT NULL,
                related_source_id INTEGER REFERENCES sources(id) ON DELETE SET NULL,
                similarity REAL,
                created_at TEXT NOT NULL
            );
            CREATE INDEX ix_dedup_source ON dedup_decisions(source_id);

            -- Relationship graph (SQLite first; SRS 11).
            CREATE TABLE links (
                id INTEGER PRIMARY KEY,
                from_source_id INTEGER NOT NULL REFERENCES sources(id) ON DELETE CASCADE,
                kind TEXT NOT NULL,
                target TEXT NOT NULL,
                heading TEXT,
                target_source_id INTEGER REFERENCES sources(id) ON DELETE SET NULL
            );
            CREATE INDEX ix_links_from ON links(from_source_id);
            CREATE INDEX ix_links_target ON links(target_source_id);
            CREATE INDEX ix_links_target_text ON links(target COLLATE NOCASE);

            CREATE TABLE tags (
                source_id INTEGER NOT NULL REFERENCES sources(id) ON DELETE CASCADE,
                tag TEXT NOT NULL COLLATE NOCASE,
                PRIMARY KEY (source_id, tag)
            );

            CREATE TABLE aliases (
                source_id INTEGER NOT NULL REFERENCES sources(id) ON DELETE CASCADE,
                alias TEXT NOT NULL COLLATE NOCASE,
                PRIMARY KEY (source_id, alias)
            );

            -- Durable work queue with leases (restart recovery).
            CREATE TABLE jobs (
                id INTEGER PRIMARY KEY,
                kind TEXT NOT NULL,
                dedupe_key TEXT NOT NULL UNIQUE,
                payload_json TEXT NOT NULL,
                status TEXT NOT NULL CHECK (status IN ('pending','running','done','failed')),
                attempts INTEGER NOT NULL DEFAULT 0,
                next_attempt_at TEXT NOT NULL,
                lease_owner TEXT,
                lease_expires_at TEXT,
                last_error TEXT,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            CREATE INDEX ix_jobs_ready ON jobs(status, next_attempt_at);

            -- Raw browser captures (SRS 6.2): preserved verbatim, separate from normalized knowledge.
            CREATE TABLE captures (
                id INTEGER PRIMARY KEY,
                provider TEXT NOT NULL,
                conversation_id TEXT NOT NULL,
                turn_index INTEGER NOT NULL,
                role TEXT NOT NULL CHECK (role IN ('user','assistant')),
                turn_key TEXT NOT NULL UNIQUE,
                content_hash TEXT NOT NULL,
                text TEXT NOT NULL,
                url TEXT NOT NULL,
                title TEXT,
                complete INTEGER NOT NULL,
                code_blocks_json TEXT NOT NULL DEFAULT '[]',
                tables_json TEXT NOT NULL DEFAULT '[]',
                links_json TEXT NOT NULL DEFAULT '[]',
                attachments_json TEXT NOT NULL DEFAULT '[]',
                captured_at TEXT NOT NULL,
                received_at TEXT NOT NULL,
                superseded_by INTEGER REFERENCES captures(id),
                source_id INTEGER REFERENCES sources(id) ON DELETE SET NULL
            );
            CREATE INDEX ix_captures_conv ON captures(provider, conversation_id, turn_index);

            CREATE TABLE conversations (
                id INTEGER PRIMARY KEY,
                provider TEXT NOT NULL,
                conversation_id TEXT NOT NULL,
                url TEXT NOT NULL,
                title TEXT,
                first_seen_at TEXT NOT NULL,
                last_activity_at TEXT NOT NULL,
                classification TEXT,
                artifact_id INTEGER REFERENCES artifacts(id),
                published_hash TEXT,
                status TEXT NOT NULL DEFAULT 'open',
                UNIQUE(provider, conversation_id)
            );

            -- Canonical knowledge records; many sources may support one record (SRS 8).
            CREATE TABLE artifacts (
                id INTEGER PRIMARY KEY,
                kind TEXT NOT NULL,
                canonical_key TEXT NOT NULL UNIQUE,
                title TEXT NOT NULL,
                note_path TEXT NOT NULL,
                content_hash TEXT NOT NULL,
                fingerprint TEXT NOT NULL,
                evidence_status TEXT NOT NULL,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE TABLE artifact_sources (
                artifact_id INTEGER NOT NULL REFERENCES artifacts(id) ON DELETE CASCADE,
                source_ref TEXT NOT NULL,
                role TEXT NOT NULL,
                added_at TEXT NOT NULL,
                PRIMARY KEY (artifact_id, source_ref)
            );

            -- Approval workflow (SRS 10, 14): pending Markdown proposals + documented commands.
            CREATE TABLE proposals (
                id INTEGER PRIMARY KEY,
                kind TEXT NOT NULL,
                target_path TEXT NOT NULL,
                proposal_note_path TEXT,
                base_hash TEXT NOT NULL,
                proposed_content TEXT NOT NULL,
                summary TEXT NOT NULL,
                evidence TEXT NOT NULL,
                risk TEXT NOT NULL,
                status TEXT NOT NULL CHECK (status IN ('pending','approved','rejected','applied','stale')),
                dedupe_key TEXT NOT NULL UNIQUE,
                created_at TEXT NOT NULL,
                decided_at TEXT,
                decided_by TEXT
            );

            -- Content of every vault file before Mindora changed it (revision history; never lose originals).
            CREATE TABLE note_revisions (
                id INTEGER PRIMARY KEY,
                path TEXT NOT NULL,
                content TEXT NOT NULL,
                content_hash TEXT NOT NULL,
                reason TEXT NOT NULL,
                proposal_id INTEGER REFERENCES proposals(id),
                created_at TEXT NOT NULL
            );
            CREATE INDEX ix_revisions_path ON note_revisions(path);

            CREATE TABLE audit (
                id INTEGER PRIMARY KEY,
                at TEXT NOT NULL,
                event TEXT NOT NULL,
                subject TEXT,
                detail_json TEXT NOT NULL DEFAULT '{}'
            );
            CREATE INDEX ix_audit_at ON audit(at);
            CREATE TRIGGER audit_no_update BEFORE UPDATE ON audit BEGIN SELECT RAISE(ABORT, 'audit is append-only'); END;

            CREATE TABLE settings (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            """),

        new(2, "portfolio_sync", """
            -- Source registry lifecycle fields (continuous portfolio synchronization).
            ALTER TABLE sources ADD COLUMN first_seen_at TEXT;
            ALTER TABLE sources ADD COLUMN last_seen_at TEXT;
            ALTER TABLE sources ADD COLUMN last_extracted_at TEXT;
            ALTER TABLE sources ADD COLUMN last_indexed_at TEXT;
            ALTER TABLE sources ADD COLUMN missing_since TEXT;
            ALTER TABLE sources ADD COLUMN file_created_at TEXT;
            UPDATE sources SET first_seen_at = created_at, last_seen_at = updated_at;
            UPDATE sources SET missing_since = updated_at WHERE status = 'Missing';

            -- Every path/identity change of a source (rename, move, folder rename) for traceability.
            CREATE TABLE source_paths (
                id INTEGER PRIMARY KEY,
                source_id INTEGER NOT NULL REFERENCES sources(id) ON DELETE CASCADE,
                old_identity TEXT NOT NULL,
                old_path TEXT,
                new_identity TEXT NOT NULL,
                new_path TEXT,
                reason TEXT NOT NULL,
                at TEXT NOT NULL
            );
            CREATE INDEX ix_source_paths_source ON source_paths(source_id);
            CREATE INDEX ix_source_paths_old ON source_paths(old_identity);

            -- Knowledge record health: current | planned (dry run) | outdated | source-missing | source-deleted | note-deleted.
            ALTER TABLE artifacts ADD COLUMN status TEXT NOT NULL DEFAULT 'current';
            ALTER TABLE artifacts ADD COLUMN status_reason TEXT;

            -- Open issues that need the user's attention (lost sources, outdated notes, broken references).
            CREATE TABLE knowledge_flags (
                id INTEGER PRIMARY KEY,
                subject TEXT NOT NULL,
                kind TEXT NOT NULL,
                detail TEXT NOT NULL,
                created_at TEXT NOT NULL,
                resolved_at TEXT,
                UNIQUE(subject, kind)
            );
            """),
        new(3, "capture_media", """
            -- Files, images, links and videos visible in a captured turn (references only; content is never fetched).
            ALTER TABLE captures ADD COLUMN media_json TEXT NOT NULL DEFAULT '[]';
            """),
        new(4, "capture_turn_ref", """
            -- Stable message key from the page (signed-in ChatGPT). Turns with a key are placed by it, not by page order.
            ALTER TABLE captures ADD COLUMN turn_ref TEXT;
            CREATE INDEX ix_captures_ref ON captures(provider, conversation_id, turn_ref);
            """),
        new(5, "knowledge_records", """
            -- Phase 2: evidence-linked knowledge records. Conversations stay evidence; records only cite them.
            CREATE TABLE knowledge_records (
                id INTEGER PRIMARY KEY,
                type TEXT NOT NULL,
                canonical_name TEXT NOT NULL,
                name_key TEXT NOT NULL,
                aliases_json TEXT NOT NULL DEFAULT '[]',
                state_json TEXT NOT NULL DEFAULT '{}',
                stage TEXT,
                first_seen TEXT NOT NULL,
                last_seen TEXT NOT NULL,
                status TEXT NOT NULL DEFAULT 'active' CHECK (status IN ('active','merged','retired')),
                merged_into INTEGER REFERENCES knowledge_records(id),
                name_embedding BLOB,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            CREATE UNIQUE INDEX ux_records_name ON knowledge_records(type, name_key) WHERE status = 'active';
            CREATE INDEX ix_records_type ON knowledge_records(type, status);

            CREATE TABLE record_evidence (
                id INTEGER PRIMARY KEY,
                record_id INTEGER NOT NULL REFERENCES knowledge_records(id),
                source_ref TEXT NOT NULL,
                source_kind TEXT NOT NULL CHECK (source_kind IN ('turn','chunk','file')),
                provider TEXT,
                conversation_id TEXT,
                turn_index INTEGER,
                quote TEXT NOT NULL,
                quote_hash TEXT NOT NULL,
                claim TEXT NOT NULL DEFAULT '',
                speaker TEXT NOT NULL CHECK (speaker IN ('user','assistant','document')),
                signal TEXT NOT NULL DEFAULT 'mention',
                project TEXT,
                attributes_json TEXT NOT NULL DEFAULT '{}',
                observed_at TEXT NOT NULL,
                extraction_run_id INTEGER REFERENCES extraction_runs(id),
                created_at TEXT NOT NULL,
                UNIQUE (record_id, source_ref, quote_hash)
            );
            CREATE INDEX ix_evidence_source ON record_evidence(source_ref);

            CREATE TABLE record_links (
                id INTEGER PRIMARY KEY,
                from_id INTEGER NOT NULL REFERENCES knowledge_records(id),
                to_id INTEGER NOT NULL REFERENCES knowledge_records(id),
                kind TEXT NOT NULL,
                evidence_id INTEGER REFERENCES record_evidence(id),
                created_at TEXT NOT NULL,
                UNIQUE (from_id, to_id, kind)
            );

            CREATE TABLE record_events (
                id INTEGER PRIMARY KEY,
                record_id INTEGER NOT NULL REFERENCES knowledge_records(id),
                at TEXT NOT NULL,
                kind TEXT NOT NULL,
                detail_json TEXT NOT NULL DEFAULT '{}'
            );
            CREATE INDEX ix_events_record ON record_events(record_id, at);

            CREATE TABLE extraction_runs (
                id INTEGER PRIMARY KEY,
                source_ref TEXT NOT NULL,
                source_hash TEXT NOT NULL,
                extractor_version TEXT NOT NULL,
                model TEXT NOT NULL,
                started_at TEXT NOT NULL,
                finished_at TEXT,
                outcome TEXT NOT NULL DEFAULT 'running',
                candidates INTEGER NOT NULL DEFAULT 0,
                accepted INTEGER NOT NULL DEFAULT 0,
                rejected INTEGER NOT NULL DEFAULT 0,
                detail_json TEXT NOT NULL DEFAULT '{}'
            );
            CREATE INDEX ix_runs_source ON extraction_runs(source_ref, source_hash, extractor_version);
            """),
        new(6, "reconciliation_and_external_records", """
            -- Every change new evidence makes to knowledge is a reconciliation entry (and an Obsidian note). Nothing is
            -- overwritten or deleted to correct knowledge: a correction, obsolescence or conflict is a new linked entry,
            -- both values are kept, and the entry stays open for the owner's review.
            CREATE TABLE reconciliation_entries (
                id INTEGER PRIMARY KEY,
                record_id INTEGER NOT NULL REFERENCES knowledge_records(id),
                related_record_id INTEGER REFERENCES knowledge_records(id),
                kind TEXT NOT NULL CHECK (kind IN ('new','additional','correction','obsolete','conflict','duplicate-candidate','historical-update')),
                attribute TEXT,
                previous_info TEXT,
                new_info TEXT,
                explanation TEXT NOT NULL,
                source_ref TEXT NOT NULL,
                previous_source_ref TEXT,
                evidence_id INTEGER REFERENCES record_evidence(id),
                verification TEXT NOT NULL DEFAULT 'unverified' CHECK (verification IN ('unverified','needs-review','verified','rejected')),
                confidence REAL,
                note_path TEXT,
                created_at TEXT NOT NULL,
                reviewed_at TEXT
            );
            CREATE INDEX ix_recon_record ON reconciliation_entries(record_id, created_at);

            -- Normalized records from outside (n8n: mail, messages, forms). The record itself is kept as an evidence note in
            -- the vault; this table makes a resend with the same idempotency key a no-op.
            CREATE TABLE external_records (
                id INTEGER PRIMARY KEY,
                source TEXT NOT NULL,
                external_id TEXT NOT NULL,
                idempotency_key TEXT NOT NULL UNIQUE,
                content_hash TEXT NOT NULL,
                revision INTEGER NOT NULL DEFAULT 1,
                note_path TEXT NOT NULL,
                source_identity TEXT,
                occurred_at TEXT,
                received_at TEXT NOT NULL
            );
            CREATE INDEX ix_external_source ON external_records(source, external_id);
            """),
        new(7, "email_registry", """
            -- Email Intelligence 1.1 (2026-12-13): authoritative processing registry for mail delivered by n8n.
            -- Identity = provider + account + provider message id. Stage columns keep partial completion: a retry runs only
            -- the stages that are not done. Additive only.
            CREATE TABLE email_accounts (
                account_id TEXT PRIMARY KEY,
                provider TEXT NOT NULL CHECK (provider IN ('gmail','outlook','test')),
                display_name TEXT,
                enabled INTEGER NOT NULL DEFAULT 1,
                identity TEXT,
                checkpoint_at TEXT,
                checkpoint_cursor TEXT,
                last_sync_at TEXT,
                last_sync_status TEXT,
                health TEXT NOT NULL DEFAULT 'UNKNOWN',
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            CREATE TABLE email_messages (
                id INTEGER PRIMARY KEY,
                provider TEXT NOT NULL,
                account_id TEXT NOT NULL REFERENCES email_accounts(account_id),
                message_id TEXT NOT NULL,
                thread_id TEXT,
                content_hash TEXT NOT NULL,
                source_received_at TEXT,
                discovered_at TEXT NOT NULL,
                sender TEXT,
                subject TEXT,
                payload_json TEXT NOT NULL,
                current_status TEXT NOT NULL,
                current_stage TEXT NOT NULL,
                security_verdict TEXT,
                security_reasons TEXT,
                category TEXT,
                subcategory TEXT,
                classification_state TEXT,
                identity TEXT,
                priority TEXT,
                action_required INTEGER,
                reply_required INTEGER,
                deadline TEXT,
                label_status TEXT,
                draft_status TEXT,
                attachment_status TEXT,
                ingest_status TEXT,
                ingest_note_path TEXT,
                duplicate_of INTEGER,
                retry_count INTEGER NOT NULL DEFAULT 0,
                maximum_retry_count INTEGER NOT NULL DEFAULT 8,
                next_retry_at TEXT,
                last_attempt_at TEXT,
                last_error_code TEXT,
                last_error_message TEXT,
                lease_owner TEXT,
                lease_expires_at TEXT,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                completed_at TEXT,
                UNIQUE (provider, account_id, message_id)
            );
            CREATE INDEX ix_email_status ON email_messages(current_status, next_retry_at);
            CREATE INDEX ix_email_hash ON email_messages(content_hash);
            CREATE INDEX ix_email_thread ON email_messages(account_id, thread_id);
            CREATE TABLE email_events (
                id INTEGER PRIMARY KEY,
                email_id INTEGER NOT NULL REFERENCES email_messages(id),
                at TEXT NOT NULL,
                stage TEXT NOT NULL,
                status TEXT NOT NULL,
                detail TEXT
            );
            CREATE INDEX ix_email_events ON email_events(email_id);
            CREATE TRIGGER email_events_no_update BEFORE UPDATE ON email_events BEGIN SELECT RAISE(ABORT, 'email_events is append-only'); END;
            -- Provider-side actions decided by Mindora and carried out by n8n (labels, drafts). Never send, delete or mark read.
            CREATE TABLE email_actions (
                id INTEGER PRIMARY KEY,
                email_id INTEGER NOT NULL REFERENCES email_messages(id),
                kind TEXT NOT NULL CHECK (kind IN ('label','draft')),
                idempotency_key TEXT NOT NULL UNIQUE,
                payload_json TEXT NOT NULL,
                status TEXT NOT NULL CHECK (status IN ('pending','claimed','done','failed')),
                attempts INTEGER NOT NULL DEFAULT 0,
                claimed_until TEXT,
                provider_result TEXT,
                last_error TEXT,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            CREATE INDEX ix_email_actions ON email_actions(status, kind);
            """),
    ];
}
