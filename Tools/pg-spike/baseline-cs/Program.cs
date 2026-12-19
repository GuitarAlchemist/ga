// PostgreSQL retrieval spike: the C# side.
//
// Every number this harness reports comes from the production code path:
// OptickSearchStrategy.SearchInternal (the parallel exact dot-product scan), its
// ApplyFilters/ParseChordName helpers and HybridSearchAsync, called by reflection
// so the comparison does not depend on a reimplementation.
//
// Modes (all paths absolute):
//   rows   <index> <out.csv>                      per-row parse of quality_inferred + vector checksum
//   encode <out.jsonl>                            chord-symbol queries through MusicalQueryEncoder
//   truth  <index> <queries.jsonl> <outDir>       top-50, chord pools (4096) and hybrid results
//   bench  <index> <queries.jsonl> <out.csv> <runs> <conc,conc,...> <k>
//   cold   <index> <queries.jsonl> <out.csv> <k>  open + first query + second query timings
namespace PgSpikeBaseline;

using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using GA.Business.ML.Embeddings.Services;
using GA.Business.ML.Search;

internal sealed record QueryRow(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("instrument")] string Instrument,
    [property: JsonPropertyName("symbol")] string? Symbol,
    [property: JsonPropertyName("root_pc")] int? RootPc,
    [property: JsonPropertyName("quality")] string? Quality,
    [property: JsonPropertyName("bass_pc")] int? BassPc,
    [property: JsonPropertyName("chord_tones")] int[]? ChordTones,
    [property: JsonPropertyName("vec")] double[] Vec);

internal static class Program
{
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    // Spike query vocabulary: 12 roots x 17 qualities = 204 chord symbols.
    private static readonly string[] Roots = ["C", "Db", "D", "Eb", "E", "F", "F#", "G", "Ab", "A", "Bb", "B"];
    private static readonly string[] Qualities =
        ["", "m", "7", "maj7", "m7", "m7b5", "dim7", "sus4", "6", "m6", "9", "maj9", "m9", "add9", "7b9", "13", "aug"];

    private delegate List<VoicingSearchResult> SearchInternalFn(
        double[] query, int limit, string? instrument, string label, CancellationToken ct);

    public static int Main(string[] args)
    {
        PinToFourCpus();
        return args[0] switch
        {
            "rows" => Rows(args[1], args[2]),
            "encode" => Encode(args[1]),
            "truth" => Truth(args[1], args[2], args[3]),
            "bench" => Bench(args[1], args[2], args[3], int.Parse(args[4], CultureInfo.InvariantCulture),
                [.. args[5].Split(',').Select(s => int.Parse(s, CultureInfo.InvariantCulture))],
                int.Parse(args[6], CultureInfo.InvariantCulture)),
            "cold" => Cold(args[1], args[2], args[3], int.Parse(args[4], CultureInfo.InvariantCulture)),
            _ => throw new ArgumentException($"unknown mode {args[0]}"),
        };
    }

    /// <summary>Matches the PostgreSQL container's --cpus 4 as closely as Windows allows: affinity to 4 logical CPUs.</summary>
    private static void PinToFourCpus()
    {
        if (Environment.GetEnvironmentVariable("PGSPIKE_NO_AFFINITY") == "1") return;
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
        {
            Process.GetCurrentProcess().ProcessorAffinity = 0xF;
        }

        Console.Error.WriteLine(
            $"affinity=0xF ProcessorCount={Environment.ProcessorCount} DOTNET_PROCESSOR_COUNT={Environment.GetEnvironmentVariable("DOTNET_PROCESSOR_COUNT")}");
    }

    private static SearchInternalFn Bind(OptickSearchStrategy s)
    {
        var mi = typeof(OptickSearchStrategy).GetMethod("SearchInternal", BindingFlags.NonPublic | BindingFlags.Instance)
                 ?? throw new MissingMethodException("OptickSearchStrategy.SearchInternal");
        return mi.CreateDelegate<SearchInternalFn>(s);
    }

    private static (int Root, string Quality, int? Bass)? ParseChordName(string? name)
    {
        var mi = typeof(OptickSearchStrategy).GetMethod("ParseChordName", BindingFlags.NonPublic | BindingFlags.Static)
                 ?? throw new MissingMethodException("OptickSearchStrategy.ParseChordName");
        var r = mi.Invoke(null, [name]);
        return r is ValueTuple<int, string, int?> t ? (t.Item1, t.Item2, t.Item3) : null;
    }

    // The chord-tone subset check ApplyFilters runs (VoicingShapeFilter is internal).
    private static int[]? ChordTones(string symbol)
    {
        var t = typeof(OptickSearchStrategy).Assembly.GetType("GA.Business.ML.Search.VoicingShapeFilter")
                ?? throw new TypeLoadException("VoicingShapeFilter");
        var mi = t.GetMethod("ChordTones", BindingFlags.Public | BindingFlags.Static)
                 ?? throw new MissingMethodException("VoicingShapeFilter.ChordTones");
        return mi.Invoke(null, [symbol]) is IReadOnlyList<int> tones ? [.. tones] : null;
    }

    private static IEnumerable<VoicingSearchResult> ApplyFilters(IEnumerable<VoicingSearchResult> pool, VoicingSearchFilters f)
    {
        var mi = typeof(OptickSearchStrategy).GetMethod("ApplyFilters", BindingFlags.NonPublic | BindingFlags.Static)
                 ?? throw new MissingMethodException("OptickSearchStrategy.ApplyFilters");
        return (IEnumerable<VoicingSearchResult>)mi.Invoke(null, [pool, f])!;
    }

    private static List<QueryRow> ReadQueries(string path) =>
        [.. File.ReadLines(path).Where(l => l.Length > 0).Select(l => JsonSerializer.Deserialize<QueryRow>(l, Json)!)];

    private static string? Instr(QueryRow q) => q.Instrument.Length == 0 ? null : q.Instrument;

    // ── rows ────────────────────────────────────────────────────────────────
    private static int Rows(string index, string outCsv)
    {
        using var reader = new OptickIndexReader(index);
        using var w = new StreamWriter(outCsv, false, new UTF8Encoding(false));
        w.WriteLine("id,instrument,root_pc,quality,bass_pc,vec_sum,vec_sumsq");
        for (long i = 0; i < reader.Count; i++)
        {
            var m = reader.GetMetadata(i);
            var p = ParseChordName(m.QualityInferred);
            var v = reader.GetVector(i);
            double sum = 0, sumSq = 0;
            foreach (var x in v) { sum += x; sumSq += (double)x * x; }
            w.Write(i.ToString(CultureInfo.InvariantCulture)); w.Write(',');
            w.Write(m.Instrument); w.Write(',');
            w.Write(p is { } a ? a.Root.ToString(CultureInfo.InvariantCulture) : ""); w.Write(',');
            w.Write(p is { } b ? Csv(b.Quality) : ""); w.Write(',');
            w.Write(p is { Bass: int bass } ? bass.ToString(CultureInfo.InvariantCulture) : ""); w.Write(',');
            w.Write(sum.ToString("R", CultureInfo.InvariantCulture)); w.Write(',');
            w.WriteLine(sumSq.ToString("R", CultureInfo.InvariantCulture));
        }

        Console.Error.WriteLine($"rows={reader.Count}");
        return 0;
    }

    private static string Csv(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";

    // ── encode ──────────────────────────────────────────────────────────────
    private static int Encode(string outJsonl)
    {
        var enc = new MusicalQueryEncoder(new ModalVectorService());
        using var w = new StreamWriter(outJsonl, false, new UTF8Encoding(false));
        var n = 0;
        foreach (var r in Roots)
        foreach (var q in Qualities)
        {
            var sym = r + q;
            if (!ChordPitchClasses.TryParse(sym, out _, out _)) { Console.Error.WriteLine($"unparsed {sym}"); continue; }
            var vec = enc.Encode(new StructuredQuery(sym, null, null, null, null));
            var p = ParseChordName(sym);
            w.WriteLine(JsonSerializer.Serialize(
                new QueryRow($"c{n:D3}", "chord", "", sym, p?.Root, p?.Quality, p?.Bass, ChordTones(sym), vec), Json));
            n++;
        }

        Console.Error.WriteLine($"chord queries={n}");
        return 0;
    }

    // ── truth ───────────────────────────────────────────────────────────────
    private static int Truth(string index, string queriesPath, string outDir)
    {
        using var strategy = new OptickSearchStrategy(index);
        var search = Bind(strategy);
        var queries = ReadQueries(queriesPath);
        using var top = new StreamWriter(Path.Combine(outDir, "truth_top50.jsonl"), false, new UTF8Encoding(false));
        using var pool = new StreamWriter(Path.Combine(outDir, "truth_pool4096.jsonl"), false, new UTF8Encoding(false));
        using var hyb = new StreamWriter(Path.Combine(outDir, "truth_hybrid.jsonl"), false, new UTF8Encoding(false));

        foreach (var q in queries)
        {
            var r50 = search(q.Vec, 50, Instr(q), "truth", CancellationToken.None);
            top.WriteLine(JsonSerializer.Serialize(new
            {
                id = q.Id,
                instrument = q.Instrument,
                ids = r50.Select(r => Key(r)).ToArray(),
                scores = r50.Select(r => (float)r.Score).ToArray(),
            }));

            if (q.Kind != "chord") continue;

            // The hybrid path's candidate pool: 4096 for a chord-name filter (HybridPoolSize).
            var p = search(q.Vec, 4096, Instr(q), "pool", CancellationToken.None);
            pool.WriteLine(JsonSerializer.Serialize(new
            {
                id = q.Id,
                instrument = q.Instrument,
                ids = p.Select(r => Key(r)).ToArray(),
                scores = p.Select(r => (float)r.Score).ToArray(),
            }));

            var filters = new VoicingSearchFilters(VoicingType: Instr(q), ChordName: q.Symbol);
            var filtered = ApplyFilters(p, filters).ToList();
            var final = strategy.HybridSearchAsync(q.Vec, filters, 10).GetAwaiter().GetResult();
            hyb.WriteLine(JsonSerializer.Serialize(new
            {
                id = q.Id,
                instrument = q.Instrument,
                symbol = q.Symbol,
                pool_matches = filtered.Count,
                filtered_top10 = filtered.Take(10).Select(r => Key(r)).ToArray(),
                final_top10 = final.Select(r => Key(r)).ToArray(),
            }));
        }

        Console.Error.WriteLine($"truth queries={queries.Count}");
        return 0;
    }

    // SearchInternal drops the row index; (instrument, diagram) is the stable key the Go side resolves.
    private static string Key(VoicingSearchResult r) => r.Document.VoicingType + "|" + r.Document.Diagram;

    // ── bench ───────────────────────────────────────────────────────────────
    private static int Bench(string index, string queriesPath, string outCsv, int runs, int[] concs, int k)
    {
        using var strategy = new OptickSearchStrategy(index);
        var search = Bind(strategy);
        var queries = ReadQueries(queriesPath);

        // Warm-up pass (page cache + JIT), not recorded.
        foreach (var q in queries.Take(50)) search(q.Vec, k, Instr(q), "warm", CancellationToken.None);

        using var w = new StreamWriter(outCsv, false, new UTF8Encoding(false));
        w.WriteLine("engine,run,conc,query,instrument,latency_us,wall_ms");
        foreach (var conc in concs)
        for (var run = 1; run <= runs; run++)
        {
            var lat = new double[queries.Count];
            var next = -1;
            var wall = Stopwatch.StartNew();
            var workers = Enumerable.Range(0, conc).Select(_ => Task.Factory.StartNew(() =>
            {
                int i;
                while ((i = Interlocked.Increment(ref next)) < queries.Count)
                {
                    var sw = Stopwatch.StartNew();
                    search(queries[i].Vec, k, Instr(queries[i]), "bench", CancellationToken.None);
                    lat[i] = sw.Elapsed.TotalMicroseconds;
                }
            }, TaskCreationOptions.LongRunning)).ToArray();
            Task.WaitAll(workers);
            wall.Stop();
            for (var i = 0; i < queries.Count; i++)
            {
                w.WriteLine(string.Join(',', "csharp-optk", run, conc, queries[i].Id, queries[i].Instrument,
                    lat[i].ToString("F1", CultureInfo.InvariantCulture),
                    wall.Elapsed.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture)));
            }

            Console.Error.WriteLine(
                $"conc={conc} run={run} qps={queries.Count / wall.Elapsed.TotalSeconds:F1} p50={Pct(lat, 0.5):F0}us p95={Pct(lat, 0.95):F0}us");
        }

        Console.Error.WriteLine($"working_set_mb={Process.GetCurrentProcess().WorkingSet64 / 1048576.0:F0} private_mb={Process.GetCurrentProcess().PrivateMemorySize64 / 1048576.0:F0}");
        return 0;
    }

    private static double Pct(double[] xs, double p)
    {
        var s = xs.OrderBy(x => x).ToArray();
        return s[(int)Math.Min(s.Length - 1, Math.Ceiling(p * s.Length) - 1)];
    }

    // ── cold ────────────────────────────────────────────────────────────────
    private static int Cold(string index, string queriesPath, string outCsv, int k)
    {
        var queries = ReadQueries(queriesPath);
        var sw = Stopwatch.StartNew();
        using var strategy = new OptickSearchStrategy(index);
        var open = sw.Elapsed.TotalMilliseconds;
        var search = Bind(strategy);
        sw.Restart();
        search(queries[0].Vec, k, Instr(queries[0]), "cold", CancellationToken.None);
        var first = sw.Elapsed.TotalMilliseconds;
        sw.Restart();
        search(queries[1].Vec, k, Instr(queries[1]), "cold", CancellationToken.None);
        var second = sw.Elapsed.TotalMilliseconds;
        var header = !File.Exists(outCsv);
        using var w = new StreamWriter(outCsv, true, new UTF8Encoding(false));
        if (header) w.WriteLine("engine,prefetch,open_ms,first_query_ms,second_query_ms,working_set_mb");
        w.WriteLine(string.Join(',', "csharp-optk",
            Environment.GetEnvironmentVariable("GA_OPTICK_NO_PREFETCH") == "1" ? "off" : "on",
            open.ToString("F1", CultureInfo.InvariantCulture), first.ToString("F1", CultureInfo.InvariantCulture),
            second.ToString("F1", CultureInfo.InvariantCulture),
            (Process.GetCurrentProcess().WorkingSet64 / 1048576.0).ToString("F0", CultureInfo.InvariantCulture)));
        return 0;
    }
}
