//! A guitar measured on real notes. Not wired into the demo: see README.md.
//!
//! A small data file holds, for each measured note, the vibrations
//! of every partial (frequency, decay, level, phase) and a 0.3 s remainder of the real attack.
//! A note = the sum of its damped vibrations + that remainder. A fret that was not measured borrows
//! the nearest measured fret of the same string and layer: partials are moved, body levels corrected.

pub const LANES: usize = 8;
const BLOCK: usize = 32;
const DECAY_EXP: f64 = 0.6;
const OPEN: [f32; 6] = [40.0, 45.0, 50.0, 55.0, 59.0, 64.0];
const STEP: [i32; 89] = [
    7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 19, 21, 23, 25, 28, 31, 34, 37, 41, 45, 50, 55, 60, 66,
    73, 80, 88, 97, 107, 118, 130, 143, 157, 173, 190, 209, 230, 253, 279, 307, 337, 371, 408, 449,
    494, 544, 598, 658, 724, 796, 876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066, 2272,
    2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871, 5358, 5894, 6484, 7132, 7845, 8630, 9493,
    10442, 11487, 12635, 13899, 15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767,
];
const STEP_MOVE: [i32; 8] = [-1, -1, -1, -1, 2, 4, 6, 8];

#[derive(Clone, Copy, PartialEq, Debug)]
pub enum Start {
    Same,
    Partial,
    Extra,
}
#[derive(Clone, Copy, Debug)]
pub struct Pole {
    pub hz: f64,
    pub decay: f64,
    pub amp: f64,
    pub phase: f64,
    pub start: Start,
}
pub struct Note {
    pub string: u8,
    pub layer: u8,
    pub fret: u8,
    pub f0: f32,
    pub glide: (f64, f64),
    pub poles: Vec<Pole>,
    pub fixed: usize,
    pub rest: Vec<f32>,
}
pub struct Guitar {
    pub notes: Vec<Note>,
    pub gain: f32,
    relief: Vec<f64>,
    lo: f64,
    hi: f64,
    sinc: Vec<f32>,
}

struct Read<'a> {
    b: &'a [u8],
    at: usize,
}
impl Read<'_> {
    fn take(&mut self, n: usize) -> Result<&[u8], &'static str> {
        let s = self.b.get(self.at..self.at + n).ok_or("file too short")?;
        self.at += n;
        Ok(s)
    }
    fn u8(&mut self) -> Result<u8, &'static str> {
        Ok(self.take(1)?[0])
    }
    fn u16(&mut self) -> Result<u16, &'static str> {
        let s = self.take(2)?;
        Ok(u16::from_le_bytes([s[0], s[1]]))
    }
    fn f32(&mut self) -> Result<f32, &'static str> {
        let s = self.take(4)?;
        let v = f32::from_le_bytes([s[0], s[1], s[2], s[3]]);
        if v.is_finite() {
            Ok(v)
        } else {
            Err("not a number")
        }
    }
}
/// 4-bit IMA ADPCM, low nibble first.
pub fn adpcm(bytes: &[u8], n: usize, first_step: u8) -> Vec<i32> {
    let (mut p, mut i) = (0i32, (first_step as i32).min(88));
    (0..n)
        .map(|k| {
            let c = (bytes[k / 2] >> (4 * (k % 2))) as i32 & 15;
            let s = STEP[i as usize];
            let mut q = s >> 3;
            if c & 4 != 0 {
                q += s;
            }
            if c & 2 != 0 {
                q += s >> 1;
            }
            if c & 1 != 0 {
                q += s >> 2;
            }
            p = if c & 8 != 0 { p - q } else { p + q }.clamp(-32768, 32767);
            i = (i + STEP_MOVE[(c & 7) as usize]).clamp(0, 88);
            p
        })
        .collect()
}
const TAPS: usize = 16;
const PHASES: usize = 512;
/// Windowed sinc, 16 points by 512 phases, one row more so that two rows can always be blended.
fn sinc() -> Vec<f32> {
    let pi = std::f64::consts::PI;
    (0..(PHASES + 1) * TAPS)
        .map(|i| {
            let d = (i / TAPS) as f64 / PHASES as f64 + 7.0 - (i % TAPS) as f64;
            let s = if d.abs() < 1e-9 {
                1.0
            } else {
                (pi * d).sin() / (pi * d)
            };
            (s * (0.5 + 0.5 * (pi * d / 8.0).cos())) as f32
        })
        .collect()
}
impl Guitar {
    pub fn parse(b: &[u8]) -> Result<Self, &'static str> {
        let mut r = Read { b, at: 0 };
        if r.take(4)? != b"GAG1" {
            return Err("not a measured guitar");
        }
        let (n, k) = (r.u16()? as usize, r.u16()? as usize);
        let (lo, hi, gain) = (r.f32()? as f64, r.f32()? as f64, r.f32()?);
        if k < 2 || lo <= 0.0 || hi <= lo {
            return Err("bad body curve");
        }
        let relief = (0..k)
            .map(|_| Ok(r.u16()? as i16 as f64 * 0.01 / 8.685_889_638))
            .collect::<Result<Vec<_>, &'static str>>()?;
        let mut notes = Vec::with_capacity(n);
        for _ in 0..n {
            let (string, layer, fret, _) = (r.u8()?, r.u8()?, r.u8()?, r.u8()?);
            let (f0, e, t) = (r.f32()?, r.f32()? as f64, r.f32()? as f64);
            let (moving, fixed) = (r.u16()? as usize, r.u16()? as usize);
            let (scale, len, step) = (r.f32()?, r.u16()? as usize, r.u8()?);
            r.u8()?;
            if string > 5 || !(1..=3).contains(&layer) || f0 <= 0.0 || t <= 0.0 {
                return Err("bad note");
            }
            let mut poles = Vec::with_capacity(moving + fixed);
            for _ in 0..moving + fixed {
                let hz = r.f32()? as f64;
                let (d, a, p) = (r.u16()? as f64, r.u16()? as f64, r.u16()? as f64);
                let start = match r.u8()? {
                    0 => Start::Same,
                    1 => Start::Partial,
                    2 => Start::Extra,
                    _ => return Err("bad partial"),
                };
                poles.push(Pole {
                    hz,
                    decay: 0.1 * (d * 1e-4).exp(),
                    amp: 10f64.powf((a * 0.004 - 200.0) / 20.0),
                    phase: p / 65535.0 * std::f64::consts::TAU,
                    start,
                });
            }
            let rest = adpcm(r.take(len.div_ceil(2))?, len, step)
                .into_iter()
                .map(|v| v as f32 * scale)
                .collect();
            notes.push(Note {
                string,
                layer,
                fret,
                f0,
                glide: (e, t),
                poles,
                fixed,
                rest,
            });
        }
        if r.at != b.len() {
            return Err("bytes left over");
        }
        Ok(Self {
            notes,
            gain,
            relief,
            lo: lo.ln(),
            hi: hi.ln(),
            sinc: sinc(),
        })
    }
    /// Log level of the body curve at `hz`, flat outside the measured range.
    fn body(&self, hz: f64) -> f64 {
        let n = self.relief.len() - 1;
        let x = ((hz.ln() - self.lo) / (self.hi - self.lo)).clamp(0.0, 1.0) * n as f64;
        let i = (x as usize).min(n - 1);
        self.relief[i] + (self.relief[i + 1] - self.relief[i]) * (x - i as f64)
    }
    /// The attack remainder of `n` at the fractional place `t`: the highs of the attack must survive a move.
    fn rest_at(&self, n: &Note, t: f64) -> f32 {
        let j = t as usize;
        if j >= n.rest.len() {
            return 0.0;
        }
        let u = (t - j as f64) * PHASES as f64;
        if u == 0.0 {
            return n.rest[j];
        }
        let (row, w) = (u as usize, (u - u.floor()) as f32);
        let (a, b) = (
            &self.sinc[row * TAPS..][..TAPS],
            &self.sinc[(row + 1) * TAPS..][..TAPS],
        );
        (0..TAPS)
            .filter_map(|k| {
                (j + k)
                    .checked_sub(7)
                    .and_then(|i| n.rest.get(i))
                    .map(|x| x * (a[k] + (b[k] - a[k]) * w))
            })
            .sum()
    }
    /// Nearest measured fret on the same string and layer; the lower one when two are as close.
    pub fn anchor(&self, string: usize, layer: u8, midi: f32) -> Option<usize> {
        let d = |n: &Note| (OPEN[string.min(5)] + n.fret as f32 - midi).abs();
        self.notes
            .iter()
            .enumerate()
            .filter(|(_, n)| n.string as usize == string && n.layer == layer)
            .min_by(|(_, a), (_, b)| d(a).total_cmp(&d(b)).then(a.fret.cmp(&b.fret)))
            .map(|x| x.0)
    }
}

#[derive(Default, Clone, Copy)]
#[repr(align(32))]
struct V([f32; LANES]);
#[derive(Default)]
struct Bank {
    re: V,
    im: V,
    c: V,
    s: V,
    w: V,
    amp: f32,
    decay: f32,
}

pub struct Voice {
    banks: Vec<Bank>,
    eps: f32,
    k_eps: f32,
    note: usize,
    step: f64,
    at: f64,
    len: f64,
    gain: f32,
    fade: f32,
    k_fade: f32,
    pub string: usize,
}
/// How a note is asked for. `layer` 1..=3 = soft to firm. `natural` keeps the small detuning of the real fret.
pub struct Ask {
    pub string: usize,
    pub hz: f32,
    pub layer: u8,
    pub gain: f32,
    pub natural: bool,
}

impl Voice {
    pub fn new(g: &Guitar, a: &Ask, sr: f32) -> Option<Self> {
        if !(a.hz.is_finite() && a.hz > 20.0 && a.hz < 5000.0 && a.gain.is_finite() && sr > 8000.0)
        {
            return None;
        }
        let midi = 69.0 + 12.0 * (a.hz / 440.0).log2();
        let note = g.anchor(a.string, a.layer, midi)?;
        let n = &g.notes[note];
        let table = 440.0 * 2f64.powf((OPEN[a.string] as f64 + n.fret as f64 - 69.0) / 12.0);
        let q = a.hz as f64 / if a.natural { table } else { n.f0 as f64 };
        let (r, slow) = (sr as f64, q.powf(DECAY_EXP));
        // Every pole of a partial gets the same level correction, so their cancellations hold.
        let (mut level, mut extra) = (1.0, false);
        // Extra modes were measured without the pitch glide: their last field is 0.
        let mut p: Vec<[f64; 5]> = Vec::with_capacity(n.poles.len());
        let moving = n.poles.len() - n.fixed;
        for (i, k) in n.poles.iter().enumerate() {
            let (m, slow) = if i >= moving {
                (1.0, 1.0)
            } else {
                if k.start != Start::Same {
                    extra = k.start == Start::Extra;
                }
                (q, if extra { 1.0 } else { slow })
            };
            match k.start {
                Start::Same => {}
                _ if i < moving => level = (g.body(k.hz * q) - g.body(k.hz)).exp(),
                _ => level = 1.0,
            }
            let hz = k.hz * m;
            if hz < 0.45 * r && hz < 20_000.0 {
                p.push([
                    hz * std::f64::consts::TAU / r,
                    k.decay * slow,
                    k.amp * level,
                    k.phase,
                    if extra || i >= moving {
                        0.0
                    } else {
                        hz * std::f64::consts::TAU / r
                    },
                ]);
            }
        }
        // Slowest first: banks that die early can be dropped together.
        p.sort_by(|x, y| x[1].total_cmp(&y[1]));
        let banks = p
            .chunks(LANES)
            .map(|c| {
                let mut b = Bank::default();
                b.decay = (-c.iter().map(|x| x[1]).fold(f64::MAX, f64::min) * BLOCK as f64 / r)
                    .exp() as f32;
                for (i, x) in c.iter().enumerate() {
                    let k = (-x[1] / r).exp();
                    b.re.0[i] = (x[2] * x[3].cos()) as f32;
                    b.im.0[i] = (x[2] * x[3].sin()) as f32;
                    b.c.0[i] = (k * x[0].cos()) as f32;
                    b.s.0[i] = (k * x[0].sin()) as f32;
                    b.w.0[i] = x[4] as f32;
                    b.amp += x[2] as f32;
                }
                b
            })
            .collect();
        Some(Self {
            banks,
            eps: n.glide.0 as f32,
            k_eps: (-(BLOCK as f64) / (n.glide.1 * r)).exp() as f32,
            note,
            step: q * 48_000.0 / r,
            at: 0.0,
            len: n.rest.len() as f64,
            gain: a.gain * g.gain,
            fade: 1.0,
            k_fade: 1.0,
            string: a.string,
        })
    }
    /// Damp the string: -60 dB in `secs`.
    pub fn damp(&mut self, secs: f32, sr: f32) {
        self.k_fade = (-6.907_755 * BLOCK as f32 / (secs.max(0.002) * sr)).exp();
    }
    pub fn done(&self) -> bool {
        self.fade < 1e-4 || (self.banks.is_empty() && self.at >= self.len)
    }
    pub fn poles(&self) -> usize {
        self.banks.len() * LANES
    }
    /// Adds one block of `BLOCK` samples.
    fn add(&mut self, g: &Guitar, out: &mut [f32; BLOCK]) {
        let note = &g.notes[self.note];
        let mut acc = [V::default(); BLOCK];
        // The pitch of a real string starts a few cents high and settles: turn every partial by 1 + eps.
        let e = self.eps * (0.5 + 0.5 * self.k_eps);
        for b in &mut self.banks {
            let (mut c, mut s) = (b.c, b.s);
            if e > 2e-6 {
                for i in 0..LANES {
                    let d = e * b.w.0[i];
                    let k = 1.0 - 0.5 * d * d;
                    c.0[i] = b.c.0[i] * k - b.s.0[i] * d;
                    s.0[i] = b.s.0[i] * k + b.c.0[i] * d;
                }
            }
            let (mut re, mut im) = (b.re, b.im);
            for a in acc.iter_mut() {
                for i in 0..LANES {
                    a.0[i] += re.0[i];
                }
                for i in 0..LANES {
                    let r = re.0[i] * c.0[i] - im.0[i] * s.0[i];
                    im.0[i] = re.0[i] * s.0[i] + im.0[i] * c.0[i];
                    re.0[i] = r;
                }
            }
            b.re = re;
            b.im = im;
            b.amp *= b.decay;
        }
        self.eps *= self.k_eps;
        self.banks.retain(|b| b.amp > 2e-7);
        let end = self.fade * self.k_fade;
        for (i, o) in out.iter_mut().enumerate() {
            let v = &acc[i].0;
            let x = (v[0] + v[4])
                + (v[1] + v[5])
                + ((v[2] + v[6]) + (v[3] + v[7]))
                + g.rest_at(note, self.at + i as f64 * self.step);
            *o += x * self.gain * (self.fade + (end - self.fade) * (i as f32 / BLOCK as f32));
        }
        self.at += BLOCK as f64 * self.step;
        self.fade = end;
    }
}

/// Recorded layer for a velocity in 0..=1, and the gain inside that layer.
pub fn layer_of(v: f32) -> (u8, f32) {
    if v < 0.45 {
        (1, v / 0.3)
    } else if v < 0.75 {
        (2, v / 0.6)
    } else {
        (3, v / 0.9)
    }
}

/// Linear below 0.9, then a knee, then a hard bound (same idea as the shipped engine).
fn limit(x: f32) -> f32 {
    let a = x.abs();
    let y = if a > 0.9 {
        0.9 + 0.1 * ((a - 0.9) * 10.0).tanh()
    } else {
        a
    };
    if x < 0.0 {
        -y
    } else {
        y
    }
}

/// The playable instrument: one sounding note per string, the previous one is damped in 40 ms.
pub struct Player {
    pub guitar: Guitar,
    voices: Vec<Voice>,
    sr: f32,
    pub volume: f32,
    ready: [f32; BLOCK],
    used: usize,
}
impl Player {
    pub fn new(guitar: Guitar, sr: f32) -> Self {
        Self {
            guitar,
            voices: Vec::new(),
            sr,
            volume: 0.35,
            ready: [0.0; BLOCK],
            used: BLOCK,
        }
    }
    /// Velocity picks the recorded layer, and its level moves smoothly inside the layer.
    pub fn note_on(&mut self, string: usize, hz: f32, v: f32) {
        let v = if v.is_finite() {
            v.clamp(0.0, 1.0)
        } else {
            0.0
        };
        if v <= 0.0 {
            return self.note_off(string, 0.08);
        }
        let (layer, gain) = layer_of(v);
        self.start(&Ask {
            string,
            hz,
            layer,
            gain,
            natural: false,
        });
    }
    pub fn start(&mut self, a: &Ask) {
        if let Some(n) = Voice::new(&self.guitar, a, self.sr) {
            self.note_off(a.string, 0.04);
            self.voices.push(n);
        }
    }
    pub fn note_off(&mut self, string: usize, secs: f32) {
        let sr = self.sr;
        for v in self
            .voices
            .iter_mut()
            .filter(|v| v.string == string && v.k_fade == 1.0)
        {
            v.damp(secs, sr);
        }
    }
    pub fn poles(&self) -> usize {
        self.voices.iter().map(Voice::poles).sum()
    }
    pub fn render(&mut self, out: &mut [f32]) {
        for o in out {
            if self.used == BLOCK {
                self.ready = [0.0; BLOCK];
                for v in &mut self.voices {
                    v.add(&self.guitar, &mut self.ready);
                }
                self.voices.retain(|v| !v.done());
                self.used = 0;
            }
            *o = limit(self.ready[self.used] * self.volume);
            self.used += 1;
        }
    }
}

// --- C ABI, same shape as rust-engine's exports ---
/// # Safety
/// `data` points to `len` readable bytes. Returns null when they are not a measured guitar.
#[no_mangle]
pub unsafe extern "C" fn measured_init(data: *const u8, len: usize, sr: f32) -> *mut Player {
    if data.is_null() {
        return core::ptr::null_mut();
    }
    match Guitar::parse(core::slice::from_raw_parts(data, len)) {
        Ok(g) => Box::into_raw(Box::new(Player::new(g, sr))),
        Err(_) => core::ptr::null_mut(),
    }
}
/// # Safety
/// `p` comes from `measured_init`.
#[no_mangle]
pub unsafe extern "C" fn measured_note_on(p: *mut Player, string: u32, hz: f32, v: f32) {
    if let Some(p) = p.as_mut() {
        if string < 6 {
            p.note_on(string as usize, hz, v)
        }
    }
}
/// # Safety
/// `p` comes from `measured_init`.
#[no_mangle]
pub unsafe extern "C" fn measured_note_off(p: *mut Player, string: u32, secs: f32) {
    if let Some(p) = p.as_mut() {
        p.note_off(string as usize, secs)
    }
}
/// # Safety
/// `p` comes from `measured_init`, `buf` holds at least `n` frames.
#[no_mangle]
pub unsafe extern "C" fn measured_render(p: *mut Player, buf: *mut f32, n: usize) {
    if buf.is_null() {
        return;
    }
    if let Some(p) = p.as_mut() {
        p.render(core::slice::from_raw_parts_mut(buf, n))
    }
}
/// `n` zeroed bytes, aligned for `f32`: for the data file or for a sample buffer. Never freed.
#[no_mangle]
pub extern "C" fn measured_alloc(n: usize) -> *mut u8 {
    Box::leak(vec![0f32; n.div_ceil(4)].into_boxed_slice())
        .as_mut_ptr()
        .cast()
}
