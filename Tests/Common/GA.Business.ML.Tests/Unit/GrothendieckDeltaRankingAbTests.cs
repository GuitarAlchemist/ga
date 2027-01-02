namespace GA.Business.ML.Tests.Unit;

using System.Diagnostics;
using System.Text.Json;
using GA.Business.ML.Agents;
using GA.Domain.Core.Instruments;
using GA.Domain.Core.Instruments.Primitives;
using GA.Domain.Core.Primitives.Notes;
using GA.Domain.Core.Theory.Atonal;
using GA.Domain.Services.Atonal.Grothendieck;
using GA.Domain.Services.Fretboard.Analysis;

/// <summary>
///     Offline A/B for issue #776 follow-up: does adding the corrected Grothendieck delta to a voicing-path score
///     change the chosen path? Evaluation only; no production ranking is changed by this file.
///     <list type="bullet">
///         <item>A = existing playability score (PhysicalCostService static + transition cost), delta term zero.</item>
///         <item>B = A + <see cref="DeltaWeight" /> x GrothendieckService.ComputeHarmonicCost(delta of consecutive pitch-class sets). Weight fixed before any run.</item>
///         <item>Slice EXACT: every candidate at a step has exactly the chord's canonical pitch-class set (see <c>Chord</c>), so the delta is the same for
///         every candidate edge and cannot reorder any complete path (asserted, not assumed).</item>
///         <item>Slice VARIANT (separately labelled): the pool also holds rootless and no-fifth voicings (OPTIC-K tags
///         "rootless"/"shell" exist), so edge deltas differ between candidates.</item>
///     </list>
///     The pool is a deterministic enumeration on the fretboard (standard tuning); it is NOT the OPTIC-K index
///     (state/voicings/optick.index is not present on the runner and rebuilds are out of scope).
///     Set <c>GA_AB_ARTIFACT</c> to a file path to write the evidence JSON.
/// </summary>
[TestFixture]
public class GrothendieckDeltaRankingAbTests
{
    private const double DeltaWeight = 1.0; // B = A + 1.0 x harmonic cost (0.6 x L1); fixed for all holdouts
    private const double SensitivityWeight = 10.0; // exploratory only, reported separately
    private const int PoolPerVariant = 20;
    private const int MaxFret = 12;
    private const int MaxFrettedSpan = 3; // fretted frets (>0) within 4 frets

    private static readonly string[][] Progressions =
    [
        ["Dm9", "G13", "Cmaj9"], // primary (requested)
        ["Em9", "A13", "Dmaj9"], // held out, declared before running
        ["Am9", "D13", "Gmaj9"],
        ["Gm9", "C13", "Fmaj9"],
        ["Dm7", "G7", "Cmaj7"],
        ["Bm7b5", "E7", "Am7"]
    ];

    private static readonly PhysicalCostService Cost = new();
    private static readonly GrothendieckService Grothendieck = new();
    private static readonly int[] OpenMidi = [.. Enumerable.Range(1, 6).Select(s => Tuning.Default[Str.FromValue(s)].MidiNote.Value)];

    private sealed record Voicing(int[] Frets, int[] Midi, int[] Pcs, List<FretboardPosition> Shape, double Static, string Diagram, string Variant)
    {
        public PitchClassSet Set => new([.. Pcs]);
    }

    /// <summary>
    ///     The vocabulary spells 13th chords as 7-note stacks, which cannot be played on 6 strings. Canonical tone set
    ///     (declared before any run): 13th chords drop the fifth and the 11th; every other chord keeps all its tones.
    /// </summary>
    private static int[] Chord(string symbol)
    {
        Assert.That(ChordVocabulary.TryGetPitchClassesStrict(symbol, out var pcs), Is.True, symbol);
        var all = pcs.ToArray();
        if (all.Length < 7) return all;
        var root = all[0];
        return [.. all.Where(p => p != (root + 7) % 12 && p != (root + 5) % 12)];
    }

    /// <summary>All contiguous 4-6 string shapes whose sounding pitch-class set equals <paramref name="target" />.</summary>
    private static List<Voicing> Enumerate(int[] target, string variant)
    {
        var want = target.Order().ToArray();
        var found = new List<Voicing>();
        var frets = new int[6];

        void Walk(int s, int first, int last)
        {
            if (s == 6)
            {
                if (first < 0 || last - first + 1 < 4) return;
                var sounding = Enumerable.Range(first, last - first + 1).ToArray();
                if (sounding.Any(i => frets[i] < 0)) return; // no internal mutes
                var midi = sounding.Select(i => OpenMidi[i] + frets[i]).ToArray();
                var pcs = midi.Select(m => m % 12).Distinct().Order().ToArray();
                if (!pcs.SequenceEqual(want)) return;
                var fretted = sounding.Select(i => frets[i]).Where(f => f > 0).ToArray();
                if (fretted.Length > 0 && fretted.Max() - fretted.Min() > MaxFrettedSpan) return;
                var shape = sounding.Select(i => new FretboardPosition(Str.FromValue(i + 1), frets[i], Pitch.FromMidiNote(MidiNote.FromValue(OpenMidi[i] + frets[i])))).ToList();
                var diagram = string.Join("-", Enumerable.Range(0, 6).Select(i => frets[i] < 0 ? "x" : frets[i].ToString()));
                found.Add(new([.. frets], midi, pcs, shape, Cost.CalculateStaticCost(shape).TotalCost, diagram, variant));
                return;
            }

            for (var f = -1; f <= MaxFret; f++)
            {
                if (f >= 0 && !want.Contains((OpenMidi[s] + f) % 12)) continue;
                if (f < 0 && first >= 0 && last == s - 1) { } // mute allowed; contiguity checked at the end
                frets[s] = f;
                Walk(s + 1, f >= 0 && first < 0 ? s : first, f >= 0 ? s : last);
            }
        }

        Walk(0, -1, -1);
        return [.. found.OrderBy(v => v.Static).ThenBy(v => v.Diagram, StringComparer.Ordinal).Take(PoolPerVariant)];
    }

    private static List<Voicing> ExactPool(string chord) => Enumerate(Chord(chord), "exact");

    private static List<Voicing> VariantPool(string chord)
    {
        var pcs = Chord(chord);
        var root = pcs[0];
        var fifth = (root + 7) % 12;
        var pool = ExactPool(chord);
        pool.AddRange(Enumerate([.. pcs.Where(p => p != root)], "rootless"));
        if (pcs.Contains(fifth)) pool.AddRange(Enumerate([.. pcs.Where(p => p != fifth)], "no-fifth"));
        return pool;
    }

    private static double EdgeHarmonic(Voicing a, Voicing b) =>
        Grothendieck.ComputeHarmonicCost(Grothendieck.ComputeDelta(a.Set.IntervalClassVector, b.Set.IntervalClassVector));

    private sealed record PathScore(int[] Idx, double A, double Delta);

    /// <summary>Exhaustive scoring of every complete path (pools are small), ties broken by index order.</summary>
    private static List<PathScore> ScoreAll(List<List<Voicing>> pools)
    {
        var all = new List<PathScore>();
        var n = pools.Count;
        var idx = new int[n];

        void Rec(int step, double a, double d)
        {
            if (step == n) { all.Add(new([.. idx], a, d)); return; }
            for (var i = 0; i < pools[step].Count; i++)
            {
                idx[step] = i;
                var v = pools[step][i];
                var na = a + v.Static;
                var nd = d;
                if (step > 0)
                {
                    var p = pools[step - 1][idx[step - 1]];
                    na += Cost.CalculateTransitionCost(p.Shape, v.Shape);
                    nd += EdgeHarmonic(p, v);
                }

                Rec(step + 1, na, nd);
            }
        }

        Rec(0, 0, 0);
        return all;
    }

    private static List<PathScore> Rank(List<PathScore> all, double w) =>
        [.. all.OrderBy(p => p.A + w * p.Delta).ThenBy(p => string.Join(",", p.Idx.Select(i => i.ToString("D3"))), StringComparer.Ordinal)];

    private static double VoiceMovement(List<List<Voicing>> pools, int[] idx)
    {
        double total = 0;
        for (var s = 1; s < idx.Length; s++)
        {
            var a = pools[s - 1][idx[s - 1]].Midi.Order().ToArray();
            var b = pools[s][idx[s]].Midi.Order().ToArray();
            total += Enumerable.Range(0, Math.Min(a.Length, b.Length)).Sum(i => Math.Abs(a[i] - b[i]));
        }

        return total;
    }

    private static object Describe(List<List<Voicing>> pools, PathScore p, double w) => new
    {
        score = Math.Round(p.A + w * p.Delta, 4),
        playabilityA = Math.Round(p.A, 4),
        deltaTerm = Math.Round(w * p.Delta, 4),
        voiceMovementSemitones = VoiceMovement(pools, p.Idx),
        steps = p.Idx.Select((i, s) => new { diagram = pools[s][i].Diagram, midi = pools[s][i].Midi, variant = pools[s][i].Variant, staticCost = Math.Round(pools[s][i].Static, 3) }).ToArray()
    };

    private static int RankOf(List<PathScore> ranking, PathScore target) =>
        1 + ranking.FindIndex(p => p.Idx.SequenceEqual(target.Idx));

    private static object RunSlice(string[] prog, Func<string, List<Voicing>> pool, bool exact)
    {
        var pools = prog.Select(pool).ToList();
        var all = ScoreAll(pools);
        var a = Rank(all, 0);
        var b = Rank(all, DeltaWeight);
        var s = Rank(all, SensitivityWeight);
        var deltas = all.Select(p => Math.Round(p.Delta, 6)).Distinct().Order().ToArray();
        var edgeValues = Enumerable.Range(1, prog.Length - 1)
            .Select(step => pools[step - 1].SelectMany(p => pools[step].Select(q => Math.Round(EdgeHarmonic(p, q), 6))).Distinct().Order().ToArray())
            .ToArray();

        var topK = 10;
        var overlap = a.Take(topK).Count(x => b.Take(topK).Any(y => y.Idx.SequenceEqual(x.Idx)));
        var samePath = a[0].Idx.SequenceEqual(b[0].Idx);

        if (exact)
        {
            // Critical control: every complete path gets the same delta term, so B cannot reorder anything.
            Assert.That(deltas, Has.Length.EqualTo(1), $"{string.Join(">", prog)}: exact pools must give a constant delta");
            Assert.That(samePath, Is.True);
            Assert.That(b.Select(p => p.Idx).Take(500), Is.EqualTo(a.Select(p => p.Idx).Take(500)), "full ordering identical");
        }

        // warm timing (median of 5 full rankings), informational only
        double Median(Func<List<PathScore>> f)
        {
            f();
            var t = new List<double>();
            for (var i = 0; i < 5; i++) { var sw = Stopwatch.StartNew(); f(); t.Add(sw.Elapsed.TotalMilliseconds); }
            return Math.Round(t.Order().ElementAt(2), 2);
        }

        return new
        {
            progression = prog,
            slice = exact ? "exact-voicings" : "variant-pool (rootless + no-fifth added)",
            poolSizes = pools.Select(p => p.Count).ToArray(),
            completePaths = all.Count,
            distinctPathDeltaTerms = deltas,
            distinctEdgeHarmonicCostsPerEdge = edgeValues,
            A = Describe(pools, a[0], 0),
            B = Describe(pools, b[0], DeltaWeight),
            samePathAandB = samePath,
            rankOfBBestUnderA = RankOf(a, b[0]),
            rankOfABestUnderB = RankOf(b, a[0]),
            top10OverlapAB = overlap,
            sensitivityW10 = new { samePathAsA = a[0].Idx.SequenceEqual(s[0].Idx), best = Describe(pools, s[0], SensitivityWeight), rankUnderA = RankOf(a, s[0]) },
            warmMedianMs = new { A = Median(() => Rank(all, 0)), B = Median(() => Rank(all, DeltaWeight)) }
        };
    }

    [Test]
    public void ExactVoicings_DeltaIsConstantAcrossCandidates_SoItCannotReorderPaths()
    {
        foreach (var prog in Progressions)
        {
            var pools = prog.Select(ExactPool).ToList();
            Assert.That(pools.All(p => p.Count > 0), Is.True, string.Join(">", prog));
            for (var step = 0; step < pools.Count; step++)
            {
                Assert.That(pools[step].Select(v => string.Join(",", v.Pcs)).Distinct().Count(), Is.EqualTo(1));
            }

            for (var step = 1; step < pools.Count; step++)
            {
                var edge = pools[step - 1].SelectMany(p => pools[step].Select(q => Math.Round(EdgeHarmonic(p, q), 9))).Distinct().ToList();
                Assert.That(edge, Has.Count.EqualTo(1), $"{string.Join(">", prog)} edge {step}");
            }
        }
    }

    [Test]
    public void RunAb_AllProgressions_WritesEvidenceWhenRequested()
    {
        var evidence = new List<object>();
        foreach (var prog in Progressions)
        {
            evidence.Add(RunSlice(prog, ExactPool, exact: true));
            evidence.Add(RunSlice(prog, VariantPool, exact: false));
        }

        var json = JsonSerializer.Serialize(new
        {
            issue = 776,
            weights = new { A = 0.0, B = DeltaWeight, exploratory = SensitivityWeight },
            scoring = "A = sum PhysicalCostService static + transition cost (default profile, no ML ranker); B = A + w x GrothendieckService.ComputeHarmonicCost(consecutive pitch-class sets)",
            pool = $"deterministic fretboard enumeration, standard tuning, frets 0-{MaxFret}, 4-6 contiguous strings, fretted span <= {MaxFrettedSpan}, top {PoolPerVariant} per variant by (static cost, diagram); NOT the OPTIC-K index",
            runs = evidence
        }, new JsonSerializerOptions { WriteIndented = true });

        TestContext.Out.WriteLine(json);
        if (Environment.GetEnvironmentVariable("GA_AB_ARTIFACT") is { Length: > 0 } path)
        {
            File.WriteAllText(path, json);
        }
    }
}
