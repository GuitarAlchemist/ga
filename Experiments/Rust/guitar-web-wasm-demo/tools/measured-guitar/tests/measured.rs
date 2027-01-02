//! The measured guitar, on small invented data files: no recording is needed to run these.
use measured_guitar::{adpcm, layer_of, Ask, Guitar, Player, Voice};
use std::f64::consts::TAU;
const SR: f32 = 48e3;

struct N {
    string: u8,
    layer: u8,
    fret: u8,
    f0: f32,
    glide: (f32, f32),
    moving: Vec<(f32, f64, f64, f64, u8)>,
    fixed: Vec<(f32, f64, f64, f64, u8)>,
    rest: usize,
    scale: f32,
}
fn note(string: u8, fret: u8, hz: f32) -> N {
    N {
        string,
        layer: 2,
        fret,
        f0: hz,
        glide: (0.0, 0.2),
        moving: vec![(hz, 2.0, 0.5, 0.7, 1)],
        fixed: vec![],
        rest: 0,
        scale: 1e-5,
    }
}
fn file(notes: &[N], relief: &[i16]) -> Vec<u8> {
    let mut b = b"GAG1".to_vec();
    b.extend((notes.len() as u16).to_le_bytes());
    b.extend((relief.len() as u16).to_le_bytes());
    for v in [75f32, 9000.0, 1.0] {
        b.extend(v.to_le_bytes());
    }
    for r in relief {
        b.extend(r.to_le_bytes());
    }
    for n in notes {
        b.extend([n.string, n.layer, n.fret, 0]);
        for v in [n.f0, n.glide.0, n.glide.1] {
            b.extend(v.to_le_bytes());
        }
        b.extend((n.moving.len() as u16).to_le_bytes());
        b.extend((n.fixed.len() as u16).to_le_bytes());
        b.extend(n.scale.to_le_bytes());
        b.extend((n.rest as u16).to_le_bytes());
        b.extend([40, 0]);
        for p in n.moving.iter().chain(&n.fixed) {
            b.extend(p.0.to_le_bytes());
            for v in [
                ((p.1 / 0.1).ln() / 1e-4),
                (20.0 * p.2.log10() + 200.0) / 0.004,
                p.3 / TAU * 65535.0,
            ] {
                b.extend((v.round() as u16).to_le_bytes());
            }
            b.push(p.4);
        }
        b.extend((0..n.rest.div_ceil(2)).map(|i| (i * 37 % 256) as u8));
    }
    b
}
fn hz(midi: f32) -> f32 {
    440.0 * 2f32.powf((midi - 69.0) / 12.0)
}
fn play(b: &[u8], a: &Ask, n: usize) -> Vec<f32> {
    let mut p = Player::new(Guitar::parse(b).unwrap(), SR);
    p.start(a);
    let mut x = vec![0.0; n];
    p.render(&mut x);
    x.iter().map(|v| v / p.volume).collect()
}
fn ask(string: usize, hz: f32) -> Ask {
    Ask {
        string,
        hz,
        layer: 2,
        gain: 1.0,
        natural: true,
    }
}
/// Distance in dB between a render and the formula `f(t)`.
fn gap(x: &[f32], f: impl Fn(f64) -> f64) -> f64 {
    let (mut e, mut r) = (0.0, 0.0);
    for (i, v) in x.iter().enumerate() {
        let y = f(i as f64 / SR as f64);
        e += (*v as f64 - y).powi(2);
        r += y * y;
    }
    10.0 * (e / r).log10()
}

#[test]
fn a_measured_note_is_its_damped_vibrations() {
    let b = file(&[note(1, 0, 110.0)], &[0, 0]);
    let g = gap(&play(&b, &ask(1, 110.0), 48_000), |t| {
        0.5 * (-2.0 * t).exp() * (TAU * 110.0 * t + 0.7).cos()
    });
    assert!(g < -60.0, "{g:.1} dB");
}
#[test]
fn the_pitch_settles_like_the_measured_glide() {
    let mut n = note(1, 0, 110.0);
    n.moving[0].0 = 2200.0;
    n.glide = (0.004, 0.2);
    let g = gap(&play(&file(&[n], &[0, 0]), &ask(1, 110.0), 48_000), |t| {
        0.5 * (-2.0 * t).exp()
            * (TAU * 2200.0 * (t + 0.004 * 0.2 * (1.0 - (-t / 0.2).exp())) + 0.7).cos()
    });
    assert!(g < -40.0, "{g:.1} dB");
}
#[test]
fn a_missing_fret_moves_the_string_not_the_body() {
    let mut n = note(1, 0, 110.0);
    n.fixed = vec![(98.0, 9.0, 0.3, 0.0, 2)];
    let q = 2f64.powf(2.0 / 12.0);
    let g = gap(
        &play(&file(&[n], &[0, 0]), &ask(1, hz(47.0)), 48_000),
        |t| {
            0.5 * (-2.0 * q.powf(0.6) * t).exp() * (TAU * 110.0 * q * t + 0.7).cos()
                + 0.3 * (-9.0 * t).exp() * (TAU * 98.0 * t).cos()
        },
    );
    assert!(g < -50.0, "{g:.1} dB");
}
#[test]
fn a_moved_partial_takes_the_body_level_of_its_new_place() {
    // The body curve rises by 12 dB from 75 to 9000 Hz, on a log scale.
    let b = file(&[note(1, 0, 110.0)], &[0, 1200]);
    let q = 2f64.powf(2.0 / 12.0);
    let k = 10f64.powf(12.0 * q.ln() / (9000f64 / 75.0).ln() / 20.0);
    assert!(k > 1.03);
    let g = gap(&play(&b, &ask(1, hz(47.0)), 48_000), |t| {
        k * 0.5 * (-2.0 * q.powf(0.6) * t).exp() * (TAU * 110.0 * q * t + 0.7).cos()
    });
    assert!(g < -50.0, "{g:.1} dB");
}
#[test]
fn the_nearest_fret_plays_and_the_lower_one_wins_a_tie() {
    let g = Guitar::parse(&file(
        &[note(1, 0, 110.0), note(1, 4, 138.6), note(2, 0, 146.8)],
        &[0, 0],
    ))
    .unwrap();
    let fret = |m: f32| g.anchor(1, 2, m).map(|i| g.notes[i].fret);
    assert_eq!(
        [fret(45.0), fret(46.0), fret(47.0), fret(48.0), fret(60.0)],
        [Some(0), Some(0), Some(0), Some(4), Some(4)]
    );
    assert_eq!(g.anchor(3, 2, 55.0), None);
    assert_eq!(g.anchor(1, 1, 45.0), None);
}
#[test]
fn a_tuned_note_is_in_tune_even_if_the_real_fret_was_not() {
    let b = file(&[note(1, 0, 108.5)], &[0, 0]);
    let mut a = ask(1, 110.0);
    a.natural = false;
    let g = gap(&play(&b, &a, 24_000), |t| {
        0.5 * (-2.0 * (110.0f64 / 108.5).powf(0.6) * t).exp() * (TAU * 110.0 * t + 0.7).cos()
    });
    assert!(g < -50.0, "{g:.1} dB");
}
#[test]
fn the_attack_remainder_is_read_back_and_ends() {
    let mut n = note(1, 0, 110.0);
    n.moving[0].2 = 1e-9;
    n.rest = 2400;
    let want: Vec<f32> = adpcm(
        &(0..1200).map(|i| (i * 37 % 256) as u8).collect::<Vec<_>>(),
        2400,
        40,
    )
    .iter()
    .map(|v| *v as f32 * 1e-5)
    .collect();
    let x = play(&file(&[n], &[0, 0]), &ask(1, 110.0), 4800);
    assert!(want.iter().any(|v| v.abs() > 1e-3));
    assert!(x
        .iter()
        .zip(want.iter().chain(std::iter::repeat(&0.0)))
        .all(|(a, b)| (a - b).abs() < 1e-6));
}
#[test]
fn adpcm_follows_the_standard() {
    // By hand from the IMA tables, first step 7: codes 7, 7, 15, 0: +11, +30, -63, +9.
    assert_eq!(adpcm(&[0x77, 0x0F], 4, 0), [11, 41, -22, -13]);
}
#[test]
fn one_note_per_string_the_other_strings_ring_on() {
    let b = file(&[note(1, 0, 110.0), note(2, 0, 146.83)], &[0, 0]);
    let mut p = Player::new(Guitar::parse(&b).unwrap(), SR);
    p.note_on(1, 110.0, 0.6);
    p.note_on(2, 146.83, 0.6);
    let mut x = vec![0.0; 4800];
    p.render(&mut x);
    assert_eq!(p.poles(), 16);
    p.note_on(1, 110.0, 0.6);
    p.render(&mut x);
    assert_eq!(
        p.poles(),
        16,
        "the old note of the string must be gone after 100 ms"
    );
    p.note_on(1, 110.0, 0.0);
    p.note_off(2, 0.05);
    for _ in 0..3 {
        p.render(&mut x);
    }
    assert_eq!(p.poles(), 0);
    assert!(x[4000..].iter().all(|v| *v == 0.0));
}
#[test]
fn louder_asks_are_louder_and_change_layer() {
    assert_eq!(
        [0.1, 0.44, 0.45, 0.74, 0.75, 1.0].map(|v| layer_of(v).0),
        [1, 1, 2, 2, 3, 3]
    );
    assert!(layer_of(0.5).1 < layer_of(0.7).1 && (layer_of(0.6).1 - 1.0).abs() < 1e-6);
}
#[test]
fn bad_files_are_refused_never_played() {
    let mut n = note(1, 0, 110.0);
    n.rest = 9;
    let b = file(&[n], &[0, 0]);
    assert!(Guitar::parse(&b).is_ok());
    for k in 0..b.len() {
        assert!(Guitar::parse(&b[..k]).is_err(), "cut at {k}");
    }
    assert!(Guitar::parse(&[&b[..], &[0]].concat()).is_err());
    let edit = |at: usize, v: &[u8]| {
        let mut c = b.clone();
        c[at..at + v.len()].copy_from_slice(v);
        Guitar::parse(&c).is_err()
    };
    assert!(edit(0, b"X"), "magic");
    assert!(edit(16, &f32::NAN.to_le_bytes()), "gain");
    assert!(edit(24, &[6]), "string");
    assert!(edit(25, &[0]), "layer");
    assert!(edit(28, &0f32.to_le_bytes()), "pitch");
}
#[test]
fn hostile_asks_stay_silent_and_the_output_stays_bounded() {
    let b = file(&[note(1, 0, 110.0)], &[0, 0]);
    let g = Guitar::parse(&b).unwrap();
    for f in [f32::NAN, f32::INFINITY, -1.0, 0.0, 1e9] {
        assert!(Voice::new(&g, &ask(1, f), SR).is_none());
    }
    let mut p = Player::new(g, SR);
    p.volume = 100.0;
    p.note_on(1, 110.0, f32::NAN);
    p.note_on(1, 110.0, 9.0);
    p.note_on(1, 110.0, 1.0);
    p.note_on(1, 110.0, 0.6);
    let mut x = vec![0.0; 48_000];
    p.render(&mut x);
    assert!(x.iter().any(|v| *v != 0.0) && x.iter().all(|v| v.is_finite() && v.abs() <= 1.0));
}
#[test]
fn block_size_changes_nothing() {
    let mut n = note(1, 0, 110.0);
    n.rest = 900;
    n.glide = (0.003, 0.2);
    let b = file(&[n], &[0, 300]);
    let run = |size: usize| {
        let mut p = Player::new(Guitar::parse(&b).unwrap(), SR);
        p.note_on(1, 123.0, 0.6);
        let mut x = vec![0.0; 9600];
        for c in x.chunks_mut(size) {
            p.render(c);
        }
        x
    };
    assert_eq!(run(9600), run(128));
    assert_eq!(run(128), run(100));
}

/// The two files shipped here: all 326 notes parse, start, stay in tune and stay bounded.
#[test]
fn the_two_shipped_guitars_play_every_measured_note() {
    for (name, count) in [("steel", 143), ("nylon", 183)] {
        let b = std::fs::read(format!("{}/data/{name}.gag", env!("CARGO_MANIFEST_DIR"))).unwrap();
        let n = Guitar::parse(&b).unwrap().notes.len();
        assert_eq!(n, count, "{name}");
        let mut p = Player::new(Guitar::parse(&b).unwrap(), SR);
        for i in 0..n {
            let (s, l, f) = {
                let n = &p.guitar.notes[i];
                (n.string as usize, n.layer, n.fret)
            };
            let midi = [40.0, 45.0, 50.0, 55.0, 59.0, 64.0][s] + f as f32;
            assert!(
                (1200.0 * (p.guitar.notes[i].f0 / hz(midi)).log2()).abs() < 40.0,
                "{name} string {s} fret {f}: more than 40 cents off"
            );
            p.note_on(s, hz(midi), [0.3, 0.6, 0.9][l as usize - 1]);
            let mut x = vec![0.0; 4800];
            p.render(&mut x);
            let peak = x.iter().fold(0f32, |m, v| m.max(v.abs()));
            assert!(
                peak > 0.003 && peak < 0.95,
                "{name} string {s} fret {f} layer {l}: peak {peak}"
            );
        }
    }
}
/// Every string answers over the whole neck, between the measured frets too.
#[test]
fn no_fret_is_silent_on_any_string_or_layer() {
    for name in ["steel", "nylon"] {
        let g = Guitar::parse(
            &std::fs::read(format!("{}/data/{name}.gag", env!("CARGO_MANIFEST_DIR"))).unwrap(),
        )
        .unwrap();
        for (s, open) in [40.0, 45.0, 50.0, 55.0, 59.0, 64.0].into_iter().enumerate() {
            for layer in 1..=3 {
                for f in 0..=20 {
                    assert!(
                        Voice::new(
                            &g,
                            &Ask {
                                string: s,
                                hz: hz(open + f as f32),
                                layer,
                                gain: 1.0,
                                natural: false
                            },
                            SR
                        )
                        .is_some(),
                        "{name} string {s} layer {layer} fret {f}"
                    );
                }
            }
        }
    }
}
