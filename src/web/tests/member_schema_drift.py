"""Structural checks for the versioned member schema, tested only inside a disposable cluster."""


def check_empty_schema_drift(query, migrator, transfer, sqlite):
    query(migrator, "ALTER TABLE member_private.members DROP CONSTRAINT members_email_key")
    try:
        transfer("import", sqlite, failure=True)
        assert query(migrator, "SELECT count(*) FROM member_private.members") == "0", (
            "An empty target with missing account uniqueness must stay empty"
        )
    finally:
        query(migrator, "ALTER TABLE member_private.members ADD UNIQUE (email)")


def check_schema_drift(query, admin, migrator, transfer, sqlite, work):
    rollback = work / "schema-drift-rollback.sqlite3"
    # Constraint and index identifiers are not part of the data contract.
    query(migrator, """
        ALTER TABLE member_private.member_statuses RENAME CONSTRAINT member_statuses_status_check TO fixture_status_label;
        ALTER INDEX member_private.roster_by_nickname RENAME TO fixture_roster_lookup
    """)
    try:
        transfer("verify", sqlite)
    finally:
        query(migrator, """
            ALTER INDEX member_private.fixture_roster_lookup RENAME TO roster_by_nickname;
            ALTER TABLE member_private.member_statuses RENAME CONSTRAINT fixture_status_label TO member_statuses_status_check
        """)

    drifts = [
        ("""ALTER TABLE member_private.member_forum_reputation DROP CONSTRAINT member_forum_reputation_pause_lease,
            ADD CONSTRAINT member_forum_reputation_pause_lease CHECK (updates_paused = 0 OR lease_token IS NULL) NOT VALID""",
         "ALTER TABLE member_private.member_forum_reputation VALIDATE CONSTRAINT member_forum_reputation_pause_lease"),
        ("""ALTER TABLE member_private.member_forum_reputation DROP CONSTRAINT member_forum_reputation_pause_value,
            ADD CONSTRAINT member_forum_reputation_pause_value CHECK (updates_paused >= 0)""",
         """ALTER TABLE member_private.member_forum_reputation DROP CONSTRAINT member_forum_reputation_pause_value,
            ADD CONSTRAINT member_forum_reputation_pause_value CHECK (updates_paused IN (0, 1))"""),
        ("ALTER TABLE member_private.member_forum_reputation ALTER COLUMN updates_paused SET DEFAULT 1",
         "ALTER TABLE member_private.member_forum_reputation ALTER COLUMN updates_paused SET DEFAULT 0"),
        ("ALTER TABLE member_private.member_forum_reputation ALTER COLUMN updates_paused DROP NOT NULL",
         "ALTER TABLE member_private.member_forum_reputation ALTER COLUMN updates_paused SET NOT NULL"),
        ("""ALTER TABLE member_private.email_daily_admission DROP CONSTRAINT email_daily_admission_issued_count_check,
            ADD CONSTRAINT email_daily_admission_issued_count_check CHECK (issued_count > 0)""",
         """ALTER TABLE member_private.email_daily_admission DROP CONSTRAINT email_daily_admission_issued_count_check,
            ADD CONSTRAINT email_daily_admission_issued_count_check CHECK (issued_count BETWEEN 1 AND 240)"""),
        ("ALTER TABLE member_private.member_security_notifications DROP CONSTRAINT member_security_notifications_pkey",
         "ALTER TABLE member_private.member_security_notifications ADD PRIMARY KEY (event_id)"),
        ("""ALTER TABLE member_private.external_logins DROP CONSTRAINT external_logins_member_id_provider_key;
            CREATE UNIQUE INDEX external_logins_member_id_provider_key ON member_private.external_logins(member_id,provider)
            WHERE provider = 'Google'""",
         """DROP INDEX member_private.external_logins_member_id_provider_key;
            ALTER TABLE member_private.external_logins ADD UNIQUE (member_id,provider)"""),
        ("""DROP INDEX member_private.member_sessions_expiry;
            CREATE INDEX member_sessions_expiry ON member_private.member_sessions((absolute_expires_at + 1))""",
         """DROP INDEX member_private.member_sessions_expiry;
            CREATE INDEX member_sessions_expiry ON member_private.member_sessions(absolute_expires_at)"""),
        ("""ALTER TABLE member_public.member_public_handles DROP CONSTRAINT member_public_handles_member_id_fkey,
            ADD CONSTRAINT member_public_handles_member_id_fkey FOREIGN KEY (member_id) REFERENCES member_private.members(id) ON DELETE CASCADE""",
         """ALTER TABLE member_public.member_public_handles DROP CONSTRAINT member_public_handles_member_id_fkey,
            ADD CONSTRAINT member_public_handles_member_id_fkey FOREIGN KEY (member_id) REFERENCES member_private.members(id) ON DELETE SET NULL"""),
        ("""ALTER TABLE member_private.member_sessions DROP CONSTRAINT member_sessions_member_id_fkey,
            ADD CONSTRAINT member_sessions_member_id_fkey FOREIGN KEY (member_id) REFERENCES member_private.members(id) ON DELETE CASCADE NOT VALID""",
         "ALTER TABLE member_private.member_sessions VALIDATE CONSTRAINT member_sessions_member_id_fkey"),
        ("ALTER TABLE member_private.member_sessions DISABLE TRIGGER ALL",
         "ALTER TABLE member_private.member_sessions ENABLE TRIGGER ALL"),
        ("""ALTER TABLE member_private.member_statuses DROP CONSTRAINT member_statuses_status_check,
            ADD CONSTRAINT member_statuses_status_check CHECK (length(status)>0)""",
         """ALTER TABLE member_private.member_statuses DROP CONSTRAINT member_statuses_status_check,
            ADD CONSTRAINT member_statuses_status_check CHECK (status IN ('Member','Founder','CoFounder','Moderator'))"""),
        ("ALTER TABLE member_private.members ALTER COLUMN email DROP NOT NULL",
         "ALTER TABLE member_private.members ALTER COLUMN email SET NOT NULL"),
        ("ALTER TABLE member_private.reputation_awards ALTER COLUMN points TYPE bigint",
         "ALTER TABLE member_private.reputation_awards ALTER COLUMN points TYPE integer USING points::integer"),
        ("ALTER TABLE member_private.member_security_notifications ALTER COLUMN attempts SET DEFAULT 4",
         "ALTER TABLE member_private.member_security_notifications ALTER COLUMN attempts SET DEFAULT 0"),
        ("ALTER TABLE member_private.community_roster ALTER COLUMN import_order SET GENERATED ALWAYS",
         "ALTER TABLE member_private.community_roster ALTER COLUMN import_order SET GENERATED BY DEFAULT"),
        ("ALTER SEQUENCE member_private.community_roster_import_order_seq INCREMENT BY 2",
         "ALTER SEQUENCE member_private.community_roster_import_order_seq INCREMENT BY 1"),
    ]
    for change, restore in drifts:
        query(admin, change)
        try:
            transfer("verify", sqlite, failure=True)
            transfer("import", sqlite, failure=True)
            transfer("export", rollback, failure=True)
            assert not rollback.exists(), "A refused schema produced a rollback file"
        finally:
            query(admin, restore)
        transfer("verify", sqlite)
