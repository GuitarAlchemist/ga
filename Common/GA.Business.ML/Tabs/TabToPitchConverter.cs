namespace GA.Business.ML.Tabs;

using Models;

/// <summary>
///     Converts tab positions (String, Fret) into absolute pitches (MIDI numbers).
///     Defaulting to Standard Tuning (E A D G B e).
/// </summary>
public class TabToPitchConverter
{
    // Standard Tuning MIDI offsets (Low E to High e)
    // String 0 (Low E) = 40 (E2)
    // String 1 (A)     = 45 (A2)
    // String 2 (D)     = 50 (D3)
    // String 3 (G)     = 55 (G3)
    // String 4 (B)     = 59 (B3)
    // String 5 (High e)= 64 (E4)
    private static readonly int[] StandardTuningOffsets = [40, 45, 50, 55, 59, 64];

    /// <summary>
    ///     Every sounding of the slice, ascending, keeping unisons (two strings sounding the same pitch).
    ///     <see cref="GetMidiNotes" /> deduplicates and is for pitch-content use; physical validation needs this.
    /// </summary>
    public static List<int> GetSoundingMidiNotes(TabSlice slice) => Sound(slice, distinct: false);

    public static List<int> GetMidiNotes(TabSlice slice) => Sound(slice, distinct: true);

    private static List<int> Sound(TabSlice slice, bool distinct)
    {
        var midiNotes = new List<int>();
        if (slice.IsEmpty || slice.IsBarLine)
        {
            return midiNotes;
        }

        foreach (var note in slice.Notes)
        {
            if (note.StringIndex >= 0 && note.StringIndex < StandardTuningOffsets.Length)
            {
                var baseMidi = StandardTuningOffsets[note.StringIndex];
                var finalMidi = baseMidi + note.Fret;
                midiNotes.Add(finalMidi);
            }
        }

        return [.. (distinct ? midiNotes.Distinct() : midiNotes).OrderBy(x => x)];
    }

    public List<int> GetPitchClasses(TabSlice slice) =>
        [.. GetMidiNotes(slice).Select(m => m % 12).Distinct().OrderBy(pc => pc)];
}
