-- Experiment 1: relational model for GA's canonical musical identities and
-- operational records. Recreated from scratch on every load.
DROP SCHEMA IF EXISTS music CASCADE;
CREATE SCHEMA music;
SET search_path = music;

-- A pitch-class set is a strictly increasing array of integers in 0..11.
CREATE FUNCTION pcs_valid(s smallint[]) RETURNS boolean
LANGUAGE sql IMMUTABLE STRICT AS $$
  SELECT coalesce(bool_and(v BETWEEN 0 AND 11 AND (prev IS NULL OR v > prev)), true)
  FROM (SELECT v, lag(v) OVER (ORDER BY o) AS prev
        FROM unnest(s) WITH ORDINALITY AS t(v, o)) x
$$;

-- Each fret is NULL (muted string) or 0..24.
CREATE FUNCTION frets_valid(f smallint[]) RETURNS boolean
LANGUAGE sql IMMUTABLE STRICT AS $$
  SELECT coalesce(bool_and(v IS NULL OR v BETWEEN 0 AND 24), true) FROM unnest(f) AS v
$$;

CREATE TABLE pitch_class (
  pc   smallint PRIMARY KEY CHECK (pc BETWEEN 0 AND 11),
  name text NOT NULL UNIQUE
);
INSERT INTO pitch_class VALUES (0,'C'),(1,'C#'),(2,'D'),(3,'D#'),(4,'E'),(5,'F'),
  (6,'F#'),(7,'G'),(8,'G#'),(9,'A'),(10,'A#'),(11,'B');

CREATE TABLE instrument (
  id           text PRIMARY KEY,
  display_name text NOT NULL
);

-- Tunings keep strings as ordered child rows: duplicate open notes (courses)
-- survive, per ADR 0007 rider 1 ("Tuning.open_notes must not collapse
-- duplicate strings").
CREATE TABLE tuning (
  id            serial PRIMARY KEY,
  instrument_id text NOT NULL REFERENCES instrument(id),
  key           text NOT NULL,
  display_name  text NOT NULL,
  UNIQUE (instrument_id, key)
);
CREATE TABLE tuning_string (
  tuning_id    int      NOT NULL REFERENCES tuning(id) ON DELETE CASCADE,
  string_index smallint NOT NULL CHECK (string_index >= 1), -- 1 = lowest-listed string
  note_name    text     NOT NULL,
  midi         smallint NOT NULL CHECK (midi BETWEEN 0 AND 127),
  PRIMARY KEY (tuning_id, string_index)
);

-- Relative chord templates (the Mongo `chords` collection): no root, the
-- pitch-class set is relative to the chord root (0).
CREATE TABLE chord_template (
  id                int PRIMARY KEY,
  name              text NOT NULL,
  quality           text NOT NULL,
  extension         text NOT NULL,
  stacking_type     text NOT NULL,
  note_count        smallint NOT NULL,
  pitch_class_set   smallint[] NOT NULL,
  interval_semitones smallint[] NOT NULL,
  parent_scale      text,
  scale_degree      smallint,
  construction_type text,
  description       text,
  CONSTRAINT chord_template_pcs_valid  CHECK (pcs_valid(pitch_class_set)),
  CONSTRAINT chord_template_has_root   CHECK (0 = ANY (pitch_class_set)),
  CONSTRAINT chord_template_note_count CHECK (note_count = cardinality(pitch_class_set)),
  CONSTRAINT chord_template_intervals  CHECK (cardinality(interval_semitones) = note_count - 1),
  CONSTRAINT chord_template_degree     CHECK (scale_degree IS NULL OR scale_degree BETWEEN 1 AND 12),
  CONSTRAINT chord_template_name_uq    UNIQUE (name)
);
CREATE INDEX chord_template_pcs_gin ON chord_template USING gin (pitch_class_set);   -- containment (@>)
CREATE INDEX chord_template_pcs_btree ON chord_template (pitch_class_set);          -- equality

-- Canonical chord identity: a root plus a relative pitch-class set.
CREATE TABLE chord (
  id              serial PRIMARY KEY,
  symbol          text NOT NULL UNIQUE,
  root_pc         smallint NOT NULL REFERENCES pitch_class(pc),
  bass_pc         smallint REFERENCES pitch_class(pc),
  quality_suffix  text NOT NULL,
  relative_pcs    smallint[],          -- NULL when the suffix is not understood
  CONSTRAINT chord_relative_pcs_valid CHECK (relative_pcs IS NULL OR (pcs_valid(relative_pcs) AND 0 = ANY (relative_pcs)))
);

CREATE TABLE progression (
  id                    serial PRIMARY KEY,
  name                  text NOT NULL,
  source                text NOT NULL,   -- ChordProgressions | Variation | TransposeTables
  category              text,
  difficulty            text,
  in_key                text,
  parent_progression_id int REFERENCES progression(id) ON DELETE CASCADE,
  UNIQUE NULLS NOT DISTINCT (parent_progression_id, name)
);
-- Ordered steps: composite key keeps repeats (E E E E A A ...) and order.
CREATE TABLE progression_step (
  progression_id int      NOT NULL REFERENCES progression(id) ON DELETE CASCADE,
  position       smallint NOT NULL CHECK (position >= 1),
  chord_id       int      NOT NULL REFERENCES chord(id),
  roman_numeral  text,
  PRIMARY KEY (progression_id, position)
);
CREATE INDEX progression_step_chord ON progression_step (chord_id);

CREATE TABLE voicing (
  id              text PRIMARY KEY,
  tuning_id       int NOT NULL REFERENCES tuning(id),
  diagram         text NOT NULL,
  frets           smallint[] NOT NULL,   -- tuning order, index 1 = string_index 1
  capo            smallint NOT NULL DEFAULT 0 CHECK (capo BETWEEN 0 AND 12),
  midi_notes      smallint[] NOT NULL,
  pitch_classes   smallint[] NOT NULL,
  root_pc         smallint REFERENCES pitch_class(pc),
  chord_name      text,
  min_fret        smallint,
  max_fret        smallint,
  difficulty      real,
  CONSTRAINT voicing_frets_valid   CHECK (frets_valid(frets)),
  CONSTRAINT voicing_some_sounding CHECK (cardinality(array_remove(frets, NULL)) > 0),
  CONSTRAINT voicing_fret_range    CHECK (min_fret IS NULL OR max_fret IS NULL OR min_fret <= max_fret),
  CONSTRAINT voicing_pcs_valid     CHECK (pcs_valid(pitch_classes))
);
CREATE INDEX voicing_root_tuning ON voicing (tuning_id, root_pc, min_fret);

-- Cross-table rule: the fret array must have one entry per tuning string and
-- the stored MIDI notes must equal open note + capo + fret per sounding string.
CREATE FUNCTION voicing_check() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
  n_strings int;
  expected  smallint[];
BEGIN
  SELECT count(*) INTO n_strings FROM tuning_string WHERE tuning_id = NEW.tuning_id;
  IF cardinality(NEW.frets) <> n_strings THEN
    RAISE EXCEPTION 'fret array has % entries, tuning has % strings', cardinality(NEW.frets), n_strings
      USING ERRCODE = 'check_violation', CONSTRAINT = 'voicing_string_count';
  END IF;
  SELECT array_agg(ts.midi + NEW.capo + NEW.frets[ts.string_index] ORDER BY 1)
    INTO expected
    FROM tuning_string ts
   WHERE ts.tuning_id = NEW.tuning_id AND NEW.frets[ts.string_index] IS NOT NULL;
  IF expected IS DISTINCT FROM (SELECT array_agg(m ORDER BY m) FROM unnest(NEW.midi_notes) m) THEN
    RAISE EXCEPTION 'midi notes % do not match frets on tuning (expected %)', NEW.midi_notes, expected
      USING ERRCODE = 'check_violation', CONSTRAINT = 'voicing_midi_matches_frets';
  END IF;
  RETURN NEW;
END $$;
CREATE TRIGGER voicing_check BEFORE INSERT OR UPDATE ON voicing
  FOR EACH ROW EXECUTE FUNCTION voicing_check();

CREATE TABLE app_user (
  id                  text PRIMARY KEY,        -- Mongo ObjectId hex
  email_hash          text UNIQUE,
  provider            text NOT NULL,
  provider_user_hash  text,
  roles               text[] NOT NULL DEFAULT '{}',
  created_at          timestamptz NOT NULL,
  last_login_at       timestamptz,
  UNIQUE (provider, provider_user_hash)
);
CREATE TABLE refresh_token (
  id          text PRIMARY KEY,
  user_id     text NOT NULL REFERENCES app_user(id) ON DELETE CASCADE,
  token_hash  text NOT NULL UNIQUE,
  created_at  timestamptz NOT NULL,
  expires_at  timestamptz NOT NULL,
  revoked_at  timestamptz,
  CONSTRAINT refresh_token_expiry  CHECK (expires_at > created_at),
  CONSTRAINT refresh_token_revoked CHECK (revoked_at IS NULL OR revoked_at >= created_at)
);
CREATE INDEX refresh_token_active ON refresh_token (user_id) WHERE revoked_at IS NULL;

CREATE TABLE tab (
  id             text PRIMARY KEY,
  source_id      text,
  external_id    text,
  format         text NOT NULL,
  content_length int NOT NULL CHECK (content_length >= 0),
  UNIQUE (source_id, external_id)
);

-- Rows the constraints rejected, with the violated rule: these are findings.
CREATE TABLE load_reject (
  id         bigserial PRIMARY KEY,
  table_name text NOT NULL,
  source_key text NOT NULL,
  constraint_name text,
  message    text NOT NULL,
  row_data   jsonb
);
