package main

import (
	"bufio"
	"context"
	_ "embed"
	"encoding/json"
	"errors"
	"flag"
	"fmt"
	"os"
	"path/filepath"
	"regexp"
	"sort"
	"strconv"
	"strings"
	"time"

	"github.com/jackc/pgx/v5"
	"github.com/jackc/pgx/v5/pgconn"
	"github.com/jackc/pgx/v5/pgxpool"
	"gopkg.in/yaml.v3"
)

//go:embed sql/relational.sql
var relationalSQL string

type loadStats struct {
	Table    string         `json:"table"`
	Source   string         `json:"source"`
	Read     int            `json:"read"`
	Inserted int            `json:"inserted"`
	Rejected int            `json:"rejected"`
	ByRule   map[string]int `json:"rejected_by_rule,omitempty"`
}

type relLoader struct {
	ctx   context.Context
	pool  *pgxpool.Pool
	stats map[string]*loadStats
	order []string
}

func (l *relLoader) stat(table, source string) *loadStats {
	if s, ok := l.stats[table]; ok {
		return s
	}
	s := &loadStats{Table: table, Source: source, ByRule: map[string]int{}}
	l.stats[table] = s
	l.order = append(l.order, table)
	return s
}

// insert runs one INSERT; a constraint failure is recorded as a finding.
func (l *relLoader) insert(table, source, key string, row any, sql string, args ...any) (bool, error) {
	s := l.stat(table, source)
	s.Read++
	_, err := l.pool.Exec(l.ctx, sql, args...)
	if err == nil {
		s.Inserted++
		return true, nil
	}
	var pgErr *pgconn.PgError
	if !errors.As(err, &pgErr) || !strings.HasPrefix(pgErr.Code, "23") {
		return false, fmt.Errorf("%s %s: %w", table, key, err)
	}
	rule := pgErr.ConstraintName
	if rule == "" {
		rule = pgErr.Code
	}
	s.Rejected++
	s.ByRule[rule]++
	data, _ := json.Marshal(row)
	_, err = l.pool.Exec(l.ctx,
		`INSERT INTO music.load_reject(table_name, source_key, constraint_name, message, row_data) VALUES ($1,$2,$3,$4,$5)`,
		table, key, rule, pgErr.Message, data)
	return false, err
}

func runRelational(args []string) error {
	fs := flag.NewFlagSet("relational", flag.ExitOnError)
	exportDir := fs.String("export", "", "directory with the read-only Mongo JSONL export")
	configDir := fs.String("config", "", "Common/GA.Business.Config directory")
	outDir := fs.String("out", "", "results directory")
	queryRuns := fs.Int("query-runs", 50, "timed repetitions per representative query")
	_ = fs.Parse(args)
	if *exportDir == "" || *configDir == "" || *outDir == "" {
		return errors.New("-export, -config and -out are required")
	}
	ctx := context.Background()
	pool, err := connect(ctx, 4)
	if err != nil {
		return err
	}
	defer pool.Close()
	if _, err := pool.Exec(ctx, relationalSQL); err != nil {
		return fmt.Errorf("schema: %w", err)
	}
	l := &relLoader{ctx: ctx, pool: pool, stats: map[string]*loadStats{}}
	start := time.Now()

	tunings, err := l.loadInstruments(filepath.Join(*configDir, "Instruments.yaml"))
	if err != nil {
		return err
	}
	if err := l.loadProgressions(filepath.Join(*configDir, "ChordProgressions.yaml")); err != nil {
		return err
	}
	audit, err := l.loadChordTemplates(filepath.Join(*exportDir, "chords.jsonl"))
	if err != nil {
		return err
	}
	orientation, err := l.loadVoicings(filepath.Join(*exportDir, "voicings.jsonl"), tunings)
	if err != nil {
		return err
	}
	tokenHygiene, err := l.loadAuth(*exportDir)
	if err != nil {
		return err
	}
	if err := l.loadTabs(filepath.Join(*exportDir, "tabs.jsonl")); err != nil {
		return err
	}
	loadDur := time.Since(start)
	if _, err := pool.Exec(ctx, "VACUUM ANALYZE"); err != nil {
		return err
	}

	var stats []*loadStats
	for _, t := range l.order {
		stats = append(stats, l.stats[t])
	}
	summary := map[string]any{
		"generated_at":                      time.Now().UTC().Format(time.RFC3339),
		"load_seconds":                      round3(loadDur.Seconds()),
		"tables":                            stats,
		"chord_template_audit":              audit,
		"voicing_diagram_orientation_audit": orientation,
		"refresh_token_hygiene":             tokenHygiene,
	}
	if err := writeJSON(filepath.Join(*outDir, "relational-load.json"), summary); err != nil {
		return err
	}
	if err := l.exportRejects(filepath.Join(*outDir, "relational-rejects.csv")); err != nil {
		return err
	}
	if err := l.exportSizes(filepath.Join(*outDir, "relational-sizes.csv")); err != nil {
		return err
	}
	if err := l.runQueries(filepath.Join(*outDir, "relational-queries.csv"), *queryRuns); err != nil {
		return err
	}
	for _, s := range stats {
		fmt.Printf("%-18s read=%-6d inserted=%-6d rejected=%-5d %v\n", s.Table, s.Read, s.Inserted, s.Rejected, s.ByRule)
	}
	fmt.Printf("chord_template audit: %v\nload: %.2fs\n", audit, loadDur.Seconds())
	return nil
}

func writeJSON(path string, v any) error {
	if err := os.MkdirAll(filepath.Dir(path), 0o755); err != nil {
		return err
	}
	b, err := json.MarshalIndent(v, "", "  ")
	if err != nil {
		return err
	}
	return os.WriteFile(path, append(b, '\n'), 0o644)
}

// ── Notes and chord symbols ────────────────────────────────────────────────

var noteRe = regexp.MustCompile(`^([A-G])(#|b)?(-?\d)$`)
var letterPC = map[string]int{"C": 0, "D": 2, "E": 4, "F": 5, "G": 7, "A": 9, "B": 11}

func noteMidi(n string) (int, bool) {
	m := noteRe.FindStringSubmatch(n)
	if m == nil {
		return 0, false
	}
	pc := letterPC[m[1]]
	switch m[2] {
	case "#":
		pc++
	case "b":
		pc--
	}
	oct, _ := strconv.Atoi(m[3])
	return (oct+1)*12 + pc, true
}

var chordRe = regexp.MustCompile(`^([A-G])(#|b)?([^/]*)(?:/([A-G])(#|b)?)?$`)

// Relative pitch-class sets for the chord suffixes used in the YAML. An
// unknown suffix is stored with relative_pcs NULL and reported.
var suffixPCS = map[string][]int{
	"": {0, 4, 7}, "m": {0, 3, 7}, "5": {0, 7}, "dim": {0, 3, 6}, "aug": {0, 4, 8}, "+": {0, 4, 8},
	"sus2": {0, 2, 7}, "sus4": {0, 5, 7}, "6": {0, 4, 7, 9}, "m6": {0, 3, 7, 9},
	"7": {0, 4, 7, 10}, "maj7": {0, 4, 7, 11}, "m7": {0, 3, 7, 10}, "m7b5": {0, 3, 6, 10},
	"dim7": {0, 3, 6, 9}, "mMaj7": {0, 3, 7, 11}, "7sus4": {0, 5, 7, 10},
	"9": {0, 2, 4, 7, 10}, "maj9": {0, 2, 4, 7, 11}, "m9": {0, 2, 3, 7, 10}, "add9": {0, 2, 4, 7},
	"11": {0, 2, 4, 5, 7, 10}, "m11": {0, 2, 3, 5, 7, 10}, "13": {0, 2, 4, 7, 9, 10},
	"7(#11)": {0, 4, 6, 7, 10}, "7#11": {0, 4, 6, 7, 10}, "7b9": {0, 1, 4, 7, 10}, "7#9": {0, 3, 4, 7, 10},
	"5(add2)": {0, 2, 7},
}

func pcOf(letter, acc string) int {
	pc := letterPC[letter]
	switch acc {
	case "#":
		pc++
	case "b":
		pc--
	}
	return (pc + 12) % 12
}

type chordSym struct {
	Symbol string
	Root   int
	Bass   *int
	Suffix string
	PCS    []int
}

func parseChord(sym string) (chordSym, bool) {
	m := chordRe.FindStringSubmatch(strings.TrimSpace(sym))
	if m == nil {
		return chordSym{}, false
	}
	c := chordSym{Symbol: sym, Root: pcOf(m[1], m[2]), Suffix: m[3]}
	if m[4] != "" {
		b := pcOf(m[4], m[5])
		c.Bass = &b
	}
	if p, ok := suffixPCS[c.Suffix]; ok {
		c.PCS = append([]int(nil), p...)
		sort.Ints(c.PCS)
	}
	return c, true
}

// ── Instruments.yaml → instrument, tuning, tuning_string ───────────────────

type tuningKey struct{ instrument, key string }

func (l *relLoader) loadInstruments(path string) (map[tuningKey]int, error) {
	raw, err := os.ReadFile(path)
	if err != nil {
		return nil, err
	}
	var doc yaml.Node
	if err := yaml.Unmarshal(raw, &doc); err != nil {
		return nil, err
	}
	ids := map[tuningKey]int{}
	root := doc.Content[0]
	src := "Instruments.yaml"
	for i := 0; i+1 < len(root.Content); i += 2 {
		instr, body := root.Content[i].Value, root.Content[i+1]
		display := instr
		for j := 0; j+1 < len(body.Content); j += 2 {
			if body.Content[j].Value == "DisplayName" {
				display = body.Content[j+1].Value
			}
		}
		if _, err := l.insert("instrument", src, instr, instr,
			`INSERT INTO music.instrument(id, display_name) VALUES ($1,$2)`, instr, display); err != nil {
			return nil, err
		}
		for j := 0; j+1 < len(body.Content); j += 2 {
			key, tn := body.Content[j].Value, body.Content[j+1]
			if tn.Kind != yaml.MappingNode {
				continue
			}
			var tDisplay, notes string
			for k := 0; k+1 < len(tn.Content); k += 2 {
				switch tn.Content[k].Value {
				case "DisplayName":
					tDisplay = tn.Content[k+1].Value
				case "Tuning":
					notes = tn.Content[k+1].Value
				}
			}
			if notes == "" {
				continue
			}
			var id int
			err := l.pool.QueryRow(l.ctx,
				`INSERT INTO music.tuning(instrument_id, key, display_name) VALUES ($1,$2,$3) RETURNING id`,
				instr, key, tDisplay).Scan(&id)
			s := l.stat("tuning", src)
			s.Read++
			if err != nil {
				return nil, fmt.Errorf("tuning %s/%s: %w", instr, key, err)
			}
			s.Inserted++
			ids[tuningKey{instr, key}] = id
			for idx, n := range strings.Fields(notes) {
				midi, ok := noteMidi(n)
				if !ok {
					midi = -1 // rejected by the CHECK and recorded as a finding
				}
				if _, err := l.insert("tuning_string", src, fmt.Sprintf("%s/%s#%d", instr, key, idx+1),
					map[string]any{"note": n},
					`INSERT INTO music.tuning_string(tuning_id, string_index, note_name, midi) VALUES ($1,$2,$3,$4)`,
					id, idx+1, n, midi); err != nil {
					return nil, err
				}
			}
		}
	}
	return ids, nil
}

// ── ChordProgressions.yaml → chord, progression, progression_step ─────────

type progYAML struct {
	Name          string     `yaml:"Name"`
	Category      string     `yaml:"Category"`
	Difficulty    string     `yaml:"Difficulty"`
	InKey         string     `yaml:"InKey"`
	Key           string     `yaml:"Key"`
	RomanNumerals []string   `yaml:"RomanNumerals"`
	Chords        []string   `yaml:"Chords"`
	Variations    []progYAML `yaml:"Variations"`
	Rows          []progYAML `yaml:"Rows"`
}

type progDoc struct {
	ChordProgressions []progYAML `yaml:"ChordProgressions"`
	TransposeTables   []progYAML `yaml:"TransposeTables"`
}

func (l *relLoader) chordID(sym string) (int, error) {
	c, ok := parseChord(sym)
	if !ok {
		return 0, fmt.Errorf("unparseable chord symbol %q", sym)
	}
	var pcs any
	if c.PCS != nil {
		pcs = c.PCS
	}
	var id int
	err := l.pool.QueryRow(l.ctx, `
		INSERT INTO music.chord(symbol, root_pc, bass_pc, quality_suffix, relative_pcs)
		VALUES ($1,$2,$3,$4,$5)
		ON CONFLICT (symbol) DO UPDATE SET symbol = EXCLUDED.symbol
		RETURNING id`, c.Symbol, c.Root, c.Bass, c.Suffix, pcs).Scan(&id)
	return id, err
}

func (l *relLoader) insertProgression(p progYAML, source string, parent *int, src string) error {
	var id int
	key := p.Key
	if p.InKey != "" {
		key = p.InKey
	}
	s := l.stat("progression", src)
	s.Read++
	err := l.pool.QueryRow(l.ctx, `
		INSERT INTO music.progression(name, source, category, difficulty, in_key, parent_progression_id)
		VALUES ($1,$2,$3,$4,$5,$6) RETURNING id`,
		p.Name, source, nullIfEmpty(p.Category), nullIfEmpty(p.Difficulty), nullIfEmpty(key), parent).Scan(&id)
	if err != nil {
		var pgErr *pgconn.PgError
		if errors.As(err, &pgErr) && strings.HasPrefix(pgErr.Code, "23") {
			s.Rejected++
			s.ByRule[pgErr.ConstraintName]++
			return nil
		}
		return fmt.Errorf("progression %q: %w", p.Name, err)
	}
	s.Inserted++
	if len(p.RomanNumerals) > 0 && len(p.RomanNumerals) != len(p.Chords) {
		ls := l.stat("progression", src)
		ls.ByRule["finding:roman_numeral_count_mismatch"]++
	}
	for i, sym := range p.Chords {
		cid, err := l.chordID(sym)
		if err != nil {
			return err
		}
		var roman any
		if i < len(p.RomanNumerals) {
			roman = p.RomanNumerals[i]
		}
		if _, err := l.insert("progression_step", src, fmt.Sprintf("%s#%d", p.Name, i+1), sym,
			`INSERT INTO music.progression_step(progression_id, position, chord_id, roman_numeral) VALUES ($1,$2,$3,$4)`,
			id, i+1, cid, roman); err != nil {
			return err
		}
	}
	for _, v := range p.Variations {
		if err := l.insertProgression(v, "Variation", &id, src); err != nil {
			return err
		}
	}
	for _, r := range p.Rows {
		r.Name = fmt.Sprintf("%s [%s]", p.Name, r.Key)
		if err := l.insertProgression(r, "TransposeTables", &id, src); err != nil {
			return err
		}
	}
	return nil
}

func nullIfEmpty(s string) any {
	if s == "" {
		return nil
	}
	return s
}

func (l *relLoader) loadProgressions(path string) error {
	raw, err := os.ReadFile(path)
	if err != nil {
		return err
	}
	var doc progDoc
	if err := yaml.Unmarshal(raw, &doc); err != nil {
		return err
	}
	src := "ChordProgressions.yaml"
	for _, p := range doc.ChordProgressions {
		if err := l.insertProgression(p, "ChordProgressions", nil, src); err != nil {
			return err
		}
	}
	for _, t := range doc.TransposeTables {
		if err := l.insertProgression(t, "TransposeTables", nil, src); err != nil {
			return err
		}
	}
	return nil
}

// ── Mongo chords → chord_template ─────────────────────────────────────────

type mongoChord struct {
	ID           int    `json:"Id"`
	Name         string `json:"Name"`
	Quality      string `json:"Quality"`
	Extension    string `json:"Extension"`
	StackingType string `json:"StackingType"`
	NoteCount    int    `json:"NoteCount"`
	Intervals    []struct {
		Semitones int `json:"Semitones"`
	} `json:"Intervals"`
	PitchClassSet    []int  `json:"PitchClassSet"`
	ParentScale      string `json:"ParentScale"`
	ScaleDegree      *int   `json:"ScaleDegree"`
	ConstructionType string `json:"ConstructionType"`
	Description      string `json:"Description"`
}

func readJSONL(path string, fn func([]byte) error) error {
	f, err := os.Open(path)
	if err != nil {
		return err
	}
	defer f.Close()
	sc := bufio.NewScanner(f)
	sc.Buffer(make([]byte, 1<<20), 16<<20)
	for sc.Scan() {
		line := sc.Bytes()
		if len(strings.TrimSpace(string(line))) == 0 {
			continue
		}
		if err := fn(line); err != nil {
			return err
		}
	}
	return sc.Err()
}

func (l *relLoader) loadChordTemplates(path string) (map[string]int, error) {
	var rows []mongoChord
	if err := readJSONL(path, func(b []byte) error {
		var c mongoChord
		if err := json.Unmarshal(b, &c); err != nil {
			return err
		}
		rows = append(rows, c)
		return nil
	}); err != nil {
		return nil, err
	}
	// Independent per-rule audit (a row can break several rules; the insert
	// below only reports the first one PostgreSQL hits).
	audit := map[string]int{"rows": len(rows)}
	names := map[string]int{}
	for _, c := range rows {
		names[c.Name]++
		sorted := sort.IntsAreSorted(c.PitchClassSet)
		dup := false
		for i := 1; i < len(c.PitchClassSet); i++ {
			if c.PitchClassSet[i] == c.PitchClassSet[i-1] {
				dup = true
			}
		}
		if !sorted || dup {
			audit["pcs_not_strictly_increasing"]++
		}
		has0 := false
		for _, v := range c.PitchClassSet {
			if v == 0 {
				has0 = true
			}
			if v < 0 || v > 11 {
				audit["pcs_out_of_range"]++
			}
		}
		if !has0 {
			audit["pcs_missing_root_0"]++
		}
		if c.NoteCount != len(c.PitchClassSet) {
			audit["note_count_ne_pcs_cardinality"]++
		}
		if len(c.Intervals) != c.NoteCount-1 {
			audit["interval_count_ne_note_count_minus_1"]++
		}
	}
	for _, n := range names {
		if n > 1 {
			audit["duplicate_name_groups"]++
			audit["duplicate_name_extra_rows"] += n - 1
		}
	}
	for _, c := range rows {
		semis := make([]int, 0, len(c.Intervals))
		for _, iv := range c.Intervals {
			semis = append(semis, iv.Semitones)
		}
		if _, err := l.insert("chord_template", "mongo guitar-alchemist.chords", strconv.Itoa(c.ID), c, `
			INSERT INTO music.chord_template(id, name, quality, extension, stacking_type, note_count,
			  pitch_class_set, interval_semitones, parent_scale, scale_degree, construction_type, description)
			VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12)`,
			c.ID, c.Name, c.Quality, c.Extension, c.StackingType, c.NoteCount, c.PitchClassSet, semis,
			nullIfEmpty(c.ParentScale), c.ScaleDegree, nullIfEmpty(c.ConstructionType), nullIfEmpty(c.Description)); err != nil {
			return nil, err
		}
	}
	return audit, nil
}

// ── Mongo voicings → voicing ──────────────────────────────────────────────

type mongoVoicing struct {
	ID           string   `json:"id"`
	Diagram      string   `json:"diagram"`
	ChordName    string   `json:"chordName"`
	MidiNotes    []int    `json:"midiNotes"`
	PitchClasses []int    `json:"pitchClasses"`
	Tuning       string   `json:"tuning"`
	Capo         int      `json:"capoPosition"`
	RootPC       *int     `json:"rootPitchClass"`
	MinFret      *int     `json:"minFret"`
	MaxFret      *int     `json:"maxFret"`
	Difficulty   *float64 `json:"difficultyScore"`
}

// loadVoicings also audits the diagram string order independently of the
// trigger: which order (lowest string first, or highest first) reproduces
// the stored MIDI notes.
func (l *relLoader) loadVoicings(path string, tunings map[tuningKey]int) (map[string]int, error) {
	src := "mongo guitaralchemist.voicings"
	audit := map[string]int{}
	openMidi := map[int][]int{}
	sortedKey := func(xs []int) string {
		s := append([]int(nil), xs...)
		sort.Ints(s)
		return fmt.Sprint(s)
	}
	err := readJSONL(path, func(b []byte) error {
		var v mongoVoicing
		if err := json.Unmarshal(b, &v); err != nil {
			return err
		}
		tid, ok := tunings[tuningKey{"Guitar", v.Tuning}]
		if !ok {
			s := l.stat("voicing", src)
			s.Read++
			s.Rejected++
			s.ByRule["unknown_tuning:"+v.Tuning]++
			return nil
		}
		// Diagrams list strings from the highest-pitched to the lowest
		// (e.g. "3-1-x-x-x-x" = G4 C4 on standard tuning); tuning_string
		// is ordered lowest first, so reverse.
		parts := strings.Split(v.Diagram, "-")
		frets := make([]*int, len(parts))
		for i, p := range parts {
			if p == "x" || p == "X" {
				continue
			}
			n, err := strconv.Atoi(p)
			if err != nil {
				n = -1
			}
			frets[len(parts)-1-i] = &n
		}
		if _, ok := openMidi[tid]; !ok {
			rows, err := l.pool.Query(l.ctx, `SELECT midi FROM music.tuning_string WHERE tuning_id = $1 ORDER BY string_index`, tid)
			if err != nil {
				return err
			}
			ms, err := pgx.CollectRows(rows, pgx.RowTo[int])
			if err != nil {
				return err
			}
			openMidi[tid] = ms
		}
		om := openMidi[tid]
		if len(om) == len(parts) {
			var lowFirst, highFirst []int
			for i, p := range parts {
				n, err := strconv.Atoi(p)
				if err != nil {
					continue
				}
				lowFirst = append(lowFirst, om[i]+v.Capo+n)
				highFirst = append(highFirst, om[len(om)-1-i]+v.Capo+n)
			}
			want := sortedKey(v.MidiNotes)
			lo, hi := sortedKey(lowFirst) == want, sortedKey(highFirst) == want
			switch {
			case lo && hi:
				audit["both_orders_match"]++
			case hi:
				audit["highest_string_first_only"]++
			case lo:
				audit["lowest_string_first_only"]++
			default:
				audit["neither_matches"]++
			}
		}
		_, err := l.insert("voicing", src, v.ID, v, `
			INSERT INTO music.voicing(id, tuning_id, diagram, frets, capo, midi_notes, pitch_classes,
			  root_pc, chord_name, min_fret, max_fret, difficulty)
			VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12)`,
			v.ID, tid, v.Diagram, frets, v.Capo, v.MidiNotes, v.PitchClasses, v.RootPC,
			nullIfEmpty(v.ChordName), v.MinFret, v.MaxFret, v.Difficulty)
		return err
	})
	return audit, err
}

// ── Mongo users / refresh_tokens / tabs ──────────────────────────────────

type oid struct {
	OID string `json:"$oid"`
}
type mdate struct {
	Date *time.Time `json:"$date"`
}

func (l *relLoader) loadAuth(dir string) (map[string]int, error) {
	if err := readJSONL(filepath.Join(dir, "users.jsonl"), func(b []byte) error {
		var u struct {
			ID        oid      `json:"_id"`
			Email     *string  `json:"email_h"`
			Provider  string   `json:"provider"`
			PUser     *string  `json:"providerUserId_h"`
			Roles     []string `json:"roles"`
			CreatedAt mdate    `json:"createdAt"`
			LastLogin *mdate   `json:"lastLoginAt"`
		}
		if err := json.Unmarshal(b, &u); err != nil {
			return err
		}
		var last *time.Time
		if u.LastLogin != nil {
			last = u.LastLogin.Date
		}
		if u.Roles == nil {
			u.Roles = []string{}
		}
		_, err := l.insert("app_user", "mongo guitar-alchemist.users", u.ID.OID, u, `
			INSERT INTO music.app_user(id, email_hash, provider, provider_user_hash, roles, created_at, last_login_at)
			VALUES ($1,$2,$3,$4,$5,$6,$7)`, u.ID.OID, u.Email, u.Provider, u.PUser, u.Roles, u.CreatedAt.Date, last)
		return err
	}); err != nil {
		return nil, err
	}
	if err := readJSONL(filepath.Join(dir, "refresh_tokens.jsonl"), func(b []byte) error {
		var t struct {
			ID        oid    `json:"_id"`
			UserID    oid    `json:"userId"`
			Hash      string `json:"tokenHash_h"`
			ExpiresAt mdate  `json:"expiresAt"`
			CreatedAt mdate  `json:"createdAt"`
			RevokedAt *mdate `json:"revokedAt"`
		}
		if err := json.Unmarshal(b, &t); err != nil {
			return err
		}
		var rev *time.Time
		if t.RevokedAt != nil {
			rev = t.RevokedAt.Date
		}
		_, err := l.insert("refresh_token", "mongo guitar-alchemist.refresh_tokens", t.ID.OID, t, `
			INSERT INTO music.refresh_token(id, user_id, token_hash, created_at, expires_at, revoked_at)
			VALUES ($1,$2,$3,$4,$5,$6)`, t.ID.OID, t.UserID.OID, t.Hash, t.CreatedAt.Date, t.ExpiresAt.Date, rev)
		return err
	}); err != nil {
		return nil, err
	}
	h := map[string]int{}
	var total, revoked, expiredNotRevoked, active int
	err := l.pool.QueryRow(l.ctx, `
		SELECT count(*),
		       count(*) FILTER (WHERE revoked_at IS NOT NULL),
		       count(*) FILTER (WHERE revoked_at IS NULL AND expires_at < now()),
		       count(*) FILTER (WHERE revoked_at IS NULL AND expires_at >= now())
		FROM music.refresh_token`).Scan(&total, &revoked, &expiredNotRevoked, &active)
	h["total"], h["revoked"], h["expired_not_revoked"], h["active"] = total, revoked, expiredNotRevoked, active
	return h, err
}

func (l *relLoader) loadTabs(path string) error {
	return readJSONL(path, func(b []byte) error {
		var t struct {
			ID         oid     `json:"_id"`
			SourceID   *string `json:"sourceId"`
			ExternalID *string `json:"externalId"`
			Format     string  `json:"format"`
			Length     int     `json:"contentLength"`
		}
		if err := json.Unmarshal(b, &t); err != nil {
			return err
		}
		_, err := l.insert("tab", "mongo guitaralchemist.tabs", t.ID.OID, t,
			`INSERT INTO music.tab(id, source_id, external_id, format, content_length) VALUES ($1,$2,$3,$4,$5)`,
			t.ID.OID, t.SourceID, t.ExternalID, t.Format, t.Length)
		return err
	})
}

// ── Outputs ──────────────────────────────────────────────────────────────

func (l *relLoader) exportRejects(path string) error {
	rows, err := l.pool.Query(l.ctx, `
		SELECT table_name, source_key, coalesce(constraint_name,''), message
		FROM music.load_reject ORDER BY table_name, constraint_name, source_key`)
	if err != nil {
		return err
	}
	out, err := pgx.CollectRows(rows, func(r pgx.CollectableRow) ([]string, error) {
		var a, b, c, d string
		err := r.Scan(&a, &b, &c, &d)
		return []string{a, b, c, d}, err
	})
	if err != nil {
		return err
	}
	return writeCSV(path, []string{"table", "source_key", "constraint", "message"}, out)
}

func (l *relLoader) exportSizes(path string) error {
	rows, err := l.pool.Query(l.ctx, `
		SELECT c.relname, c.reltuples::bigint,
		       pg_table_size(c.oid), pg_indexes_size(c.oid), pg_total_relation_size(c.oid)
		FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
		WHERE n.nspname = 'music' AND c.relkind = 'r' ORDER BY pg_total_relation_size(c.oid) DESC`)
	if err != nil {
		return err
	}
	out, err := pgx.CollectRows(rows, func(r pgx.CollectableRow) ([]string, error) {
		var name string
		var tuples, table, idx, total int64
		err := r.Scan(&name, &tuples, &table, &idx, &total)
		return []string{name, strconv.FormatInt(tuples, 10), strconv.FormatInt(table, 10),
			strconv.FormatInt(idx, 10), strconv.FormatInt(total, 10)}, err
	})
	if err != nil {
		return err
	}
	return writeCSV(path, []string{"table", "rows_estimate", "table_bytes", "index_bytes", "total_bytes"}, out)
}

type relQuery struct {
	Name string
	SQL  string
	Args []any
}

var relQueries = []relQuery{
	{"q1_templates_containing_major_third_and_b7", `
		SELECT count(*) FROM music.chord_template WHERE pitch_class_set @> '{4,10}'::smallint[]`, nil},
	{"q2_progression_steps_ordered", `
		SELECT p.name, s.position, c.symbol, pc.name
		FROM music.progression p
		JOIN music.progression_step s ON s.progression_id = p.id
		JOIN music.chord c ON c.id = s.chord_id
		JOIN music.pitch_class pc ON pc.pc = c.root_pc
		WHERE p.name = $1 AND p.parent_progression_id IS NULL ORDER BY s.position`, []any{"ii-V-I"}},
	{"q3_ii_V_transitions_any_progression", `
		SELECT count(*) FROM music.progression_step a
		JOIN music.progression_step b ON b.progression_id = a.progression_id AND b.position = a.position + 1
		JOIN music.chord ca ON ca.id = a.chord_id JOIN music.chord cb ON cb.id = b.chord_id
		WHERE ca.quality_suffix = 'm7' AND cb.quality_suffix = '7' AND (cb.root_pc - ca.root_pc + 12) % 12 = 5`, nil},
	{"q4_voicings_root_C_low_position_standard", `
		SELECT v.id, v.diagram FROM music.voicing v JOIN music.tuning t ON t.id = v.tuning_id
		WHERE t.instrument_id = 'Guitar' AND t.key = 'Standard' AND v.root_pc = 0 AND v.min_fret <= 5
		ORDER BY v.difficulty LIMIT 20`, nil},
	{"q5_progression_chords_with_catalog_template", `
		SELECT count(DISTINCT c.id) FILTER (WHERE EXISTS (
		         SELECT 1 FROM music.chord_template t WHERE t.pitch_class_set = c.relative_pcs)),
		       count(DISTINCT c.id)
		FROM music.chord c`, nil},
	{"q6_active_refresh_token_lookup_by_hash", `
		SELECT u.id, u.roles FROM music.refresh_token t JOIN music.app_user u ON u.id = t.user_id
		WHERE t.token_hash = $1 AND t.revoked_at IS NULL AND t.expires_at > now()`, []any{"0000000000000000"}},
	{"q7_recursive_variation_tree", `
		WITH RECURSIVE tree AS (
		  SELECT id, name, 0 AS depth FROM music.progression WHERE parent_progression_id IS NULL
		  UNION ALL
		  SELECT p.id, p.name, t.depth + 1 FROM music.progression p JOIN tree t ON p.parent_progression_id = t.id)
		SELECT depth, count(*) FROM tree GROUP BY depth ORDER BY depth`, nil},
	{"q8_tunings_with_duplicate_open_notes", `
		SELECT t.instrument_id, t.key, count(*) - count(DISTINCT s.midi) AS duplicate_strings
		FROM music.tuning t JOIN music.tuning_string s ON s.tuning_id = t.id
		GROUP BY t.id HAVING count(*) > count(DISTINCT s.midi)`, nil},
}

func (l *relLoader) runQueries(path string, runs int) error {
	var out [][]string
	for _, q := range relQueries {
		var samples []float64
		var nrows int
		for i := 0; i < runs+3; i++ { // 3 warm-up runs discarded
			t0 := hrNow()
			rows, err := l.pool.Query(l.ctx, q.SQL, q.Args...)
			if err != nil {
				return fmt.Errorf("%s: %w", q.Name, err)
			}
			n := 0
			for rows.Next() {
				n++
			}
			rows.Close()
			if err := rows.Err(); err != nil {
				return fmt.Errorf("%s: %w", q.Name, err)
			}
			if i >= 3 {
				samples = append(samples, ms(hrSince(t0)))
			}
			nrows = n
		}
		p := percentiles(samples)
		// Server-side execution time (excludes the Docker Desktop port-forward
		// round trip, which dominates the client-side numbers above).
		var exec []float64
		for i := 0; i < 20; i++ {
			var plan []byte
			if err := l.pool.QueryRow(l.ctx, "EXPLAIN (ANALYZE, FORMAT JSON) "+q.SQL, q.Args...).Scan(&plan); err != nil {
				return fmt.Errorf("%s explain: %w", q.Name, err)
			}
			var parsed []struct {
				ExecutionTime float64 `json:"Execution Time"`
			}
			if err := json.Unmarshal(plan, &parsed); err != nil || len(parsed) == 0 {
				return fmt.Errorf("%s explain parse: %v", q.Name, err)
			}
			exec = append(exec, parsed[0].ExecutionTime)
		}
		e := percentiles(exec)
		out = append(out, []string{q.Name, strconv.Itoa(nrows), strconv.Itoa(p.N),
			fmt.Sprint(p.P50), fmt.Sprint(p.P95), fmt.Sprint(p.P99), fmt.Sprint(p.Max), fmt.Sprint(e.P50), fmt.Sprint(e.P95)})
		fmt.Printf("%-48s rows=%-4d client p50=%.3fms p95=%.3fms server p50=%.3fms\n", q.Name, nrows, p.P50, p.P95, e.P50)
	}
	return writeCSV(path, []string{"query", "result_rows", "runs", "client_p50_ms", "client_p95_ms", "client_p99_ms",
		"client_max_ms", "server_exec_p50_ms", "server_exec_p95_ms"}, out)
}
