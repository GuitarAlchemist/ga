namespace GA.Business.ML.Tests.Unit;

using GA.Business.ML.Rag.Models;
using GA.Business.ML.Search;

/// <summary>
///     Filters <see cref="OptickSearchStrategy.ApplyFilters"/> reads from each row's MIDI notes and
///     diagram, which the OPTK index carries (ADR-0002), so no reindex is needed. On 2026-11-28,
///     "drop-2 voicings for Cmaj7" returned rows the index names <c>Cmaj7(shell)</c> that hold a D
///     (a Cmaj9), and neither a drop-2 nor a shell came back for "drop-2" or "G7 shell".
///     Diagrams are stored high string first, as the index writes them.
/// </summary>
[TestFixture]
public class OptickShapeFilterTests
{
    private static VoicingSearchResult Row(string chordName, string diagram, params int[] midi) =>
        new(new ChordVoicingRagDocument
        {
            SearchableText = diagram,
            ChordName = chordName,
            VoicingType = "guitar",
            Diagram = diagram,
            MidiNotes = midi,
            PitchClasses = [],
            PitchClassSet = "{}",
            SemanticTags = [],
            PossibleKeys = [],
            PrimeFormId = "",
            PitchClassSetId = "",
            TranslationOffset = 0,
            AnalysisEngine = "test",
            AnalysisVersion = "test",
            Jobs = [],
            TuningId = "Standard",
            YamlAnalysis = "",
            IntervalClassVector = "",
            DifficultyScore = 1.0,
        }, 0.5, "test");

    private static string[] Filter(VoicingSearchFilters filters, params VoicingSearchResult[] rows) =>
        [.. OptickSearchStrategy.ApplyFilters(rows, filters).Select(r => r.Document.Diagram)];

    // Low-to-high chart order in comments; the Diagram strings below are the index's high-to-low.
    private static readonly VoicingSearchResult Cmaj9NamedCmaj7 =
        Row("Cmaj7(shell)", "8-12-9-12-x-8", 72, 71, 64, 62, 48);          // 8-x-12-9-12-8: C D E B C
    private static readonly VoicingSearchResult Cmaj7Drop2 =
        Row("Cmaj7", "x-5-4-5-3-x", 64, 59, 55, 48);                         // x-3-5-4-5-x: C G B E
    private static readonly VoicingSearchResult Cmaj7Open =
        Row("Cmaj7", "0-0-0-2-3-x", 64, 59, 55, 52, 48);                     // x-3-2-0-0-0: C E G B E
    private static readonly VoicingSearchResult Cmaj7Shell =
        Row("Cmaj7(shell)", "x-x-4-2-3-x", 59, 52, 48);                      // x-3-2-4-x-x: C E B

    [Test]
    public void ChordName_RejectsARowHoldingANoteOutsideTheChord()
    {
        var kept = Filter(new VoicingSearchFilters(ChordName: "Cmaj7"), Cmaj9NamedCmaj7, Cmaj7Drop2, Cmaj7Open, Cmaj7Shell);

        Assert.That(kept, Is.EqualTo(new[] { "x-5-4-5-3-x", "0-0-0-2-3-x", "x-x-4-2-3-x" }));
    }

    [TestCase("drop-2")]
    [TestCase("drop2")]
    public void Drop2_KeepsFourNotesOnAdjacentStringsWhoseBassRaisedAnOctaveCloses(string tag)
    {
        var kept = Filter(new VoicingSearchFilters(ChordName: "Cmaj7", Tags: [tag]), Cmaj7Drop2, Cmaj7Open, Cmaj7Shell);

        Assert.That(kept, Is.EqualTo(new[] { "x-5-4-5-3-x" }));
    }

    [Test]
    public void Shell_KeepsRootThirdAndSeventhOnly()
    {
        var g7Shell = Row("G7(shell)", "x-x-4-3-x-3", 59, 53, 43);            // 3-x-3-4-x-x: G F B
        var g7Full = Row("G7", "3-3-4-3-x-3", 67, 62, 59, 53, 43);            // 3-x-3-4-3-3: G F B D G
        var g7Doubled = Row("G7(shell)", "3-6-4-3-x-3", 67, 65, 59, 53, 43);  // 3-x-3-4-6-3: G F B F G, shell notes doubled

        var kept = Filter(new VoicingSearchFilters(ChordName: "G7", Tags: ["shell"]), g7Shell, g7Full, g7Doubled);

        Assert.That(kept, Is.EqualTo(new[] { "x-x-4-3-x-3" }));
    }

    [Test]
    public void UnknownTag_DoesNotFilter_AndIsStillReportedAsDropped()
    {
        var filters = new VoicingSearchFilters(ChordName: "Cmaj7", Tags: ["jazz"]);

        Assert.Multiple(() =>
        {
            Assert.That(Filter(filters, Cmaj7Drop2, Cmaj7Open), Has.Length.EqualTo(2));
            Assert.That(OptickSearchStrategy.ComputeUnsupportedFilters(filters), Does.Contain(nameof(VoicingSearchFilters.Tags)));
            Assert.That(OptickSearchStrategy.ComputeUnsupportedFilters(filters with { Tags = ["drop-2", "shell"] }),
                Does.Not.Contain(nameof(VoicingSearchFilters.Tags)));
        });
    }

    [Test]
    public void RowWithoutMidiNotes_PassesTheChordToneCheck()
    {
        var unknown = Row("Cmaj7", "x-5-4-5-3-x");

        Assert.That(Filter(new VoicingSearchFilters(ChordName: "Cmaj7"), unknown), Has.Length.EqualTo(1));
    }
}
