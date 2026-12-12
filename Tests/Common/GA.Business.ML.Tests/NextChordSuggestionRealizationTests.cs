namespace GA.Business.ML.Tests;

using GA.Business.Core.Analysis;
using GA.Business.ML.Embeddings;
using GA.Business.ML.Rag;
using GA.Business.ML.Rag.Models;
using GA.Business.ML.Retrieval;
using GA.Business.ML.Tabs;
using GA.Domain.Core.Instruments.Fretboard.Voicings.Core;
using GA.Domain.Core.Instruments.Positions;
using GA.Domain.Core.Instruments.Primitives;
using GA.Domain.Core.Primitives.Notes;
using GA.Domain.Services.Fretboard.Analysis;
using GA.Domain.Services.Fretboard.Voicings.Analysis;
using TestInfrastructure;

/// <summary>
///     Transition cost of <see cref="NextChordSuggestionService.SuggestNextAsync" /> must be computed on the
///     physical shape each document actually carries. Producers disagree on string order:
///     tab conversion writes diagrams low string first, the voicing index writes string 1 (high e) first.
///     The current document comes from the real tab conversion, candidates from the real index factory.
///     Every candidate shares one embedding, so harmonic scores are tied and only physical cost ranks them.
/// </summary>
[TestFixture]
public class NextChordSuggestionRealizationTests
{
    // Standard tuning, string 1 (high e) first — the order VoicingGenerator and the index use.
    private static readonly int[] OpenStringMidiHighFirst = [64, 59, 55, 50, 45, 40];

    [Test]
    public async Task SameShape_FromOppositeStringOrders_CostsZero_AndRanksAboveOneFretAway()
    {
        var current = await TabDocumentAsync("0-0-x-4-x-x");
        Assert.That(current.MidiNotes, Is.EquivalentTo(new[] { 40, 45, 59 }), "tab MIDI");

        var sameShape = IndexDocument("x-x-4-x-0-0"); // 59,45,40 — same physical shape
        var oneFretAway = IndexDocument("x-x-3-x-0-0");
        Assert.That(sameShape.MidiNotes, Is.EquivalentTo(new[] { 59, 45, 40 }), "index MIDI");

        var ranked = await SuggestAsync(current, sameShape, oneFretAway);

        Assert.Multiple(() =>
        {
            Assert.That(ranked[0].Doc.Id, Is.EqualTo(sameShape.Id), "same shape ranks first");
            Assert.That(ranked[0].PhysicalCost, Is.EqualTo(0.0), "same shape cost");
            Assert.That(ranked[0].PhysicalGeometryKnown, Is.True);
            Assert.That(ranked[1].Doc.Id, Is.EqualTo(oneFretAway.Id));
            Assert.That(ranked[1].PhysicalCost, Is.EqualTo(1.0), "one fret away cost");
            Assert.That(ranked[0].HarmonicScore, Is.EqualTo(ranked[1].HarmonicScore), "harmonic scores tied");
        });
    }

    [Test]
    public async Task Unison_RetainsBothSoundingsOnTheTabDocument_AndSameShapeCostsZero()
    {
        var current = await TabDocumentAsync("x-x-x-4-0-0");
        Assert.That(current.MidiNotes, Is.EqualTo(new[] { 59, 59, 64 }), "both unison soundings retained");
        Assert.That(current.PitchClasses, Is.EqualTo(new[] { 4, 11 }), "pitch classes still deduplicated");

        var sameShape = IndexDocument("0-0-4-x-x-x"); // 64,59,59
        var other = IndexDocument("0-0-3-x-x-x");
        Assert.That(sameShape.MidiNotes, Is.EquivalentTo(new[] { 64, 59, 59 }));

        var ranked = await SuggestAsync(current, sameShape, other);

        Assert.Multiple(() =>
        {
            Assert.That(ranked.Single(r => r.Doc.Id == sameShape.Id).PhysicalCost, Is.EqualTo(0.0));
            Assert.That(ranked.Single(r => r.Doc.Id == other.Id).PhysicalCost, Is.EqualTo(1.0));
        });
    }

    [Test]
    public async Task DiagramWhoseFretsDoNotSoundTheMidi_IsNotAuthoritative()
    {
        // Low-to-high 'x-x-x-x-x-1' puts fret 1 on the high e string = 65, but the document says 64.
        var current = TabLikeDocument("x-x-x-x-x-1", [64]);
        var candidate = IndexDocument("x-x-x-x-x-1");

        var ranked = await SuggestAsync(current, candidate);

        Assert.Multiple(() =>
        {
            Assert.That(ranked[0].PhysicalGeometryKnown, Is.False);
            Assert.That(ranked[0].PhysicalCost, Is.EqualTo(NextChordSuggestionService.UnavailablePhysicalCost));
        });
    }

    [Test]
    public async Task UnavailableGeometry_NeverGetsAPerfectScore_AndIsDistinguishable()
    {
        var current = IndexDocument("x-x-4-x-0-0");
        var known = IndexDocument("x-x-3-x-0-0");
        var dropD = IndexDocument("x-x-3-x-0-0") with { Id = "drop-d", Diagram = "x-x-x-x-x-0", TuningId = "DropD", MidiNotes = [38] };
        var allMuted = IndexDocument("x-x-3-x-0-0") with { Id = "all-muted", Diagram = "x-x-x-x-x-x", MidiNotes = [] };
        var unknownProvenance = IndexDocument("x-x-4-x-0-0") with { Id = "unknown-engine", AnalysisEngine = "Demo" };

        var ranked = await SuggestAsync(current, known, dropD, allMuted, unknownProvenance);

        Assert.Multiple(() =>
        {
            Assert.That(ranked.Single(r => r.Doc.Id == known.Id).PhysicalGeometryKnown, Is.True);
            foreach (var id in new[] { dropD.Id, allMuted.Id, "unknown-engine" })
            {
                var r = ranked.Single(x => x.Doc.Id == id);
                Assert.That(r.PhysicalGeometryKnown, Is.False, id);
                Assert.That(r.PhysicalCost, Is.GreaterThan(0.0), id);
            }

            Assert.That(ranked[0].Doc.Id, Is.EqualTo(known.Id), "validated candidate outranks unavailable ones");
        });
    }

    [Test]
    public async Task UnavailableCurrentGeometry_NeverYieldsAZeroCostForAnyCandidate()
    {
        var current = IndexDocument("x-x-3-x-0-0") with
        {
            Id = "drop-d", Diagram = "x-x-x-x-x-0", TuningId = "DropD", MidiNotes = [38]
        };
        var ranked = await SuggestAsync(current, IndexDocument("x-x-4-x-0-0"));

        Assert.That(ranked[0].PhysicalGeometryKnown, Is.False);
        Assert.That(ranked[0].PhysicalCost, Is.GreaterThan(0.0));
    }

    // ---- real ASCII-tab producer: string labels are tuning evidence -----------------------------------------

    private const string OpenStringsIndexShape = "0-0-0-0-0-0";

    [Test]
    public async Task AsciiTab_LabelledEBGDAD_IsNotCertifiedStandard_AndGeometryIsUnavailable()
    {
        // Labels high-to-low e,B,G,D,A,D: the bass string is D (MIDI 38 in Drop D), not E (40).
        var current = await AsciiTabDocumentAsync("e|---0---|", "B|---0---|", "G|---0---|", "D|---0---|", "A|---0---|", "D|---0---|");
        var sameIndexShape = IndexDocument(OpenStringsIndexShape);

        var ranked = await SuggestAsync(current, sameIndexShape);

        Assert.Multiple(() =>
        {
            Assert.That(current.TuningId, Is.Not.EqualTo(AnalysisConstants.DefaultTuning).IgnoreCase, "not certified Standard");
            Assert.That(current.TuningId, Does.Contain("D-A-D-G-B-e"), "label evidence preserved low-to-high");
            Assert.That(ranked[0].PhysicalGeometryKnown, Is.False, "geometry unavailable, not known");
            Assert.That(ranked[0].PhysicalCost, Is.EqualTo(NextChordSuggestionService.UnavailablePhysicalCost), "not a zero");
        });
    }

    [Test]
    public async Task AsciiTab_LabelledEBGDAE_StillResolvesStandard_AndSameIndexShapeCostsZero()
    {
        var current = await AsciiTabDocumentAsync("e|---0---|", "B|---0---|", "G|---0---|", "D|---0---|", "A|---0---|", "E|---0---|");
        var ranked = await SuggestAsync(current, IndexDocument(OpenStringsIndexShape));

        Assert.Multiple(() =>
        {
            Assert.That(current.TuningId, Is.EqualTo(AnalysisConstants.DefaultTuning));
            Assert.That(ranked[0].PhysicalGeometryKnown, Is.True);
            Assert.That(ranked[0].PhysicalCost, Is.EqualTo(0.0));
        });
    }

    [Test]
    public async Task AsciiTab_Unlabelled_KeepsTheStandardDefaultConvention()
    {
        var current = await AsciiTabDocumentAsync("|---0---|", "|---0---|", "|---0---|", "|---0---|", "|---0---|", "|---0---|");
        var ranked = await SuggestAsync(current, IndexDocument(OpenStringsIndexShape));

        Assert.Multiple(() =>
        {
            Assert.That(current.TuningId, Is.EqualTo(AnalysisConstants.DefaultTuning));
            Assert.That(ranked[0].PhysicalGeometryKnown, Is.True);
            Assert.That(ranked[0].PhysicalCost, Is.EqualTo(0.0));
        });
    }

    // ---- helpers -------------------------------------------------------------------------------------------

    private static async Task<List<NextChordSuggestionService.SuggestionResult>> SuggestAsync(
        ChordVoicingRagDocument current, params ChordVoicingRagDocument[] candidates)
    {
        var embedding = TestServices.CreateGenerator().GenerateEmbeddingAsync(IndexDocument("x-x-4-x-0-0")).Result;
        var index = new InMemoryIndex([.. candidates.Select(c => c with { Embedding = embedding })]);
        var service = new NextChordSuggestionService(new SpectralRetrievalService(index), new PhysicalCostService());
        return await service.SuggestNextAsync(current with { Embedding = embedding }, topK: 10);
    }

    private static async Task<ChordVoicingRagDocument> AsciiTabDocumentAsync(params string[] highToLowLines)
    {
        var result = await TestServices.CreateTabAnalysisService().AnalyzeAsync(string.Join("\n", highToLowLines));
        return result.Events.Single().Document;
    }

    private static async Task<ChordVoicingRagDocument> TabDocumentAsync(string hyphenTab)
    {
        var result = await TestServices.CreateTabAnalysisService().AnalyzeAsync(hyphenTab);
        return result.Events.Single().Document;
    }

    private static ChordVoicingRagDocument IndexDocument(string highFirstDiagram)
    {
        var voicing = BuildVoicing(highFirstDiagram);
        return VoicingDocumentFactory.FromAnalysis(voicing, VoicingAnalyzer.Analyze(voicing));
    }

    private static ChordVoicingRagDocument TabLikeDocument(string diagram, int[] midi) =>
        IndexDocument("x-x-4-x-0-0") with
        {
            Id = "tab-like", AnalysisEngine = AnalysisConstants.TabAnalysisEngine, Diagram = diagram, MidiNotes = midi
        };

    private static Voicing BuildVoicing(string highFirstDiagram)
    {
        var parts = highFirstDiagram.Split('-');
        var positions = new List<Position>();
        var notes = new List<MidiNote>();
        for (var i = 0; i < parts.Length; i++)
        {
            var str = new Str(i + 1);
            if (parts[i] is "x")
            {
                positions.Add(new Position.Muted(str));
                continue;
            }

            var fret = int.Parse(parts[i]);
            var midiNote = new MidiNote(OpenStringMidiHighFirst[i] + fret);
            positions.Add(new Position.Played(new PositionLocation(str, new Fret(fret)), midiNote));
            notes.Add(midiNote);
        }

        return new Voicing([.. positions], [.. notes]);
    }

    private sealed class InMemoryIndex(List<ChordVoicingRagDocument> docs) : IVectorIndex
    {
        public IReadOnlyList<ChordVoicingRagDocument> Documents => docs;
        public IEnumerable<(ChordVoicingRagDocument Doc, double Score)> Search(float[] queryVector, int topK = 10) => [];
        public ChordVoicingRagDocument? FindByIdentity(string identity) => docs.FirstOrDefault(d => d.Id == identity);
        public Task<bool> IsStaleAsync(string currentSchemaVersion) => Task.FromResult(false);
        public Task IndexAsync(IEnumerable<ChordVoicingRagDocument> d) => Task.CompletedTask;
    }
}
