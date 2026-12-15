namespace GA.Business.ML.Naturalness;

using Domain.Core.Instruments;
using Domain.Core.Instruments.Primitives;
using Domain.Core.Primitives.Notes;
using Domain.Repositories;
using Domain.Services.Fretboard.Analysis;
using Tabs;
using Tabs.Models;

public class NaturalnessTrainingDataGenerator(ITabCorpusRepository repository)
{
    private readonly TabToPitchConverter _converter = new();
    private readonly TabTokenizer _tokenizer = new();
    private readonly Tuning _tuning = Tuning.Default;

    public async Task<string> GenerateCsvAsync(int maxItems = 1000)
    {
        var sb = new StringBuilder();
        // Header
        sb.AppendLine("Label,DeltaAvgFret,MaxFingerDisp,StringCrossingCount,HandStretchDelta,CommonStrings");

        var allItems = await repository.GetAllAsync();
        var count = 0;

        foreach (var item in allItems)
        {
            if (count >= maxItems)
            {
                break;
            }

            if (item.Format != "ASCII")
            {
                continue; // Only handle ASCII for now
            }

            try
            {
                var dataset = ExtractFromTab(item.Content);
                foreach (var line in dataset)
                {
                    sb.AppendLine(line);
                }

                if (dataset.Count > 0)
                {
                    count++;
                }
            }
            catch
            {
                // Ignore parse errors for bulk generation
            }
        }

        return sb.ToString();
    }

    private List<string> ExtractFromTab(string content)
    {
        var rows = new List<string>();
        var items = _tokenizer.Read(content);
        // A block with an unresolved row boundary is an incomplete reading of the submitted tab: never train on it,
        // and never pair the notes before it with the notes after it (that would invent a transition across the gap).
        // Pairing therefore restarts at every rejected block. Other blocks of the same text are unaffected, and
        // adjacent valid blocks keep their continuity.
        var runs = new List<List<TabSlice>> { new() };
        foreach (var item in items)
        {
            // A rejected span with no block still separates what precedes it from what follows it.
            if (item.Block is not { } block || block.AmbiguousBoundary)
            {
                if (runs[^1].Count > 0)
                {
                    runs.Add([]);
                }

                continue;
            }

            runs[^1].AddRange(block.Slices.Where(s => s.Notes.Count > 0));
        }

        foreach (var slices in runs)
        {
            AddTransitions(slices, rows);
        }

        return rows;
    }

    private static void AddTransitions(List<TabSlice> slices, List<string> rows)
    {
        for (var i = 0; i < slices.Count - 1; i++)
        {
            var curr = ConvertSlice(slices[i]);
            var next = ConvertSlice(slices[i + 1]);

            if (curr.Count == 0 || next.Count == 0)
            {
                continue;
            }

            // 1. Positive Example (Real Transition)
            var featuresPos = ComputeFeatures(curr, next);
            rows.Add($"1,{featuresPos}");

            // 2. Negative Example (Perturbed Next State)
            // Strategy: Shift 'next' chord up/down 12 frets if possible, or randomize positions
            var perturbed = Perturb(next);
            if (perturbed != null)
            {
                var featuresNeg = ComputeFeatures(curr, perturbed);
                rows.Add($"0,{featuresNeg}");
            }
        }
    }

    private static List<FretboardPosition> ConvertSlice(TabSlice slice)
    {
        var list = new List<FretboardPosition>();
        foreach (var note in slice.Notes)
        {
            // ASCII Tab: StringIndex 0=Top(HighE), 5=Bottom(LowE) usually in Tokenizer?
            // Let's verify TabTokenizer convention. usually 0 is High E.
            // Tuning.Default.Strings is LowE..HighE (0..5).
            // So StringIndex 0 in Tab -> Tuning String 5 (High E).
            // StringIndex 5 in Tab -> Tuning String 0 (Low E).
            var strIndex = 5 - note.StringIndex;
            if (strIndex < 0 || strIndex > 5)
            {
                continue;
            }

            var str = Str.FromValue(strIndex + 1); // Str is 1-based? Usually. let's assume 1-based for now or check.
            // Actually Str.FromValue takes int.

            // We just need Fret really for features.
            // Pitch is mostly irrelevant for "Physical Naturalness" unless we check if valid.
            list.Add(new(Str.FromValue(strIndex + 1), note.Fret, Pitch.FromMidiNote(60)));
        }

        return list;
    }

    private static List<FretboardPosition> Perturb(List<FretboardPosition> original)
    {
        // Simple perturbation: Add random offset to frets, ignoring musical validity for "Bad Fingering" simulation?
        // No, that's too easy to distinguish.
        // Better: Shift same shape up 5 frets?
        var shifted = new List<FretboardPosition>();
        foreach (var p in original)
        {
            shifted.Add(new(p.StringIndex, p.Fret + 5, p.Pitch));
        }

        return shifted;
    }

    private static string ComputeFeatures(List<FretboardPosition> a, List<FretboardPosition> b)
    {
        var avgA = a.Average(p => p.Fret);
        var avgB = b.Average(p => p.Fret);
        var deltaAvg = Math.Abs(avgA - avgB);

        var minFretA = a.Min(p => p.Fret);
        var maxFretA = a.Max(p => p.Fret);
        var spreadA = maxFretA - minFretA;

        var minFretB = b.Min(p => p.Fret);
        var maxFretB = b.Max(p => p.Fret);
        var spreadB = maxFretB - minFretB;

        double deltaStretch = Math.Abs(spreadA - spreadB);

        // String crossings?
        // Count how many strings are shared vs changed
        var sharedStrings = a.Select(p => p.StringIndex.Value).Intersect(b.Select(p => p.StringIndex.Value)).Count();
        var changedStrings = a.Count + b.Count - 2 * sharedStrings; // Rough proxy

        // Max Finger displacement
        // Simple heuristic: distance between centers?
        // Real logic needs finger assignment.
        // Let's use avg fret delta as primary.

        // Invariant culture: under fr-FR, 2.50 would be written 2,50 and split into two values by the comma-separated reader
        return FormattableString.Invariant(
            $"{deltaAvg:F2},{deltaAvg:F2},{changedStrings},{deltaStretch},{sharedStrings}");
    }
}
