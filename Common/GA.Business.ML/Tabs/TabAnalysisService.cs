namespace GA.Business.ML.Tabs;

using System.Text.RegularExpressions;
using Domain.Core.Theory.Atonal;
using Domain.Services.Fretboard.Voicings.Analysis;
using Models;
using Musical.Analysis;

// For PitchClass, PitchClassSet

public class TabAnalysisService(
    TabTokenizer tokenizer,
    TabToPitchConverter converter,
    MusicalEmbeddingGenerator generator,
    CadenceDetector cadenceDetector)
{
    private readonly CadenceDetector _cadenceDetector = cadenceDetector;
    private readonly TabToPitchConverter _converter = converter;
    private readonly MusicalEmbeddingGenerator _generator = generator;
    private readonly TabTokenizer _tokenizer = tokenizer;

    public async Task<TabAnalysisResult> AnalyzeAsync(string asciiTab)
    {
        // Check for compact diagrams like x02210 or 3x0003
        var compactMatch = Regex.Match(asciiTab, @"\b([x\d]{6})\b");
        // Check for hyphenated diagrams like x-x-0-2-3-1
        var hyphenMatch = Regex.Match(asciiTab, @"\b((?:[x\d]-){5}[x\d])\b");

        List<TabBlock> blocks;

        if (compactMatch.Success)
        {
            var code = compactMatch.Groups[1].Value;
            var notes = new List<TabNote>();
            for (var i = 0; i < 6; i++)
            {
                var c = code[i];
                if (char.IsDigit(c))
                {
                    // "x02210" -> Index 0 is Low E (String 0)
                    notes.Add(new(i, c - '0'));
                }
            }

            blocks =
            [
                new()
                {
                    StringCount = 6,
                    Slices = { new() { Notes = notes } }
                }
            ];
        }
        else if (hyphenMatch.Success)
        {
            var code = hyphenMatch.Groups[1].Value.Replace("-", "");
            var notes = new List<TabNote>();
            for (var i = 0; i < 6; i++)
            {
                var c = code[i];
                if (char.IsDigit(c))
                {
                    // "x-x-0-2-3-1" -> Index 0 is Low E
                    notes.Add(new(i, c - '0'));
                }
            }

            blocks =
            [
                new()
                {
                    StringCount = 6,
                    Slices = { new() { Notes = notes } }
                }
            ];
        }
        else
        {
            blocks = _tokenizer.Tokenize(asciiTab);
        }

        var events = new List<TabEvent>();
        var index = 0;

        foreach (var block in blocks)
        {
            var tuningId = ResolveTuningId(block);
            foreach (var slice in block.Slices)
            {
                if (slice.IsEmpty || slice.IsBarLine)
                {
                    continue;
                }

                if (slice.Notes.Count == 0)
                {
                    continue;
                }

                var midiNotes = TabToPitchConverter.GetMidiNotes(slice);
                if (midiNotes.Count == 0)
                {
                    continue;
                }

                var pitchClasses = _converter.GetPitchClasses(slice);

                // Use Core Analyzer for robust identification (Root, Name, Function)
                var pcsList = pitchClasses.Select(pc => PitchClass.FromValue(pc)).ToList();
                var pcsSet = new PitchClassSet(pcsList);
                var bassPc = PitchClass.FromValue(midiNotes.Min() % 12);

                var analysis = VoicingHarmonicAnalyzer.IdentifyChord(pcsSet, pcsList, bassPc);

                // Use domain model to get Forte number
                var forteCode = ForteCatalog.TryGetForteNumber(pcsSet.PrimeForm, out var forte)
                    ? forte.ToString()
                    : null;

                var doc = new ChordVoicingRagDocument
                {
                    Id = Guid.NewGuid().ToString(),
                    ChordName = analysis.ChordName,
                    RootPitchClass = analysis.TryGetRootPitchClass(out var r)
                        ? r.Value
                        : midiNotes.Min() % 12,
                    MidiNotes = [.. TabToPitchConverter.GetSoundingMidiNotes(slice)],
                    PitchClasses = [.. pitchClasses],
                    PitchClassSet = string.Join(",", pitchClasses),
                    SemanticTags = [], // Will be populated by AutoTaggingService
                    Diagram = FormatDiagram(slice),

                    // Richer Metadata from Analyzer
                    HarmonicFunction = analysis.HarmonicFunction,
                    Quality = analysis.Quality,
                    IsNaturallyOccurring = analysis.IsNaturallyOccurring,

                    // Defaults required by schema logic
                    IntervalClassVector = pcsSet.IntervalClassVector.ToString(),
                    Consonance = Math.Max(0.0, 1.0 - pcsSet.IntervalClassVector.Sum() / 12.0),
                    MinFret = slice.Notes.Min(n => n.Fret),
                    MaxFret = slice.Notes.Max(n => n.Fret),

                    // Required fields
                    SearchableText = $"{analysis.ChordName} {analysis.HarmonicFunction}",
                    PossibleKeys = [.. pcsSet.GetCompatibleKeys().Select(k => k.ToString())],
                    YamlAnalysis = "{}",
                    AnalysisEngine = AnalysisConstants.TabAnalysisEngine,
                    AnalysisVersion = "1.1",
                    Jobs = [],
                    TuningId = tuningId,
                    PitchClassSetId = pcsSet.Id.ToString(),
                    ForteCode = forteCode
                };

                var embedding = await _generator.GenerateEmbeddingAsync(doc);

                events.Add(new()
                {
                    TimestampIndex = index++,
                    OriginalSlice = slice,
                    Document = doc,
                    Embedding = embedding
                });
            }
        }

        // Detect Cadence
        var progression = events.Select(e => e.Document).ToList();
        var cadenceMatch = _cadenceDetector.DetectCadence(progression);
        var cadenceString = cadenceMatch != null
            ? $"{cadenceMatch.Definition.Name} in Key of {cadenceMatch.Key.ToSharpNote()}"
            : null;

        return new() { Events = events, DetectedCadence = cadenceString };
    }

    // Standard tuning string labels, high string first (case-insensitive: "e" and "E" both appear in the wild).
    private static readonly string[] StandardLabelsHighFirst = ["E", "B", "G", "D", "A", "E"];

    private static readonly Regex StringLabelRegex = new(@"^([A-Ga-g][#b]?)\|", RegexOptions.Compiled);

    /// <summary>
    ///     The tab converter only knows Standard-tuning pitches. A block is certified Standard only when it
    ///     carries no string labels (existing default convention) or every label matches Standard for its string.
    ///     An explicit contradicting label (e.g. e,B,G,D,A,D) yields <c>Labeled:&lt;low-to-high labels&gt;</c>,
    ///     preserving the evidence; downstream physical scoring treats any non-Standard TuningId as unavailable.
    ///     No alternate-tuning pitches are computed here.
    /// </summary>
    private static string ResolveTuningId(TabBlock block)
    {
        if (block.RawLines.Count == 0)
        {
            return AnalysisConstants.DefaultTuning; // compact / hyphen diagrams carry no labels
        }

        var labels = block.RawLines.Select(l => StringLabelRegex.Match(l) is { Success: true } m ? m.Groups[1].Value : null).ToList();
        for (var i = 0; i < labels.Count; i++)
        {
            // Block line i is string (count-1-i) from the bottom; the tab converter maps it to the standard string of that index.
            var expected = StandardLabelsHighFirst.Length - 1 - (labels.Count - 1 - i);
            if (labels[i] is { } label
                && (expected < 0 || !string.Equals(label, StandardLabelsHighFirst[expected], StringComparison.OrdinalIgnoreCase)))
            {
                return "Labeled:" + string.Join("-", labels.AsEnumerable().Reverse().Select(x => x ?? "?"));
            }
        }

        return AnalysisConstants.DefaultTuning;
    }

    private static string FormatDiagram(TabSlice slice)
    {
        // Infer string count from the block or slice
        // TabSlice doesn't check string count, but Notes has StringIndex.
        // Assuming Standard Tuning 6 strings for diagram if not specified?
        // Or calculate max StringIndex + 1.

        var maxStringIdx = 5; // Default to 6-string guitar
        if (slice.Notes.Any())
        {
            maxStringIdx = Math.Max(maxStringIdx, slice.Notes.Max(n => n.StringIndex));
        }

        // Build array of "x"
        var frets = new string[maxStringIdx + 1];
        Array.Fill(frets, "x");

        foreach (var note in slice.Notes)
        {
            if (note.StringIndex >= 0 && note.StringIndex < frets.Length)
            {
                frets[note.StringIndex] = note.Fret.ToString();
            }
        }

        return string.Join("-", frets);
    }
}
