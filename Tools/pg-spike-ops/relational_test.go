package main

import (
	"reflect"
	"testing"
)

func TestNoteMidi(t *testing.T) {
	cases := map[string]int{"E2": 40, "A2": 45, "E4": 64, "F#3": 54, "Bb2": 46, "C-1": 0, "Cb4": 59}
	for n, want := range cases {
		got, ok := noteMidi(n)
		if !ok || got != want {
			t.Errorf("noteMidi(%q) = %d, %v; want %d", n, got, ok, want)
		}
	}
	if _, ok := noteMidi("|"); ok {
		t.Error("noteMidi(\"|\") should fail: the harp-guitar group separator is not a note")
	}
}

func TestParseChord(t *testing.T) {
	c, ok := parseChord("Dm7b5")
	if !ok || c.Root != 2 || c.Suffix != "m7b5" || !reflect.DeepEqual(c.PCS, []int{0, 3, 6, 10}) {
		t.Fatalf("Dm7b5 parsed as %+v", c)
	}
	c, ok = parseChord("Dsus2/F#")
	if !ok || c.Root != 2 || c.Bass == nil || *c.Bass != 6 || !reflect.DeepEqual(c.PCS, []int{0, 2, 7}) {
		t.Fatalf("Dsus2/F# parsed as %+v", c)
	}
	c, ok = parseChord("Cb")
	if !ok || c.Root != 11 {
		t.Fatalf("Cb root = %d, want 11", c.Root)
	}
	if c, _ := parseChord("Gx9"); c.PCS != nil {
		t.Fatalf("unknown suffix must leave PCS nil, got %v", c.PCS)
	}
}

func TestPercentiles(t *testing.T) {
	var xs []float64
	for i := 1; i <= 100; i++ {
		xs = append(xs, float64(i))
	}
	p := percentiles(xs)
	if p.N != 100 || p.P50 != 50 || p.P95 != 95 || p.P99 != 99 || p.Max != 100 {
		t.Fatalf("percentiles = %+v", p)
	}
}

func TestDockerRefusesOtherContainers(t *testing.T) {
	if _, err := docker("restart", "ga-mongodb"); err == nil {
		t.Fatal("docker() must refuse to touch any ga-* container other than ga-pg-ops")
	}
}
