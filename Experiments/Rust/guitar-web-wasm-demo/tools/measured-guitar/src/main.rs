//! Renders a phrase on a measured guitar to a 32-bit float WAV.
//! cargo run --release -- data/steel.gag phrases/steel.tsv 10 steel.wav
use measured_guitar::{Guitar, Player};
const SR: u32 = 48_000;

fn main() {
    let a: Vec<String> = std::env::args().skip(1).collect();
    let [data, phrase, secs, out] = &a[..] else {
        eprintln!("usage: measured-guitar <guitar.gag> <phrase.tsv> <seconds> <out.wav>");
        std::process::exit(2);
    };
    let guitar = Guitar::parse(&std::fs::read(data).expect("data file")).expect("measured guitar");
    let mut player = Player::new(guitar, SR as f32);
    // "time string midi velocity" per line.
    let text = std::fs::read_to_string(phrase).expect("phrase");
    let mut notes: Vec<[f32; 4]> = text
        .lines()
        .filter(|l| !l.starts_with('#') && !l.trim().is_empty())
        .map(|l| {
            let v: Vec<f32> = l
                .split_whitespace()
                .map(|v| v.parse().expect("number"))
                .collect();
            v.try_into().expect("four numbers per line")
        })
        .collect();
    notes.sort_by(|a, b| a[0].total_cmp(&b[0]));
    let mut x =
        vec![0f32; (secs.parse::<f32>().expect("seconds") * SR as f32) as usize / 128 * 128];
    let mut k = 0;
    for (b, block) in x.chunks_mut(128).enumerate() {
        while k < notes.len() && notes[k][0] * SR as f32 <= (b * 128) as f32 {
            let [_, string, midi, velocity] = notes[k];
            player.note_on(
                string as usize,
                440.0 * 2f32.powf((midi - 69.0) / 12.0),
                velocity,
            );
            k += 1;
        }
        player.render(block);
    }
    let bytes = x.len() as u32 * 4;
    let mut w = b"RIFF".to_vec();
    w.extend((36 + bytes).to_le_bytes());
    w.extend(b"WAVEfmt ");
    for v in [16u32, 3 | 1 << 16, SR, SR * 4, 4 | 32 << 16] {
        w.extend(v.to_le_bytes());
    }
    w.extend(b"data");
    w.extend(bytes.to_le_bytes());
    w.extend(x.iter().flat_map(|v| v.to_le_bytes()));
    std::fs::write(out, w).expect("write");
}
