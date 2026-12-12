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
        // Row boundary that cannot be established from a same-line layout: decline, never guess a split.
        if (_tokenizer.HasAmbiguousRowBoundary(asciiTab))
        {
            return new()
            {
                Events = [],
                AmbiguousBoundary = new(
                    "Ambiguous tab layout: on one line, a row without a closing bar is followed by a row that also starts with a bar, " +
                    "so it cannot be told whether they are two strings or one string written with a space between measures. " +
                    "No notes, chords, key or cadence were inferred. Put each string on its own line (or end each row with a closing bar |) and re-submit.",
                    asciiTab)
            };
        }

        // Check for compact diagrams like x02210 or 3x0003
        var compactMatch = Regex.Match(asciiTab, @"\b([x\d]{6})\b");
        // Check for hyphenated diagrams like x-x-0-2-3-1
        var hyphenMatch = Regex.Match(asciiTab, @"\b((?:[x\d]-){5}[x\d])\b");

        // A real ASCII block (several rows, or any labelled row) always wins over the compact/hyphen shortcut:
        // a row such as "e|-0-0-0-0-0-0-|" contains a hyphenated digit run but is not a diagram, and taking the
        // shortcut would discard the submitted string labels (the tuning evidence).
        var tokenized = _tokenizer.Tokenize(asciiTab);
        var isRealAsciiTab = tokenized.Any(b => b.StringCount >= 2 || b.StringLabels.Any(l => l is not null));

        List<TabBlock> blocks;

        if (isRealAsciiTab)
        {
            blocks = tokenized;
        }
        else if (compactMatch.Success)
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
            blocks = tokenized;
        }

        // Trust boundary: one check, here. The converter only knows Standard-tuning pitches, so a block whose
        // labels contradict Standard is never converted. The whole submission abstains (the unsupported block is
        // not dropped and the rest reconnected into a progression that was never submitted).
        var unsupported = FindUnsupportedBlocks(blocks);
        if (unsupported.Count > 0)
        {
            return new()
            {
                Events = [],
                UnsupportedTuning = new(
                    "Unsupported tuning: the submitted string labels (" +
                    string.Join("; ", unsupported.Select(b => string.Join(" ", b.LabelsHighToLow) + " high-to-low")) +
                    ") do not match Standard tuning (e B G D A E), which is the only tuning supported. " +
                    "No notes, chords, key or cadence were inferred.",
                    unsupported,
                    asciiTab)
            };
        }

        var events = new List<TabEvent>();
        var index = 0;

        foreach (var block in blocks)
        {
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
                    TuningId = AnalysisConstants.DefaultTuning,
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

    /// <summary>
    ///     A block is supported when it carries no string labels (existing default convention, also compact and
    ///     hyphen diagrams) or every label matches Standard for its string. Labels come from the tokenizer.
    ///     No alternate-tuning pitches are computed.
    /// </summary>
    private static List<UnsupportedTabBlock> FindUnsupportedBlocks(List<TabBlock> blocks)
    {
        var unsupported = new List<UnsupportedTabBlock>();
        for (var blockIndex = 0; blockIndex < blocks.Count; blockIndex++)
        {
            var block = blocks[blockIndex];
            var labels = block.StringLabels;
            for (var i = 0; i < labels.Count; i++)
            {
                // Block line i is string (count-1-i) from the bottom; the tab converter maps it to the standard string of that index.
                var expected = StandardLabelsHighFirst.Length - 1 - (labels.Count - 1 - i);
                if (labels[i] is { } label
                    && (expected < 0 || !string.Equals(label, StandardLabelsHighFirst[expected], StringComparison.OrdinalIgnoreCase)))
                {
                    unsupported.Add(new(blockIndex, [.. labels.Select(l => l ?? "?")], [.. block.RawLines]));
                    break;
                }
            }
        }

        return unsupported;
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
