-- PinBot server schema, v1. Applied at startup; every statement is idempotent.
CREATE EXTENSION IF NOT EXISTS btree_gist;

CREATE TABLE IF NOT EXISTS cabinet (
    id               text PRIMARY KEY,
    name             text NOT NULL,
    credential_hash  text NOT NULL UNIQUE,
    paired_at_utc    timestamptz NOT NULL,
    last_seen_at_utc timestamptz,
    revoked_at_utc   timestamptz
);

-- short-lived, single-use; only the hash is stored
CREATE TABLE IF NOT EXISTS pairing_code (
    code_hash      text PRIMARY KEY,
    created_at_utc timestamptz NOT NULL,
    expires_at_utc timestamptz NOT NULL,
    used_at_utc    timestamptz,
    cabinet_id     text REFERENCES cabinet (id)
);

-- each cabinet's latest reported table inventory (replaced wholesale on every report)
CREATE TABLE IF NOT EXISTS installation (
    cabinet_id      text NOT NULL REFERENCES cabinet (id),
    table_name      text NOT NULL,
    rom_id          text NOT NULL,
    eligible        boolean NOT NULL,
    reason          text,
    reported_at_utc timestamptz NOT NULL,
    PRIMARY KEY (cabinet_id, table_name)
);

-- curated, explicitly validated grouping of ROM revisions into one game; a ROM not listed is its own game
CREATE TABLE IF NOT EXISTS rom_alias (
    rom_id            text PRIMARY KEY,
    canonical_game_id text NOT NULL
);

CREATE TABLE IF NOT EXISTS competition (
    id                 bigserial PRIMARY KEY,
    canonical_game_id  text NOT NULL,
    title              text NOT NULL,
    kind               text NOT NULL CHECK (kind IN ('oneoff', 'weekly')),
    created_by         text NOT NULL,
    starts_at_utc      timestamptz NOT NULL,
    ends_at_utc        timestamptz NOT NULL,
    ended_early_at_utc timestamptz,
    cancelled_at_utc   timestamptz,
    created_at_utc     timestamptz NOT NULL,
    CHECK (ends_at_utc > starts_at_utc),
    -- effective playing window; an early end shortens it
    span tstzrange GENERATED ALWAYS AS
        (tstzrange(starts_at_utc, LEAST(ends_at_utc, COALESCE(ended_early_at_utc, ends_at_utc)), '[)')) STORED,
    -- at most one competition per game at any moment, enforced by the database even under concurrent requests
    CONSTRAINT one_competition_per_game EXCLUDE USING gist (canonical_game_id WITH =, span WITH &&)
        WHERE (cancelled_at_utc IS NULL)
);

-- derived from Discord nickname tags such as "Player | [SKY,AVK]"; replaced wholesale on each refresh
CREATE TABLE IF NOT EXISTS member_initial (
    discord_user_id text NOT NULL,
    initials        text NOT NULL,
    display_name    text NOT NULL,
    observed_at_utc timestamptz NOT NULL,
    PRIMARY KEY (discord_user_id, initials)
);

CREATE TABLE IF NOT EXISTS result (
    event_id              uuid PRIMARY KEY,
    competition_id        bigint NOT NULL REFERENCES competition (id),
    cabinet_id            text NOT NULL REFERENCES cabinet (id),
    session_id            text NOT NULL,
    rom_id                text NOT NULL,
    initials              text NOT NULL,
    score                 bigint NOT NULL CHECK (score > 0),
    session_exited_at_utc timestamptz NOT NULL,
    received_at_utc       timestamptz NOT NULL,
    parser_version        text NOT NULL,
    payload_hash          text NOT NULL,
    status                text NOT NULL CHECK (status IN ('accepted', 'unattributed', 'rejected')),
    reason                text,
    -- fixed at acceptance: later nickname changes never move an accepted score
    discord_user_id       text,
    CHECK ((status = 'accepted') = (discord_user_id IS NOT NULL))
);
CREATE INDEX IF NOT EXISTS result_accepted ON result (competition_id, discord_user_id) WHERE status = 'accepted';

-- v2 (Discord). Additive and idempotent.
ALTER TABLE competition ADD COLUMN IF NOT EXISTS created_by_name    text;
ALTER TABLE competition ADD COLUMN IF NOT EXISTS discord_channel_id text;
ALTER TABLE competition ADD COLUMN IF NOT EXISTS discord_message_id text;
-- hash of the last leaderboard content sent to Discord; the publisher edits the message only when it changes
ALTER TABLE competition ADD COLUMN IF NOT EXISTS published_hash     text;

-- one weekly competition per weekly slot, even across restarts or two server instances
CREATE UNIQUE INDEX IF NOT EXISTS weekly_slot ON competition (starts_at_utc) WHERE kind = 'weekly' AND cancelled_at_utc IS NULL;

-- small one-time settings changed from Discord (e.g. weekly on/off)
CREATE TABLE IF NOT EXISTS setting (
    key   text PRIMARY KEY,
    value text NOT NULL
);

-- v3: each member's best score as last announced in Discord (JSON {user: score}); the publisher compares against it
-- to tell members they were passed. NULL until the first publish pass, which records without announcing.
ALTER TABLE competition ADD COLUMN IF NOT EXISTS announced_bests text;

-- v4: when the "competition has ended" message was posted. Added once; competitions that had already ended then are
-- marked as announced so an upgrade never posts conclusions for old competitions.
DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_name = 'competition' AND column_name = 'end_announced_at_utc') THEN
        ALTER TABLE competition ADD COLUMN end_announced_at_utc timestamptz;
        UPDATE competition SET end_announced_at_utc = now()
        WHERE LEAST(ends_at_utc, COALESCE(ended_early_at_utc, ends_at_utc)) <= now();
    END IF;
END $$;

-- v5: anyone can request a pairing code from Discord; remember who, and which member paired each cabinet
ALTER TABLE pairing_code ADD COLUMN IF NOT EXISTS created_by      text;
ALTER TABLE cabinet      ADD COLUMN IF NOT EXISTS paired_by       text;
ALTER TABLE cabinet      ADD COLUMN IF NOT EXISTS paired_by_name  text;
ALTER TABLE pairing_code ADD COLUMN IF NOT EXISTS created_by_name text;

-- v6: close competitions as soon as no cabinet can still deliver a result. A cabinet reports when it has nothing left
-- to upload; a competition is final once every cabinet with the game did so after its deadline (or a manager closes it).
ALTER TABLE cabinet     ADD COLUMN IF NOT EXISTS caught_up_at_utc  timestamptz;
ALTER TABLE competition ADD COLUMN IF NOT EXISTS finalized_at_utc  timestamptz;

-- v7: the leaderboard message is pinned while a competition runs: NULL (not pinned), 'pinned', 'unpinned', or
-- 'denied' (the bot may not pin in that channel; not retried for this competition)
ALTER TABLE competition ADD COLUMN IF NOT EXISTS pin_state text;

-- v8: "cabinet connected" announcements in the info channel. Cabinets paired before this existed count as announced.
DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_name = 'cabinet' AND column_name = 'join_announced_at_utc') THEN
        ALTER TABLE cabinet ADD COLUMN join_announced_at_utc timestamptz;
        UPDATE cabinet SET join_announced_at_utc = now();
    END IF;
END $$;

-- v9: the game an installation's ROM belongs to, whatever its revision (sent by agents that know it). ROM revisions
-- of one game are linked through rom_alias so they compete as one game.
ALTER TABLE installation ADD COLUMN IF NOT EXISTS game_key text;

-- v10: only the same ROM revision is the same game (revisions can differ in rules and scoring). Undo the automatic
-- revision links v9 created: an alias whose ROM and target were reported as the same game. Manual aliases stay.
DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM setting WHERE key = 'schema_v10_revision_links_removed') THEN
        DELETE FROM rom_alias a
        WHERE EXISTS (SELECT 1 FROM installation i1 JOIN installation i2 ON i2.game_key = i1.game_key
                      WHERE i1.rom_id = a.rom_id AND i2.rom_id = a.canonical_game_id AND i1.game_key IS NOT NULL);
        INSERT INTO setting (key, value) VALUES ('schema_v10_revision_links_removed', 'true');
    END IF;
END $$;

-- v11: each cabinet's readiness for a competition (competition file in place, waiting and why, or refused and why),
-- shown live on the Discord card so players know when they can play
CREATE TABLE IF NOT EXISTS competition_cabinet (
    competition_id bigint NOT NULL REFERENCES competition (id),
    cabinet_id     text NOT NULL REFERENCES cabinet (id),
    state          text NOT NULL CHECK (state IN ('ready', 'waiting', 'refused')),
    detail         text,
    updated_at_utc timestamptz NOT NULL,
    PRIMARY KEY (competition_id, cabinet_id)
);

-- v12: the PinBot version each cabinet last reported with its inventory (a signed release number, or the build version
-- of a copy that cannot update itself), shown by /pinbot status
ALTER TABLE cabinet ADD COLUMN IF NOT EXISTS agent_version text;

-- v13: when the "10 minutes left" reminder was posted (once per competition)
ALTER TABLE competition ADD COLUMN IF NOT EXISTS warning_announced_at_utc timestamptz;

-- v14: since when a table has been running on the cabinet (NULL: none), shown as "in a game" in /pinbot status
-- and on cards
ALTER TABLE cabinet ADD COLUMN IF NOT EXISTS playing_since timestamptz;

-- v15: guests: initials a member vouches for, for 24 hours (players without a Discord account). The id is the same for
-- the same host and initials on every visit, so a returning guest is the same player.
CREATE TABLE IF NOT EXISTS guest (
    id             text PRIMARY KEY,
    initials       text NOT NULL,
    host_user_id   text NOT NULL,
    display_name   text NOT NULL,
    expires_at_utc timestamptz NOT NULL
);

-- v16: initials two or more members use in their tags ("clashes"), announced once to those members, privately, when the
-- nickname sync first sees them (members is their sorted Discord ids). Replaces telling them after a score was lost,
-- whose column is dropped.
CREATE TABLE IF NOT EXISTS initials_clash (
    initials        text NOT NULL,
    members         text NOT NULL,
    notified_at_utc timestamptz NOT NULL,
    PRIMARY KEY (initials, members)
);
ALTER TABLE result DROP COLUMN IF EXISTS owner_notified_at_utc;

-- v17: table updates (docs/TABLE-UPDATES.md). Each cabinet's table files as they describe themselves, with or without a
-- ROM (replaced wholesale on each report, like installation, but never used for competitions); the first report is a
-- silent baseline. A new table or a new version becomes a table_update that the member who paired the cabinet is asked
-- about (or that is shared at once, per their member_pref), then posted in the updates channel.
ALTER TABLE cabinet ADD COLUMN IF NOT EXISTS files_reported_at_utc timestamptz;
CREATE TABLE IF NOT EXISTS table_file (
    cabinet_id       text NOT NULL REFERENCES cabinet (id),
    table_name       text NOT NULL,
    rom_id           text,
    name             text,
    version          text,
    authors          text,
    script_hash      text,
    backglass_name   text,
    backglass_author text,
    backglass_dmd    int,
    alt_color        boolean NOT NULL DEFAULT false,
    alt_sound        boolean NOT NULL DEFAULT false,
    PRIMARY KEY (cabinet_id, table_name)
);
CREATE TABLE IF NOT EXISTS table_update (
    id               bigserial PRIMARY KEY,
    cabinet_id       text NOT NULL REFERENCES cabinet (id),
    table_name       text NOT NULL,
    kind             text NOT NULL CHECK (kind IN ('added', 'updated')),
    old_version      text,
    -- the file as reported when the update was seen (copied: the cabinet may change it again)
    rom_id           text,
    name             text,
    version          text,
    authors          text,
    script_hash      text,
    backglass_name   text,
    backglass_author text,
    backglass_dmd    int,
    alt_color        boolean NOT NULL DEFAULT false,
    alt_sound        boolean NOT NULL DEFAULT false,
    detected_at_utc  timestamptz NOT NULL,
    -- pending: not asked yet; asked: DM sent; approved: the member said share (posted next pass); shared: posted;
    -- skipped: the member said no (or never shares); superseded: a newer update of the same table replaced it;
    -- expired: no answer in time; undeliverable: no DM possible
    state            text NOT NULL DEFAULT 'pending'
                     CHECK (state IN ('pending', 'asked', 'approved', 'shared', 'skipped', 'superseded', 'expired', 'undeliverable')),
    owner_user_id    text,
    dm_channel_id    text,
    dm_message_id    text,
    post_channel_id  text,
    post_message_id  text,
    decided_at_utc   timestamptz
);
CREATE INDEX IF NOT EXISTS table_update_open ON table_update (cabinet_id, state) WHERE state IN ('pending', 'asked', 'approved');
CREATE TABLE IF NOT EXISTS member_pref (
    discord_user_id text PRIMARY KEY,
    share_updates   text NOT NULL CHECK (share_updates IN ('ask', 'always', 'never'))
);

-- v18: the last good copy of the Virtual Pinball Spreadsheet catalog (compact JSON of the fields PinBot uses), so a
-- restart doesn't need VPS. Optional: with no row, table-update posts go out without VPS links. The VPS entries a post
-- linked are kept on the update, so a member can correct them later.
CREATE TABLE IF NOT EXISTS vps_catalog (
    id           int PRIMARY KEY CHECK (id = 1),
    last_updated bigint NOT NULL,
    games        int NOT NULL,
    data         text NOT NULL,
    saved_at_utc timestamptz NOT NULL
);
ALTER TABLE table_update ADD COLUMN IF NOT EXISTS vps_game_id  text;
ALTER TABLE table_update ADD COLUMN IF NOT EXISTS vps_table_id text;
ALTER TABLE table_update ADD COLUMN IF NOT EXISTS vps_b2s_id   text;

-- v19: a member's own answer to "which VPS entry is this?", from the dropdowns on the table-update question. Kept per
-- table file and version, so the same file is never asked about again. table_id/b2s_id: a VPS id, '' for "not on VPS".
CREATE TABLE IF NOT EXISTS table_vps_choice (
    cabinet_id    text NOT NULL REFERENCES cabinet (id),
    table_name    text NOT NULL,
    version       text NOT NULL DEFAULT '',
    table_id      text,
    b2s_id        text,
    chosen_at_utc timestamptz NOT NULL,
    PRIMARY KEY (cabinet_id, table_name, version)
);

-- v20: a table removed from the cabinet before its member answered withdraws the question ('removed'); a question that
-- can no longer be answered (removed, superseded, expired) has its DM edited once to say so, without buttons.
ALTER TABLE table_update DROP CONSTRAINT IF EXISTS table_update_state_check;
ALTER TABLE table_update ADD CONSTRAINT table_update_state_check
    CHECK (state IN ('pending', 'asked', 'approved', 'shared', 'skipped', 'superseded', 'removed', 'expired', 'undeliverable'));
ALTER TABLE table_update ADD COLUMN IF NOT EXISTS dm_closed_at_utc timestamptz;

-- v21: a backglass, colorization or alt sound that reaches the cabinet after its table was shared (installers often add
-- the backglass a few minutes later) is added to the post: same file and version, within a day of sharing.
ALTER TABLE table_update ADD COLUMN IF NOT EXISTS post_refresh boolean NOT NULL DEFAULT false;

-- v22: POVs (docs/TABLE-UPDATES.md, POVs phase A). Each table file's view for its cabinet's view mode; a changed view
-- with the same version is a 'pov' update, asked about and shared like a table update, with its own member setting.
ALTER TABLE table_file ADD COLUMN IF NOT EXISTS pov_mode text;
ALTER TABLE table_file ADD COLUMN IF NOT EXISTS pov text;
ALTER TABLE table_update ADD COLUMN IF NOT EXISTS pov_mode text;
ALTER TABLE table_update ADD COLUMN IF NOT EXISTS pov text;
-- (the kind check allowing 'pov' is set by v24 below, with 'fix'. This file runs again at every start, over the rows
-- already there: re-adding a narrower check here stopped every server once a fix had been shared.)
ALTER TABLE member_pref ALTER COLUMN share_updates SET DEFAULT 'ask'; -- a member may set only their POV setting
ALTER TABLE member_pref ADD COLUMN IF NOT EXISTS share_povs text NOT NULL DEFAULT 'ask' CHECK (share_povs IN ('ask', 'always', 'never'));

-- v23: installing a shared POV on another member's VPin (POVs phase B). The member asks in Discord; the VPin fetches
-- pending installs, applies them when no table runs and reports back; the member is DMed (with Undo). Generic by kind
-- for script fixes later. content: what to write ('' puts the table's own view back); previous: the view before.
CREATE TABLE IF NOT EXISTS setup_install (
    id               bigserial PRIMARY KEY,
    kind             text NOT NULL CHECK (kind IN ('pov')),
    action           text NOT NULL CHECK (action IN ('install', 'undo')),
    undo_of          bigint REFERENCES setup_install (id),
    update_id        bigint REFERENCES table_update (id),
    cabinet_id       text NOT NULL REFERENCES cabinet (id),
    table_name       text NOT NULL,
    mode             text,
    content          text NOT NULL,
    requested_by     text NOT NULL,
    requested_at_utc timestamptz NOT NULL,
    state            text NOT NULL DEFAULT 'pending' CHECK (state IN ('pending', 'installed', 'refused', 'expired')),
    detail           text,
    previous         text,
    done_at_utc      timestamptz,
    notified_at_utc  timestamptz
);
CREATE INDEX IF NOT EXISTS setup_install_pending ON setup_install (cabinet_id) WHERE state = 'pending';

-- v24: script fixes (docs/TABLE-UPDATES.md). A changed script with the same table version is a 'fix' update, holding
-- only the changed lines (a unified diff from script_base to script_hash), asked about and shared like a POV, with its
-- own member setting; installed on another VPin through setup_install (base: the script it must find, target: the
-- script it must produce).
ALTER TABLE table_update ADD COLUMN IF NOT EXISTS script_base text;
ALTER TABLE table_update ADD COLUMN IF NOT EXISTS script_diff text;
ALTER TABLE table_update DROP CONSTRAINT IF EXISTS table_update_kind_check;
ALTER TABLE table_update ADD CONSTRAINT table_update_kind_check CHECK (kind IN ('added', 'updated', 'pov', 'fix'));
ALTER TABLE setup_install ADD COLUMN IF NOT EXISTS base text;
ALTER TABLE setup_install ADD COLUMN IF NOT EXISTS target text;
ALTER TABLE setup_install DROP CONSTRAINT IF EXISTS setup_install_kind_check;
ALTER TABLE setup_install ADD CONSTRAINT setup_install_kind_check CHECK (kind IN ('pov', 'fix', 'settings')); -- 'settings': v31
ALTER TABLE member_pref ADD COLUMN IF NOT EXISTS share_fixes text NOT NULL DEFAULT 'ask' CHECK (share_fixes IN ('ask', 'always', 'never'));

-- v25: Library, step 1 (docs/LIBRARY.md). Off until a manager picks the curator's VPin (setting library_curator).
-- library_list: the one current list, as the curator's VPin signed it (list is the exact signed text). library_follow:
-- the VPins that follow, and how each last compared its own tables with the list. No table files are kept here.
CREATE TABLE IF NOT EXISTS library_list (
    id               int PRIMARY KEY CHECK (id = 1),
    cabinet_id       text NOT NULL REFERENCES cabinet (id),
    public_key       text NOT NULL,
    number           bigint NOT NULL,
    list             text NOT NULL,
    signature        text NOT NULL,
    tables           int NOT NULL,
    published_at_utc timestamptz NOT NULL
);
CREATE TABLE IF NOT EXISTS library_follow (
    cabinet_id      text PRIMARY KEY REFERENCES cabinet (id),
    mode            text NOT NULL CHECK (mode IN ('auto', 'manual')),
    followed_by     text NOT NULL,
    followed_at_utc timestamptz NOT NULL,
    -- the VPin's last comparison: the list it compared with, and its tables to get, with other content, and the same
    reported_number bigint,
    to_get          int,
    differ          int,
    same            int,
    problem         text,
    reported_at_utc timestamptz
);

-- v26: Library, step 2 (docs/LIBRARY.md): the server keeps the current list's files (in PinBot__Library__Dir, never in
-- the database) and followers install them. What a follower's VPin did since its member was last told, and the short
-- form of a new curator key the member is still to be told about.
ALTER TABLE library_follow ADD COLUMN IF NOT EXISTS added int NOT NULL DEFAULT 0;
ALTER TABLE library_follow ADD COLUMN IF NOT EXISTS updated int NOT NULL DEFAULT 0;
ALTER TABLE library_follow ADD COLUMN IF NOT EXISTS removed int NOT NULL DEFAULT 0;
ALTER TABLE library_follow ADD COLUMN IF NOT EXISTS key_notice text;

-- v27: Library, step 3 (docs/LIBRARY.md): what a member is asked before their VPin installs it. 'own': the curator's
-- version of tables the member changed (tables: [{"place","name","sha"}], sha being the library's .vpx, so each version
-- is offered once). 'changes': what list `number` changed, for a follower in manual mode. A table of its own, apart
-- from setup_install, so nothing here is ever seen by a VPin's session loop or by a server from before the library.
CREATE TABLE IF NOT EXISTS library_install (
    id             bigserial PRIMARY KEY,
    cabinet_id     text NOT NULL REFERENCES cabinet (id),
    kind           text NOT NULL CHECK (kind IN ('own', 'changes')),
    tables         jsonb NOT NULL DEFAULT '[]',
    number         bigint NOT NULL DEFAULT 0,
    waiting        int NOT NULL DEFAULT 0,
    state          text NOT NULL CHECK (state IN ('new', 'asked', 'pending', 'installed', 'failed', 'declined', 'expired', 'undo', 'undone')),
    detail         text,
    told           boolean NOT NULL DEFAULT false,
    created_at_utc timestamptz NOT NULL,
    decided_at_utc timestamptz
);
CREATE INDEX IF NOT EXISTS library_install_cabinet ON library_install (cabinet_id);

-- v28: Library (docs/LIBRARY.md): what a follower's VPin could not do for the ROMs of the library's tables, shown by
-- /pinbot utils library: tables whose ROM it could not place, and tables that keep a ROM or colour file of the member's own.
ALTER TABLE library_follow ADD COLUMN IF NOT EXISTS rom_missing int NOT NULL DEFAULT 0;
ALTER TABLE library_follow ADD COLUMN IF NOT EXISTS rom_kept int NOT NULL DEFAULT 0;

-- v29: Library (docs/LIBRARY.md): the tables the VPin's last report named as its member's own, of which the library has
-- another version ([{"place","name","sha"}], as in library_install). /pinbot utils library offers the library's version of
-- one only while it is in here, so nothing is offered that the VPin no longer says. NULL: no report since this column.
ALTER TABLE library_follow ADD COLUMN IF NOT EXISTS own jsonb;

-- v29: Library (docs/LIBRARY.md): a VPin with several table folders that can't tell which is the library's names them
-- (folders: ["C:\\Tables", ...]) and its owner chooses one in Discord. One question per VPin; `chosen` is always one of
-- `folders`. The row goes once the VPin reports that it has its folder.
CREATE TABLE IF NOT EXISTS library_folder (
    id             bigserial PRIMARY KEY,
    cabinet_id     text NOT NULL UNIQUE REFERENCES cabinet (id),
    folders        jsonb NOT NULL,
    state          text NOT NULL CHECK (state IN ('new', 'asked', 'answered')),
    chosen         text,
    created_at_utc timestamptz NOT NULL
);

-- v30: /pinbot utils volume: whether a VPin's PinBot can set a table's volume (NULL: one from before this), a member's level
-- for new tables (-1: off, NULL: never chosen), and what a VPin is still to set once on the tables it has (table_name
-- NULL: all of them; level -1: nothing any more). A row goes when the VPin has noted it.
ALTER TABLE installation ADD COLUMN IF NOT EXISTS volume boolean;
ALTER TABLE member_pref ADD COLUMN IF NOT EXISTS volume smallint CHECK (volume BETWEEN -1 AND 100);
CREATE TABLE IF NOT EXISTS volume_change (
    id         bigserial PRIMARY KEY,
    cabinet_id text NOT NULL REFERENCES cabinet (id),
    table_name text,
    level      smallint NOT NULL CHECK (level BETWEEN -1 AND 100)
);
CREATE INDEX IF NOT EXISTS volume_change_cabinet ON volume_change (cabinet_id);
-- A VPin remembers the highest id it has noted. So the ids follow the clock (in microseconds): after this database was
-- put back from a backup, a new change is still above what was noted before.
ALTER TABLE volume_change ALTER COLUMN id SET DEFAULT setval('volume_change_id_seq',
    greatest(nextval('volume_change_id_seq'), (extract(epoch FROM clock_timestamp()) * 1000000)::bigint));

-- v31: table settings (docs/TABLE-UPDATES.md): each table file's options and volume levels (NULL: its VPin never said).
-- A change of them is a 'pov' update like a changed view; the update holds only what changed (pov NULL: not the view).
-- A member who chose to always share POVs chose that for views alone, so they are asked again, once.
DO $$ BEGIN
    IF NOT EXISTS (SELECT 1 FROM information_schema.columns
                   WHERE table_schema = current_schema() AND table_name = 'table_file' AND column_name = 'options') THEN
        UPDATE member_pref SET share_povs = 'ask' WHERE share_povs = 'always';
    END IF;
END $$;
ALTER TABLE table_file ADD COLUMN IF NOT EXISTS options text;
ALTER TABLE table_update ADD COLUMN IF NOT EXISTS options text;

-- v32: /pinbot utils vpx (docs/VPIN.md): the VPX of each VPin (its full version, or why PinBot doesn't update it; both NULL:
-- not said), and the updates its owner asked for. content: the build to have, previous: the one before. A table of its
-- own, not a new kind in setup_install: a server from before this one would not start over such rows (it sets that
-- table's kinds again at every start). The ids come from there all the same: a VPin reports both kinds by id alone.
ALTER TABLE cabinet ADD COLUMN IF NOT EXISTS vpx_build text;
ALTER TABLE cabinet ADD COLUMN IF NOT EXISTS vpx_problem text;
CREATE TABLE IF NOT EXISTS vpx_update (
    id               bigint PRIMARY KEY DEFAULT nextval('setup_install_id_seq'),
    undo_of          bigint REFERENCES vpx_update (id),
    cabinet_id       text NOT NULL REFERENCES cabinet (id),
    content          text NOT NULL,
    requested_by     text NOT NULL,
    requested_at_utc timestamptz NOT NULL,
    state            text NOT NULL DEFAULT 'pending' CHECK (state IN ('pending', 'installed', 'refused', 'expired')),
    detail           text,
    previous         text,
    done_at_utc      timestamptz,
    notified_at_utc  timestamptz
);
CREATE INDEX IF NOT EXISTS vpx_update_cabinet ON vpx_update (cabinet_id);
-- v33: /pinbot utils frame (docs/VPIN.md): whether a VPin is to have the frame (NULL: never asked), which press that was,
-- whether the member said yes to replacing a frame of their own, what became of it ('on', 'off', 'own': there is one of
-- their own, or why not; NULL: not known yet), and who is to be told once it is.
ALTER TABLE cabinet ADD COLUMN IF NOT EXISTS frame_on boolean;
ALTER TABLE cabinet ADD COLUMN IF NOT EXISTS frame_id bigint;
ALTER TABLE cabinet ADD COLUMN IF NOT EXISTS frame_replace boolean NOT NULL DEFAULT false;
ALTER TABLE cabinet ADD COLUMN IF NOT EXISTS frame_state text;
ALTER TABLE cabinet ADD COLUMN IF NOT EXISTS frame_tell text;
