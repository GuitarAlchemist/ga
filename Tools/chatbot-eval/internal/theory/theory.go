// Package theory is an independent music-theory oracle for the chatbot eval: it reads chord
// symbols and fret diagrams and checks that a diagram plays the chord it is labelled with.
// It shares no code with GA's C# domain, so a bug there cannot hide here.
package theory

import (
	"fmt"
	"regexp"
	"strings"
)

// Standard tuning, low E to high e, as MIDI notes (E2 A2 D3 G3 B3 E4): a fretted low string can
// sound above an open higher one, so the bass is the lowest pitch, not the first string played.
var standardTuning = [6]int{40, 45, 50, 55, 59, 64}

// MaxSpan is the widest fretted stretch (highest minus lowest fretted note) counted playable.
const MaxSpan = 4

var letterPC = map[byte]int{'C': 0, 'D': 2, 'E': 4, 'F': 5, 'G': 7, 'A': 9, 'B': 11}

// Chord is a parsed chord symbol: the pitch classes it must contain, those it may contain,
// and the bass a slash chord names (-1 when none).
type Chord struct {
	Root     int
	Required map[int]bool
	Allowed  map[int]bool
	Bass     int
}

// Intervals in semitones above the root. Required intervals are the ones a voicing may not
// leave out; the fifth (and the root of extended chords) may be omitted, as guitarists do.
type quality struct{ all, required []int }

var qualities = map[string]quality{
	"":      {[]int{0, 4, 7}, []int{0, 4}},
	"maj":   {[]int{0, 4, 7}, []int{0, 4}},
	"m":     {[]int{0, 3, 7}, []int{0, 3}},
	"min":   {[]int{0, 3, 7}, []int{0, 3}},
	"-":     {[]int{0, 3, 7}, []int{0, 3}},
	"5":     {[]int{0, 7}, []int{0, 7}},
	"7":     {[]int{0, 4, 7, 10}, []int{0, 4, 10}},
	"maj7":  {[]int{0, 4, 7, 11}, []int{0, 4, 11}},
	"M7":    {[]int{0, 4, 7, 11}, []int{0, 4, 11}},
	"Δ":     {[]int{0, 4, 7, 11}, []int{0, 4, 11}},
	"Δ7":    {[]int{0, 4, 7, 11}, []int{0, 4, 11}},
	"m7":    {[]int{0, 3, 7, 10}, []int{0, 3, 10}},
	"min7":  {[]int{0, 3, 7, 10}, []int{0, 3, 10}},
	"-7":    {[]int{0, 3, 7, 10}, []int{0, 3, 10}},
	"mMaj7": {[]int{0, 3, 7, 11}, []int{0, 3, 11}},
	"m7b5":  {[]int{0, 3, 6, 10}, []int{0, 3, 6, 10}},
	"ø":     {[]int{0, 3, 6, 10}, []int{0, 3, 6, 10}},
	"ø7":    {[]int{0, 3, 6, 10}, []int{0, 3, 6, 10}},
	"dim":   {[]int{0, 3, 6}, []int{0, 3, 6}},
	"°":     {[]int{0, 3, 6}, []int{0, 3, 6}},
	"dim7":  {[]int{0, 3, 6, 9}, []int{0, 3, 6, 9}},
	"°7":    {[]int{0, 3, 6, 9}, []int{0, 3, 6, 9}},
	"aug":   {[]int{0, 4, 8}, []int{0, 4, 8}},
	"+":     {[]int{0, 4, 8}, []int{0, 4, 8}},
	"sus2":  {[]int{0, 2, 7}, []int{0, 2}},
	"sus4":  {[]int{0, 5, 7}, []int{0, 5}},
	"sus":   {[]int{0, 5, 7}, []int{0, 5}},
	"7sus4": {[]int{0, 5, 7, 10}, []int{0, 5, 10}},
	"6":     {[]int{0, 4, 7, 9}, []int{0, 4, 9}},
	"m6":    {[]int{0, 3, 7, 9}, []int{0, 3, 9}},
	"add9":  {[]int{0, 4, 7, 2}, []int{0, 4, 2}},
	"9":     {[]int{0, 4, 7, 10, 2}, []int{4, 10, 2}},
	"maj9":  {[]int{0, 4, 7, 11, 2}, []int{4, 11, 2}},
	"m9":    {[]int{0, 3, 7, 10, 2}, []int{3, 10, 2}},
	"7b9":   {[]int{0, 4, 7, 10, 1}, []int{4, 10, 1}},
	"7#9":   {[]int{0, 4, 7, 10, 3}, []int{4, 10, 3}},
	"13":    {[]int{0, 4, 7, 10, 2, 9}, []int{4, 10, 9}},
}

var chordSymbol = regexp.MustCompile(`^([A-G])(#|b|♯|♭)?(.*?)(?:/([A-G])(#|b|♯|♭)?)?$`)

func accidental(s string) int {
	switch s {
	case "#", "♯":
		return 1
	case "b", "♭":
		return -1
	}
	return 0
}

// ParseChord reads a chord symbol such as "Cmaj7", "F#m7b5" or "Dm7/C". ok is false for a
// quality the oracle does not know, so the caller reports the voicing unverified.
func ParseChord(symbol string) (Chord, bool) {
	m := chordSymbol.FindStringSubmatch(strings.TrimSpace(symbol))
	if m == nil {
		return Chord{}, false
	}
	q, ok := qualities[m[3]]
	if !ok {
		return Chord{}, false
	}
	root := (letterPC[m[1][0]] + accidental(m[2]) + 12) % 12
	c := Chord{Root: root, Required: map[int]bool{}, Allowed: map[int]bool{}, Bass: -1}
	for _, i := range q.all {
		c.Allowed[(root+i)%12] = true
	}
	for _, i := range q.required {
		c.Required[(root+i)%12] = true
	}
	if m[4] != "" {
		c.Bass = (letterPC[m[4][0]] + accidental(m[5]) + 12) % 12
		c.Allowed[c.Bass] = true
	}
	return c, true
}

// ParseDiagram reads "x-3-2-0-1-0" or "x32010", low E first; -1 is a muted string.
func ParseDiagram(diagram string) ([6]int, bool) {
	var frets [6]int
	var parts []string
	if strings.Contains(diagram, "-") {
		parts = strings.Split(diagram, "-")
	} else {
		parts = strings.Split(diagram, "")
	}
	if len(parts) != 6 {
		return frets, false
	}
	for i, p := range parts {
		if p == "x" || p == "X" {
			frets[i] = -1
			continue
		}
		n := 0
		if _, err := fmt.Sscanf(p, "%d", &n); err != nil || n < 0 || n > 24 {
			return frets, false
		}
		frets[i] = n
	}
	return frets, true
}

var noteNames = [12]string{"C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"}

// CheckVoicing reports what is wrong with playing chord as diagram in standard tuning:
// foreign notes, missing chord tones, a wrong slash bass, an unplayable stretch, fewer than
// three strings. verified is false when the chord or the diagram cannot be read.
func CheckVoicing(chord, diagram string) (problems []string, verified bool) {
	c, ok := ParseChord(chord)
	if !ok {
		return nil, false
	}
	frets, ok := ParseDiagram(diagram)
	if !ok {
		return nil, false
	}
	sounding, lowest := map[int]bool{}, -1 // lowest: the lowest MIDI note, -1 when nothing sounds
	strings_, minFret, maxFret := 0, 99, -1
	for s, f := range frets {
		if f < 0 {
			continue
		}
		note := standardTuning[s] + f
		sounding[note%12] = true
		if lowest < 0 || note < lowest {
			lowest = note
		}
		strings_++
		if f > 0 {
			minFret, maxFret = min(minFret, f), max(maxFret, f)
		}
	}
	for pc := range sounding {
		if !c.Allowed[pc] {
			problems = append(problems, "foreign note "+noteNames[pc])
		}
	}
	for pc := range c.Required {
		if !sounding[pc] {
			problems = append(problems, "missing chord tone "+noteNames[pc])
		}
	}
	if c.Bass >= 0 && lowest >= 0 && lowest%12 != c.Bass {
		problems = append(problems, fmt.Sprintf("bass is %s, not %s", noteNames[lowest%12], noteNames[c.Bass]))
	}
	if maxFret >= 0 && maxFret-minFret > MaxSpan {
		problems = append(problems, fmt.Sprintf("span of %d frets", maxFret-minFret))
	}
	if strings_ < 3 {
		problems = append(problems, fmt.Sprintf("only %d strings", strings_))
	}
	return problems, true
}

// Voicing is a chord symbol and the diagram an answer gives for it.
type Voicing struct{ Chord, Diagram string }

var (
	diagramPattern = regexp.MustCompile("`([xX0-9]{6}|[xX0-9]{1,2}(?:-[xX0-9]{1,2}){5})`")
	// "**Cmaj7** `...`" or "**Cmaj7** (`...`)": the bold symbol right before the diagram.
	boldSymbol = regexp.MustCompile(`\*\*([A-G][^*\s]{0,15})\*\*\s*\(?$`)
	// A chord named in prose: a letter, an accidental, then a spelled-out "major"/"minor" or
	// a symbol suffix, starting after a non-letter.
	chordToken = regexp.MustCompile(`(?:^|[^\p{L}\p{N}])([A-G](?:#|b|♯|♭)?)(\s+(?:major|minor)\b|[A-Za-z0-9#♯♭°ø+Δ\-]*(?:/[A-G](?:#|b|♯|♭)?)?)`)
)

// lookBack is how far before a diagram, on the same line, the chord it plays is looked for.
const lookBack = 48

// ExtractVoicings finds each backticked diagram and the chord named just before it on the
// same line: "**Cmaj7** `x-3-2-0-0-0`", "**C major** — `x32010`", "Open D major is shaped
// `x-x-0-2-3-2`". The chord is looked for after the previous diagram. A bold symbol is taken as written, so an unknown quality is reported
// unverified; a chord named in prose counts only when the oracle can read it, so words such
// as "Don't" are not taken for chords. A diagram with no chord before it is skipped.
func ExtractVoicings(answer string) []Voicing {
	var out []Voicing
	previousEnd := 0
	for _, loc := range diagramPattern.FindAllStringSubmatchIndex(answer, -1) {
		start := max(previousEnd, loc[0]-lookBack)
		previousEnd = loc[1]
		if nl := strings.LastIndexByte(answer[start:loc[0]], '\n'); nl >= 0 {
			start += nl + 1
		}
		before, diagram := answer[start:loc[0]], answer[loc[2]:loc[3]]
		if m := boldSymbol.FindStringSubmatch(before); m != nil {
			out = append(out, Voicing{m[1], diagram})
			continue
		}
		tokens := chordToken.FindAllStringSubmatch(before, -1)
		for i := len(tokens) - 1; i >= 0; i-- {
			if symbol := chordSymbolOf(tokens[i][1], tokens[i][2]); parses(symbol) {
				out = append(out, Voicing{symbol, diagram})
				break
			}
		}
	}
	return out
}

func parses(symbol string) bool {
	_, ok := ParseChord(symbol)
	return ok
}

// chordSymbolOf turns a root and a suffix into a symbol: "C"+" major" -> "C", "A"+" minor" -> "Am".
func chordSymbolOf(root, suffix string) string {
	switch strings.TrimSpace(suffix) {
	case "major":
		return root
	case "minor":
		return root + "m"
	}
	return root + suffix
}
