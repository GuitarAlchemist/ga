package main

// Go reader for the OPTK v4 index, mirroring
// Common/GA.Business.ML/Search/OptickIndexReader.cs (header layout, instrument
// ranges, msgpack metadata). Read-only: the file is loaded into memory.

import (
	"bytes"
	"encoding/binary"
	"fmt"
	"hash/crc32"
	"math"
	"os"
	"strings"
)

// Partition is one similarity partition in the compact (124-dim) layout, in
// EmbeddingSchema.SimilarityPartitions order. Weight is the float32 SimilarityWeight.
type Partition struct {
	Name   string
	Start  int
	Dim    int
	Weight float32
}

// CompactPartitions mirrors EmbeddingSchema.cs:120-140 (similarity role only), packed.
var CompactPartitions = []Partition{
	{"STRUCTURE", 0, 24, 0.45},
	{"MORPHOLOGY", 24, 24, 0.25},
	{"CONTEXT", 48, 12, 0.20},
	{"SYMBOLIC", 60, 12, 0.10},
	{"MODAL", 72, 40, 0.10},
	{"ROOT", 112, 12, 0.05},
}

const compactDim = 124

// compactLayoutV4 rebuilds EmbeddingSchema.BuildCompactLayoutV4; its CRC32 is the header schema hash.
func compactLayoutV4() string {
	parts := make([]string, 0, len(CompactPartitions))
	for _, p := range CompactPartitions {
		parts = append(parts, fmt.Sprintf("%s:%d-%d", p.Name, p.Start, p.Start+p.Dim-1))
	}
	return "optk-v4-pp-r:" + strings.Join(parts, ",")
}

type Meta struct {
	Diagram    string
	Instrument string
	MidiNotes  []int
	Quality    string
	HasQuality bool
}

type Optk struct {
	buf        []byte
	Dim        int
	Count      int64
	Ranges     [3][2]int64 // guitar, bass, ukulele: (firstIndex, count)
	metaOffs   int64
	vecOff     int64
	metaStart  int64
	metaLen    int64
	SchemaHash uint32
}

var InstrumentNames = []string{"guitar", "bass", "ukulele"}

func OpenOptk(path string) (*Optk, error) {
	buf, err := os.ReadFile(path)
	if err != nil {
		return nil, err
	}
	if !bytes.Equal(buf[0:4], []byte("OPTK")) {
		return nil, fmt.Errorf("bad magic")
	}
	le := binary.LittleEndian
	if v := le.Uint32(buf[4:]); v != 4 {
		return nil, fmt.Errorf("version %d", v)
	}
	o := &Optk{buf: buf}
	o.SchemaHash = le.Uint32(buf[12:])
	if want := crc32.ChecksumIEEE([]byte(compactLayoutV4())); o.SchemaHash != want {
		return nil, fmt.Errorf("schema hash file=%08X code=%08X", o.SchemaHash, want)
	}
	if e := le.Uint16(buf[16:]); e != 0xFEFF {
		return nil, fmt.Errorf("endian %X", e)
	}
	o.Dim = int(le.Uint32(buf[20:]))
	if o.Dim != compactDim {
		return nil, fmt.Errorf("dim %d", o.Dim)
	}
	o.Count = int64(le.Uint64(buf[24:]))
	cur := int64(40)
	var byteOffs [3]int64
	for i := 0; i < 3; i++ {
		byteOffs[i] = int64(le.Uint64(buf[cur:]))
		o.Ranges[i][1] = int64(le.Uint64(buf[cur+8:]))
		cur += 16
	}
	o.metaOffs = int64(le.Uint64(buf[cur:]))
	o.vecOff = int64(le.Uint64(buf[cur+8:]))
	o.metaStart = int64(le.Uint64(buf[cur+16:]))
	o.metaLen = int64(le.Uint64(buf[cur+24:]))
	for i := 0; i < 3; i++ {
		o.Ranges[i][0] = (byteOffs[i] - o.vecOff) / int64(o.Dim*4)
	}
	return o, nil
}

// Vec returns a copy of row i's compact vector.
func (o *Optk) Vec(i int64) []float32 {
	v := make([]float32, o.Dim)
	base := o.vecOff + i*int64(o.Dim)*4
	for j := 0; j < o.Dim; j++ {
		v[j] = math.Float32frombits(binary.LittleEndian.Uint32(o.buf[base+int64(j)*4:]))
	}
	return v
}

// InstrumentOf returns the instrument range a row belongs to.
func (o *Optk) InstrumentOf(i int64) string {
	for k, r := range o.Ranges {
		if i >= r[0] && i < r[0]+r[1] {
			return InstrumentNames[k]
		}
	}
	return ""
}

func (o *Optk) Meta(i int64) (Meta, error) {
	rec := int64(binary.LittleEndian.Uint64(o.buf[o.metaOffs+i*8:]))
	c := o.metaStart + rec
	p := &mpReader{b: o.buf, c: c, end: o.metaStart + o.metaLen}
	return p.record()
}

type mpReader struct {
	b   []byte
	c   int64
	end int64
}

func (p *mpReader) u8() byte { v := p.b[p.c]; p.c++; return v }
func (p *mpReader) be16() int {
	v := int(p.b[p.c])<<8 | int(p.b[p.c+1])
	p.c += 2
	return v
}
func (p *mpReader) be32() int {
	v := int(uint32(p.b[p.c])<<24 | uint32(p.b[p.c+1])<<16 | uint32(p.b[p.c+2])<<8 | uint32(p.b[p.c+3]))
	p.c += 4
	return v
}

func (p *mpReader) record() (Meta, error) {
	var m Meta
	t := p.u8()
	var n int
	switch {
	case t&0xF0 == 0x80:
		n = int(t & 0x0F)
	case t == 0xDE:
		n = p.be16()
	case t == 0xDF:
		n = p.be32()
	default:
		return m, fmt.Errorf("map expected 0x%02X", t)
	}
	for k := 0; k < n; k++ {
		key, _, err := p.str()
		if err != nil {
			return m, err
		}
		switch key {
		case "diagram":
			m.Diagram, _, err = p.str()
		case "instrument":
			m.Instrument, _, err = p.str()
		case "midiNotes":
			m.MidiNotes, err = p.ints()
		case "quality_inferred":
			var ok bool
			m.Quality, ok, err = p.str()
			m.HasQuality = ok
		default:
			err = p.skip()
		}
		if err != nil {
			return m, err
		}
		if p.c > p.end {
			return m, fmt.Errorf("metadata overrun")
		}
	}
	return m, nil
}

// str returns (value, notNil, err).
func (p *mpReader) str() (string, bool, error) {
	t := p.u8()
	var n int
	switch {
	case t == 0xC0:
		return "", false, nil
	case t&0xE0 == 0xA0:
		n = int(t & 0x1F)
	case t == 0xD9:
		n = int(p.u8())
	case t == 0xDA:
		n = p.be16()
	case t == 0xDB:
		n = p.be32()
	default:
		return "", false, fmt.Errorf("string expected 0x%02X", t)
	}
	s := string(p.b[p.c : p.c+int64(n)])
	p.c += int64(n)
	return s, true, nil
}

func (p *mpReader) ints() ([]int, error) {
	t := p.u8()
	var n int
	switch {
	case t&0xF0 == 0x90:
		n = int(t & 0x0F)
	case t == 0xDC:
		n = p.be16()
	case t == 0xDD:
		n = p.be32()
	default:
		return nil, fmt.Errorf("array expected 0x%02X", t)
	}
	out := make([]int, n)
	for i := range out {
		t := p.u8()
		switch {
		case t&0x80 == 0:
			out[i] = int(t)
		case t&0xE0 == 0xE0:
			out[i] = int(int8(t))
		case t == 0xD0:
			out[i] = int(int8(p.u8()))
		case t == 0xD1:
			out[i] = int(int16(p.be16()))
		case t == 0xD2:
			out[i] = int(int32(p.be32()))
		case t == 0xCC:
			out[i] = int(p.u8())
		case t == 0xCD:
			out[i] = p.be16()
		case t == 0xCE:
			out[i] = p.be32()
		default:
			return nil, fmt.Errorf("int expected 0x%02X", t)
		}
	}
	return out, nil
}

func (p *mpReader) skip() error {
	t := p.u8()
	switch {
	case t == 0xC0 || t == 0xC2 || t == 0xC3, t&0x80 == 0, t&0xE0 == 0xE0:
	case t&0xE0 == 0xA0:
		p.c += int64(t & 0x1F)
	case t == 0xD9:
		p.c += int64(p.u8())
	case t == 0xDA:
		p.c += int64(p.be16())
	default:
		return fmt.Errorf("cannot skip 0x%02X", t)
	}
	return nil
}

// WeightedPartitionCosine over two compact vectors: Σ_p w_p · cos(a_p, b_p) in float64.
// Cosine is scale-invariant, so on the compact slices (raw slice / ‖raw slice‖ · √w)
// it equals the raw-vector EmbeddingSchema.WeightedPartitionCosine; zero slices
// contribute 0 (the C# NaN-skip).
func WeightedPartitionCosine(a, b []float32) float64 {
	s := 0.0
	for _, p := range CompactPartitions {
		var dot, na, nb float64
		for j := p.Start; j < p.Start+p.Dim; j++ {
			x, y := float64(a[j]), float64(b[j])
			dot += x * y
			na += x * x
			nb += y * y
		}
		if na == 0 || nb == 0 {
			continue
		}
		s += float64(p.Weight) * dot / (math.Sqrt(na) * math.Sqrt(nb))
	}
	return s
}

func Dot64(a, b []float32) float64 {
	s := 0.0
	for i := range a {
		s += float64(a[i]) * float64(b[i])
	}
	return s
}
