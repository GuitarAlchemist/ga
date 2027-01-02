namespace GA.Business.Core.Tests.Fretboard.Voicings;

using Domain.Core.Instruments.Fretboard.Voicings.Core;
using Domain.Core.Instruments.Positions;
using Domain.Core.Instruments.Primitives;
using Domain.Core.Primitives.Notes;
using Domain.Services.Fretboard.Voicings.Analysis;
using Domain.Services.Fretboard.Voicings.Filtering;

[TestFixture]
public class VoicingCharacterizationTests
{
    [Test]
    public void Drop2Voicing_IsClassified()
    {
        // x3545x, Cmaj7: C3 G3 B3 E4, the close position G3 B3 C4 E4 with C4, its second voice from the top, an octave lower
        var midiValues = new[] { 48, 55, 59, 64 };
        var voicing = BuildVoicingFromMidiValues(midiValues);
        var analysis = VoicingAnalyzer.Analyze(voicing);
        Assert.That(analysis.VoicingCharacteristics.DropVoicing, Is.EqualTo("Drop-2"));
        Assert.That(analysis.SemanticTags, Contains.Item("drop-2"));
    }

    // Cmaj7 under B5: the close position C5 E5 G5 B5, with some of its voices, numbered from the top, an octave lower
    [TestCase(new[] { 72, 76, 79, 83 }, null)]
    [TestCase(new[] { 67, 72, 76, 83 }, "Drop-2")]
    [TestCase(new[] { 64, 72, 79, 83 }, "Drop-3")]
    [TestCase(new[] { 60, 76, 79, 83 }, "Drop-4")]
    [TestCase(new[] { 64, 67, 72, 83 }, "Drop-2+3")]
    [TestCase(new[] { 60, 67, 76, 83 }, "Drop-2+4")]
    [TestCase(new[] { 48, 76, 79, 83 }, null)]         // C3, two octaves below its place
    [TestCase(new[] { 40, 48, 50, 53, 57, 60 }, null)] // E2 C3 D3 F3 A3 C4: C is doubled
    public void DropVoicing_NamesTheVoicesLoweredAnOctave(int[] midiValues, string? expected)
    {
        var analysis = VoicingAnalyzer.Analyze(BuildVoicingFromMidiValues(midiValues));
        Assert.That(analysis.VoicingCharacteristics.DropVoicing, Is.EqualTo(expected));
    }

    [TestCase(VoicingTypeFilter.Drop2, new[] { 67, 72, 76, 83 })]
    [TestCase(VoicingTypeFilter.Drop3, new[] { 64, 72, 79, 83 })]
    [TestCase(VoicingTypeFilter.Drop2And4, new[] { 60, 67, 76, 83 })]
    public void DropFilter_KeepsItsDropVoicingOnly(VoicingTypeFilter filter, int[] kept)
    {
        // The Cmaj7 voicings above: close, drop 2, drop 3, drop 4, drop 2 and 3, drop 2 and 4
        int[][] cmaj7 = [[72, 76, 79, 83], [67, 72, 76, 83], [64, 72, 79, 83], [60, 76, 79, 83], [64, 67, 72, 83], [60, 67, 76, 83]];
        Assert.That(cmaj7.Where(midiValues => Keeps(midiValues, filter)).ToArray(), Is.EqualTo(new[] { kept }));
    }

    [TestCase(new[] { 43, 53, 59 }, true)]      // 3x34xx, G7: root, seventh, third
    [TestCase(new[] { 43, 54, 59 }, true)]      // 3x44xx, Gmaj7
    [TestCase(new[] { 48, 51, 58 }, true)]      // x313xx, Cm7: root, third, seventh
    [TestCase(new[] { 48, 52, 59 }, true)]      // x324xx, Cmaj7
    [TestCase(new[] { 62, 65, 68 }, false)]     // D F A♭: no seventh
    [TestCase(new[] { 52, 58, 60 }, false)]     // E B♭ C: C7's third and seventh under its root
    [TestCase(new[] { 48, 52, 55, 59 }, false)] // x3200x, Cmaj7 with its fifth
    [TestCase(new[] { 50, 57, 62, 66 }, false)] // xx0232, D
    public void ShellVoicing_IsTheRootWithAThirdAndASeventh(int[] midiValues, bool isShell)
    {
        var analysis = VoicingAnalyzer.Analyze(BuildVoicingFromMidiValues(midiValues));
        Assert.Multiple(() =>
        {
            Assert.That(analysis.SemanticTags.Contains("shell-voicing"), Is.EqualTo(isShell), "the shell-voicing tag");
            Assert.That(Keeps(midiValues, VoicingTypeFilter.ShellVoicings), Is.EqualTo(isShell), "the ShellVoicings filter");
        });
    }

    // The notes go through the real analyzer: the score it computes and the rule that reads it must agree.
    [TestCase(new[] { 60, 64, 67, 71 }, false, TestName = "Tense_Cmaj7_RootPosition_No")]
    [TestCase(new[] { 59, 60, 64, 67 }, false, TestName = "Tense_Cmaj7_SeventhInBass_No")]
    [TestCase(new[] { 67, 71, 72, 76 }, false, TestName = "Tense_Cmaj7_FifthInBass_No")]
    [TestCase(new[] { 62, 65, 69, 72 }, false, TestName = "Tense_Dm7_No")]
    [TestCase(new[] { 67, 71, 74, 77 }, true, TestName = "Tense_G7_Yes")]
    [TestCase(new[] { 43, 47, 50, 55, 59, 65 }, true, TestName = "Tense_G7_OpenWithDoublings_Yes")]
    [TestCase(new[] { 71, 74, 77, 81 }, true, TestName = "Tense_Bm7b5_Yes")]
    [TestCase(new[] { 60, 63, 66, 69 }, true, TestName = "Tense_Cdim7_Yes")]
    [TestCase(new[] { 60, 61, 62 }, true, TestName = "Tense_SemitoneCluster_Yes")]
    [TestCase(new[] { 60, 61, 71 }, true, TestName = "Tense_ClusterSpreadToAMajorSeventh_Yes")]
    [TestCase(new[] { 60, 61, 71, 72 }, true, TestName = "Tense_ClusterSpreadToAMajorSeventh_WithDoubling_Yes")]
    [TestCase(new[] { 60, 64, 67, 71, 72 }, false, TestName = "Tense_Cmaj7_WithDoubledRoot_No")]
    public void Tense_NeedsATritoneOrACluster(int[] midiValues, bool isTense)
    {
        var tags = VoicingAnalyzer.Analyze(BuildVoicingFromMidiValues(midiValues)).SemanticTags;
        Assert.That(tags.Contains("tense"), Is.EqualTo(isTense), string.Join(", ", tags));
    }

    [Test]
    public void Cmaj7_KeepsTheSameMoodInEveryInversion()
    {
        string[] moods = ["tense", "stable"];
        int[][] inversions = [[60, 64, 67, 71], [64, 67, 71, 72], [67, 71, 72, 76], [59, 60, 64, 67]];
        foreach (var notes in inversions)
        {
            var tags = VoicingAnalyzer.Analyze(BuildVoicingFromMidiValues(notes)).SemanticTags;
            Assert.That(tags.Intersect(moods), Is.EqualTo(new[] { "stable" }), string.Join(" ", notes));
        }
    }

    // Every pitch-class set, against counts read from its bit mask: a doubling, an octave move or an inversion keeps them.
    [Test]
    public void CountClashes_DependsOnThePitchClassesOnly()
    {
        var failures = new List<string>();
        for (var mask = 1; mask < 4096; mask++)
        {
            var expected = (Tritones: SharedPitchClasses(mask, 6) / 2, Semitones: SharedPitchClasses(mask, 1));
            var close = Enumerable.Range(0, 12).Where(pc => (mask >> pc & 1) == 1).Select(pc => 48 + pc).ToArray();
            var doublings = close.SelectMany(note => new int[][] { [.. close, note + 12], [.. close, note + 24] });
            var inversions = Enumerable.Range(0, close.Length).Select(k => close.Select((note, i) => i < k ? note + 12 : note).ToArray());
            var spread = close.Select((note, i) => i % 2 == 0 ? note : note + 24).ToArray();
            failures.AddRange(doublings.Concat(inversions).Append(spread)
                .Where(notes => VoicingHarmonicAnalyzer.CountClashes(notes) != expected)
                .Select(notes => $"{string.Join(" ", notes)}: {VoicingHarmonicAnalyzer.CountClashes(notes)}, expected {expected}"));
        }

        Assert.That(failures, Is.Empty, $"{failures.Count} voicings disagree with their pitch-class set");

        // Pitch classes of the set that are also in the set moved up by this interval
        static int SharedPitchClasses(int mask, int interval) =>
            int.PopCount(mask & (mask << interval | mask >> (12 - interval)) & 0xFFF);
    }

    [Test]
    public void TagEnricher_AcceptsAContextThatStillCarriesTheDissonanceScore()
    {
        var context = new ChordClassificationContext { Quality = "major", DissonanceScore = 3, Consonance = 0.5 };
        Assert.That(ChordClassificationEngine.Classify(context), Has.No.Member("tense"), "the mood rule reads the counts, not the score");
    }

    [Test]
    public void SlashChord_DetectsInversion_WhenAvailable()
    {
        var midiValues = new[] { 59, 64, 67, 71, 74 };
        var voicing = BuildVoicingFromMidiValues(midiValues);
        var analysis = VoicingAnalyzer.Analyze(voicing);
        var slashInfo = analysis.ChordId.SlashSuffix;
        if (slashInfo != null)
        {
            Assert.That(slashInfo, Does.Contain("/"));
        }

        Assert.That(analysis.ChordId.ChordName, Is.Not.Null.Or.Empty);
        Assert.That(analysis.PlayabilityInfo.Difficulty, Is.Not.Null.Or.Empty);
    }

    [Test]
    public void ClusterVoicing_ReportsClusterFeature()
    {
        var midiValues = new[] { 60, 61, 62, 64, 65 };
        var voicing = BuildVoicingFromMidiValues(midiValues);
        var analysis = VoicingAnalyzer.Analyze(voicing);
        Assert.That(analysis.IntervallicInfo.Features, Contains.Item("Cluster (2 semitones)"));
    }

    private static bool Keeps(int[] midiValues, VoicingTypeFilter filter)
    {
        var voicing = BuildVoicingFromMidiValues(midiValues);
        return VoicingFilters.MatchesCriteria(voicing, VoicingAnalyzer.Analyze(voicing), new VoicingFilterCriteria { VoicingType = filter });
    }

    private static Voicing BuildVoicingFromMidiValues(IReadOnlyList<int> midiValues)
    {
        var positions = new List<Position.Played>();
        var notes = new List<MidiNote>();
        for (var i = 0; i < midiValues.Count; i++)
        {
            var str = new Str(i % 6 + 1);
            var fret = new Fret(i % 5 + 1);
            var location = new PositionLocation(str, fret);
            var midi = new MidiNote(midiValues[i]);
            positions.Add(new(location, midi));
            notes.Add(midi);
        }

        return new([.. positions], [.. notes]);
    }
}
