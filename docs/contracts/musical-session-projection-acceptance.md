# Musical session projection: round-trip acceptance case

This is a proposed acceptance fixture for the [session glossary](../../GLOSSARY.md), not a claim that the chatbot implements the contract. Run it without an LLM using preselected voicings. It tests session state, not voicing search, hand comfort or tone.

## Fixtures

Shared context: Dm7 → G7 → Cmaj7, with sounding key C major. Preserve the chord sequence and sounding key. Permit different registers, inversions and fingerings unless explicitly constrained.

Frets are relative to the capo; `x` means mute. Pitch arrays follow written string order, not ascending pitch.

| Setup | Open-string MIDI, written order | Capo | Dm7: shape / MIDI | G7: shape / MIDI | Cmaj7: shape / MIDI |
| --- | --- | --- | --- | --- | --- |
| Standard guitar, low E to high E | 40, 45, 50, 55, 59, 64 | 2 | `x35343` / 50, 57, 60, 65, 69 | `131211` / 43, 50, 53, 59, 62, 67 | `x13231` / 48, 55, 59, 64, 67 |
| High-G ukulele, g–C–E–A | 67, 60, 64, 69 | 0 | `2213` / 69, 62, 65, 72 | `0212` / 67, 62, 65, 71 | `0002` / 67, 60, 64, 71 |

The guitar's shape key is B-flat major; it sounds in C major at capo 2. The ukulele is reentrant: its first written string is not its lowest pitched string. The independent pitch oracle is open-string MIDI + capo + relative fret for every sounded string. The resulting pitch-class sets, with C = 0, must be {0, 2, 5, 9}, {2, 5, 7, 11}, and {0, 4, 7, 11} on both setups.

## Steps and assertions

1. Start on the guitar projection. Record its ID, exact tuning, capo 2, and original three shapes.
2. Create and activate the ukulele projection. The projections have different IDs and retain distinct setups. Verify the actual sounding pitches against the oracle; only the shared constraints must match, not the registers or fingerings.
3. Activate the original guitar projection. Assert the exact original ID, tuning, capo and shapes, not just a matching progression. Replay the accepted commands and assert the same final state without calling a model.
4. **Unsatisfiable constraint control:** request that the existing high-G ukulele setup preserve the guitar's exact D3 (MIDI 50) in the first chord. Its lowest open string is C4 (MIDI 60). Report the conflict rather than silently using D4 or changing tuning. No projection edit may be committed by the failed request. Dropping the octave constraint restores the successful case.

A test that passes even when switching back resets the guitar's capo or overwrites its fingerings does not prove the round-trip contract.
