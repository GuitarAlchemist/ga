namespace GA.Business.ML.Search;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics.Tensors;
using GA.Domain.Services.Fretboard.Voicings.Core;
using Rag.Models;

/// <summary>
///     Voicing search backed by the OPTK v4 mmap index (<see cref="OptickIndexReader"/>).
///     Since on-disk vectors are pre-scaled and L2-normalized, cosine similarity reduces
///     to a dot product; search is a parallel scan + top-K heap.
///
///     Query vectors are expected to already be weighted + L2-normalized in the compact
///     layout (124 dims for v1.8) — produced by <c>MusicalQueryEncoder</c>.
/// </summary>
public sealed class OptickSearchStrategy : IVoicingSearchStrategy, IDisposable
{
    private readonly OptickIndexReader _reader;
    private long _totalSearches;
    private long _totalSearchTicks;
    private int _findSimilarWarned;

    public OptickSearchStrategy(string indexPath) => _reader = new OptickIndexReader(indexPath);

    public string Name => "OPTK-mmap";
    public bool IsAvailable => true;
    public QueryVectorSpace QuerySpace => QueryVectorSpace.OpticCompact112;

    /// <summary>The OPTK index is mmap-loaded in the constructor, so it serves queries
    /// immediately — no host warmup gating (avoids the cold-start "Service not initialized" race).</summary>
    public bool RequiresWarmup => false;

    public VoicingSearchPerformance Performance => new(
        TimeSpan.FromMilliseconds(20),
        MemoryUsageMb: 0,          // mmap — OS handles paging
        RequiresGpu: false,
        RequiresNetwork: false);

    /// <summary>No-op: the OPTK index is pre-built on disk.</summary>
    public Task InitializeAsync(IEnumerable<VoicingEmbedding> voicings) => Task.CompletedTask;

    public Task<List<VoicingSearchResult>> SemanticSearchAsync(
        double[] queryEmbedding,
        int limit = 10,
        CancellationToken cancellationToken = default)
        => Task.Run(() => SearchInternal(queryEmbedding, limit, instrumentFilter: null, query: "semantic search", cancellationToken), cancellationToken);

    public Task<List<VoicingSearchResult>> HybridSearchAsync(
        double[] queryEmbedding,
        VoicingSearchFilters filters,
        int limit = 10,
        CancellationToken cancellationToken = default)
        => Task.Run(() =>
        {
            // Filters that can route to per-instrument slices use the mmap instrument index;
            // other filters are applied post-hoc against a larger candidate pool.
            string? instrument = filters.VoicingType?.ToLowerInvariant() switch
            {
                "guitar" or "bass" or "ukulele" => filters.VoicingType.ToLowerInvariant(),
                _ => null
            };
            var pool = SearchInternal(queryEmbedding, HybridPoolSize(limit, filters), instrument, "hybrid search", cancellationToken);
            // Index-bound metadata filters (ApplyFilters) + the shared comfort seam. Comfort is the one
            // rich filter OPTK *can* honor without a reindex — it only needs the diagram, which the index
            // carries. The ~30 metadata filters it can't back are surfaced via UnsupportedPopulatedFilters
            // (telemetry `dropped`) rather than silently ignored. See ADR-0002.
            // Voicings of the same pitch-class set score the same; order those by playability.
            var filtered = ApplyFilters(pool, filters)
                .Where(r => VoicingComfortFilter.Matches(r.Document.Diagram, filters));
            return VoicingPlayabilityRanking.Rank(filtered, VoicingShapeFilter.ChordTones(filters.ChordName))
                .Take(limit)
                .ToList();
        }, cancellationToken);

    /// <summary>
    ///     Candidate pool scanned before the post-hoc filters. A chord-name filter gets a deep pool:
    ///     the vector ranks the requested chord's supersets and neighbours first (on the 2026-04-19
    ///     index the first voicing named G for "open G major chord" ranks 105, E7#9 ranks 306), so a
    ///     100-voicing pool left the filter nothing to keep.
    /// </summary>
    internal static int HybridPoolSize(int limit, VoicingSearchFilters filters) =>
        filters.ChordName is { Length: > 0 }
            ? Math.Max(limit * 10, ChordNamePoolSize)
            : Math.Max(limit * 10, 100);

    private const int ChordNamePoolSize = 4096;

    public Task<List<VoicingSearchResult>> FindSimilarVoicingsAsync(
        string voicingId,
        int limit = 10,
        CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;
        // OPTK metadata is keyed by index, not voicing id; until the index grows a reverse lookup,
        // this returns empty rather than throwing so the chatbot path degrades silently.
        // Emit a one-shot trace so operators notice the feature is not wired rather than
        // silently diagnosing empty result sets.
        if (Interlocked.Exchange(ref _findSimilarWarned, 1) == 0)
        {
            System.Diagnostics.Trace.TraceWarning(
                "OptickSearchStrategy.FindSimilarVoicingsAsync is not implemented for OPTK v4 indexes " +
                "(no id→index reverse lookup). Returning empty for voicingId={0}.", voicingId);
        }
        return Task.FromResult(new List<VoicingSearchResult>());
    }

    public VoicingSearchStats GetStats()
    {
        var avg = _totalSearches > 0 ? TimeSpan.FromTicks(_totalSearchTicks / _totalSearches) : TimeSpan.Zero;
        return new VoicingSearchStats(_reader.Count, 0, avg, _totalSearches);
    }

    /// <summary>
    ///     The populated filters OPTK structurally cannot honor — its mmap index carries only diagram,
    ///     inferred quality, instrument, and MIDI notes (ADR-0002). It honors: <c>ChordName</c>,
    ///     <c>MinMidiPitch</c>/<c>MaxMidiPitch</c>, <c>VoicingType</c> <i>only</i> as an instrument route
    ///     (guitar/bass/ukulele), and the diagram-derived comfort filters
    ///     (<c>MinComfortScore</c>/<c>MustBeErgonomic</c>/<c>HandSize</c>). Everything else, if populated,
    ///     is dropped — listed here so the caller-side telemetry can record it instead of dropping silently.
    ///     (<c>SymbolicBitIndices</c> is a ranking signal, not a filter, so it is out of scope.)
    /// </summary>
    public IReadOnlyList<string> UnsupportedPopulatedFilters(VoicingSearchFilters f) =>
        ComputeUnsupportedFilters(f);

    /// <summary>
    ///     Pure (index-independent) drop-list logic, factored out so it is unit-testable without an
    ///     on-disk OPTK index. See <see cref="UnsupportedPopulatedFilters"/>.
    /// </summary>
    internal static IReadOnlyList<string> ComputeUnsupportedFilters(VoicingSearchFilters f)
    {
        var dropped = new List<string>();

        // VoicingType is honored ONLY as an instrument route; any other value (drop2, shell, …) is dropped.
        if (f.VoicingType is { Length: > 0 } vt &&
            vt.ToLowerInvariant() is not ("guitar" or "bass" or "ukulele"))
        {
            dropped.Add(nameof(f.VoicingType));
        }

        if (f.Difficulty is not null) dropped.Add(nameof(f.Difficulty));
        if (f.Position is not null) dropped.Add(nameof(f.Position));
        if (f.ModeName is not null) dropped.Add(nameof(f.ModeName));
        if (f.Tags is { Length: > 0 } tags && !tags.All(VoicingShapeFilter.Supports)) dropped.Add(nameof(f.Tags));
        if (f.MinFret.HasValue) dropped.Add(nameof(f.MinFret));
        if (f.MaxFret.HasValue) dropped.Add(nameof(f.MaxFret));
        if (f.RequireBarreChord.HasValue) dropped.Add(nameof(f.RequireBarreChord));
        if (f.MaxFingerStretch.HasValue) dropped.Add(nameof(f.MaxFingerStretch));
        if (f.IsOpenVoicing.HasValue) dropped.Add(nameof(f.IsOpenVoicing));
        if (f.IsRootless.HasValue) dropped.Add(nameof(f.IsRootless));
        if (f.DropVoicing is { Length: > 0 }) dropped.Add(nameof(f.DropVoicing));
        if (f.CagedShape is { Length: > 0 }) dropped.Add(nameof(f.CagedShape));
        if (f.StackingType is not null) dropped.Add(nameof(f.StackingType));
        if (f.IsSlashChord.HasValue) dropped.Add(nameof(f.IsSlashChord));
        if (f.FingerCount.HasValue) dropped.Add(nameof(f.FingerCount));
        if (f.SetClassId is not null) dropped.Add(nameof(f.SetClassId));
        if (f.RahnPrimeForm is not null) dropped.Add(nameof(f.RahnPrimeForm));
        if (f.HarmonicFunction is not null) dropped.Add(nameof(f.HarmonicFunction));
        if (f.IsNaturallyOccurring.HasValue) dropped.Add(nameof(f.IsNaturallyOccurring));
        if (f.HasGuideTones.HasValue) dropped.Add(nameof(f.HasGuideTones));
        if (f.Inversion.HasValue) dropped.Add(nameof(f.Inversion));
        if (f.MinConsonance.HasValue) dropped.Add(nameof(f.MinConsonance));
        if (f.MinBrightness.HasValue) dropped.Add(nameof(f.MinBrightness));
        if (f.MaxBrightness.HasValue) dropped.Add(nameof(f.MaxBrightness));
        if (f.OmittedTones is { Length: > 0 }) dropped.Add(nameof(f.OmittedTones));
        if (f.TopPitchClass.HasValue) dropped.Add(nameof(f.TopPitchClass));
        if (f.TexturalDescriptionContains is not null) dropped.Add(nameof(f.TexturalDescriptionContains));
        if (f.DoubledTonesContain is { Length: > 0 }) dropped.Add(nameof(f.DoubledTonesContain));
        if (f.AlternateNameMatch is not null) dropped.Add(nameof(f.AlternateNameMatch));

        return dropped;
    }

    public void Dispose() => _reader.Dispose();

    // ─── internals ─────────────────────────────────────────────────────────

    private List<VoicingSearchResult> SearchInternal(
        double[] queryEmbedding,
        int limit,
        string? instrumentFilter,
        string query,
        CancellationToken cancellationToken)
    {
        if (queryEmbedding.Length != OptickIndexReader.Dimension)
            throw new ArgumentException(
                $"OPTK query must be {OptickIndexReader.Dimension}-dim, got {queryEmbedding.Length}.",
                nameof(queryEmbedding));

        cancellationToken.ThrowIfCancellationRequested();
        var sw = Stopwatch.StartNew();

        // Convert to float32 once; the on-disk index is f32 so mixing precisions is wasteful.
        var q = new float[queryEmbedding.Length];
        for (var i = 0; i < queryEmbedding.Length; i++) q[i] = (float)queryEmbedding[i];

        var (start, count) = _reader.GetInstrumentRange(instrumentFilter);

        // Parallel partitioned scan — each partition keeps a local top-K heap; merged at end.
        // Pre-sizing at (limit + 1) avoids amortized heap-grow allocations during enqueue.
        // ParallelOptions.CancellationToken lets the caller tear down mid-scan.
        //
        // Priority is (score, -idx): min-heap root holds the WORST candidate (lowest score,
        // or tied-score with highest index). Replacement condition `score > worstScore OR
        // (score == worst AND idx < worstIdx)` — i.e. prefer lower indices on ties. Without
        // this, post-v4-pp queries like "Cmaj7" where MANY voicings have IDENTICAL PC-set
        // (and thus identical STRUCTURE+MODAL scores) produce nondeterministic top-K because
        // candidate selection depends on partition-scan order under Parallel.For.
        var parallelOpts = new ParallelOptions { CancellationToken = cancellationToken };
        var partitionHeaps = new ConcurrentBag<PriorityQueue<long, (float Score, long NegIdx)>>();
        Parallel.For(
            fromInclusive: 0L,
            toExclusive: count,
            parallelOptions: parallelOpts,
            localInit: () => new PriorityQueue<long, (float, long)>(limit + 1),
            body: (offset, loopState, heap) =>
            {
                _ = loopState;
                var idx = start + offset;
                var score = TensorPrimitives.Dot(q.AsSpan(), _reader.GetVector(idx));
                var priority = (score, -idx);
                if (heap.Count < limit)
                {
                    heap.Enqueue(idx, priority);
                }
                else if (heap.TryPeek(out _, out var worst)
                         && ValueTuple.Create(score, -idx).CompareTo(worst) > 0)
                {
                    heap.Dequeue();
                    heap.Enqueue(idx, priority);
                }
                return heap;
            },
            localFinally: heap => partitionHeaps.Add(heap));

        // Merge partition heaps under the same composite-priority comparison.
        var merged = new PriorityQueue<long, (float Score, long NegIdx)>(limit + 1);
        foreach (var heap in partitionHeaps)
        {
            while (heap.TryDequeue(out var idx, out var priority))
            {
                if (merged.Count < limit)
                {
                    merged.Enqueue(idx, priority);
                }
                else if (merged.TryPeek(out _, out var worst) && priority.CompareTo(worst) > 0)
                {
                    merged.Dequeue();
                    merged.Enqueue(idx, priority);
                }
            }
        }

        // Drain, then stable-sort by (score desc, index asc) for deterministic output
        // ordering — matches the priority-selection semantics above.
        var buffer = new List<(long Index, float Score)>(merged.Count);
        while (merged.TryDequeue(out var idx, out var priority)) buffer.Add((idx, priority.Score));
        buffer.Sort((a, b) =>
        {
            var byScore = b.Score.CompareTo(a.Score);
            return byScore != 0 ? byScore : a.Index.CompareTo(b.Index);
        });

        var results = new List<VoicingSearchResult>(buffer.Count);
        foreach (var (idx, score) in buffer)
        {
            var meta = _reader.GetMetadata(idx);
            results.Add(MapToSearchResult(idx, meta, score, query));
        }

        sw.Stop();
        Interlocked.Increment(ref _totalSearches);
        Interlocked.Add(ref _totalSearchTicks, sw.Elapsed.Ticks);

        return results;
    }

    private static VoicingSearchResult MapToSearchResult(long idx, OptickMetadata meta, double score, string query)
    {
        var pitchClasses = meta.MidiNotes.Length > 0
            ? meta.MidiNotes.Select(n => ((n % 12) + 12) % 12).Distinct().OrderBy(p => p).ToArray()
            : [];

        var document = new ChordVoicingRagDocument
        {
            SearchableText = meta.Diagram,
            ChordName = meta.QualityInferred ?? "Unknown",
            VoicingType = meta.Instrument,
            Diagram = meta.Diagram,
            MidiNotes = meta.MidiNotes,
            PitchClasses = pitchClasses,
            PitchClassSet = "{" + string.Join(",", pitchClasses) + "}",
            SemanticTags = [],
            PossibleKeys = [],
            PrimeFormId = "",
            PitchClassSetId = "",
            TranslationOffset = 0,
            AnalysisEngine = nameof(OptickSearchStrategy),
            AnalysisVersion = "optk-v4",
            Jobs = [],
            TuningId = "Standard",
            YamlAnalysis = "",
            IntervalClassVector = "",
            DifficultyScore = 1.0,
        };

        return new VoicingSearchResult(document, score, query);
    }

    internal static IEnumerable<VoicingSearchResult> ApplyFilters(
        IEnumerable<VoicingSearchResult> pool,
        VoicingSearchFilters filters)
    {
        // filters.ChordName is a chord symbol ("Cmaj7", "F#m7", "C", optionally "/E");
        // d.ChordName is the index's QualityInferred, a full chord name that may carry a
        // voicing tag and a bass ("Cmaj7(shell)/B", "Am/C", "C + E (Major 3rd)"). Compare
        // root pitch class and quality exactly: a substring test let "Am7" accept
        // "Gbm7(shell)/A" and the empty quality of "C" accept any name with a C bass.
        // Inversions and shells of the requested chord match; a slash bass in the filter
        // additionally requires that lowest note.
        var filterChord = filters.ChordName is { Length: > 0 } cn ? ParseChordName(cn) : null;

        // The stored name is inferred and can be wrong: rows named "Cmaj7(shell)" hold a D. The
        // requested chord's tones, checked against each row's MIDI notes, keep only voicings of it.
        var chordTones = VoicingShapeFilter.ChordTones(filters.ChordName);

        foreach (var r in pool)
        {
            var d = r.Document;
            if (filterChord is { } fc)
            {
                if (ParseChordName(d.ChordName) is not { } docChord) continue;
                if (docChord.RootPitchClass != fc.RootPitchClass) continue;
                if (!string.Equals(docChord.Quality, fc.Quality, StringComparison.Ordinal)) continue;
                if (fc.BassPitchClass is int bass
                    && (d.MidiNotes.Length == 0 || ((d.MidiNotes.Min() % 12) + 12) % 12 != bass)) continue;
            }
            if (filters.MinMidiPitch is int lo && d.MidiNotes.Length > 0 && d.MidiNotes.Min() < lo) continue;
            if (filters.MaxMidiPitch is int hi && d.MidiNotes.Length > 0 && d.MidiNotes.Max() > hi) continue;
            if (!VoicingShapeFilter.Matches(d.Diagram, d.MidiNotes, chordTones, filters.Tags)) continue;
            yield return r;
        }
    }

    /// <summary>
    /// Parses a chord symbol or index chord name into root pitch class, normalized quality
    /// (text between the root and any <c>(tag)</c> or <c>/bass</c>, with common aliases folded:
    /// <c>M7</c>/<c>Δ7</c> → <c>maj7</c>, <c>min</c>/<c>-</c> → <c>m</c>, <c>maj</c>/<c>M</c> → major triad)
    /// and optional slash-bass pitch class. Returns null when the text doesn't start with a note name.
    /// </summary>
    internal static (int RootPitchClass, string Quality, int? BassPitchClass)? ParseChordName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;

        var (root, rest) = ParseChordSymbol(name.Trim());
        if (root is not int rootPc || rest is null) return null;

        int? bassPc = null;
        var slash = rest.IndexOf('/');
        if (slash >= 0)
        {
            var (bass, bassRest) = ParseChordSymbol(rest[(slash + 1)..].Trim());
            bassPc = bass is not null && string.IsNullOrEmpty(bassRest) ? bass : null;
            rest = rest[..slash];
        }

        var paren = rest.IndexOf('(');
        if (paren >= 0) rest = rest[..paren];

        return (rootPc, NormalizeQuality(rest.Trim()), bassPc);
    }

    /// <summary>
    /// True when a stored chord name (for example <c>"Am7/G"</c> or <c>"Cmaj7(shell)"</c>) names the
    /// same root and quality as the requested symbol, ignoring any slash bass on either side:
    /// inversions and shell voicings of the chord match; dyads, other roots and other qualities
    /// do not. The search filter additionally honours a slash bass in the request.
    /// </summary>
    internal static bool MatchesChordSymbol(string? storedName, string symbol) =>
        ParseChordName(symbol) is { } wanted
        && ParseChordName(storedName) is { } stored
        && stored.RootPitchClass == wanted.RootPitchClass
        && string.Equals(stored.Quality, wanted.Quality, StringComparison.Ordinal);

    private static string NormalizeQuality(string quality)
    {
        // "maj"/"min" in any case ("Maj7", "Min7") before the case-sensitive "M" (major) and "m" (minor)
        if (quality.StartsWith("maj", StringComparison.OrdinalIgnoreCase)) quality = quality.Length == 3 ? string.Empty : "maj" + quality[3..];
        else if (quality.StartsWith("min", StringComparison.OrdinalIgnoreCase)) quality = "m" + quality[3..];
        else if (quality.StartsWith("Δ", StringComparison.Ordinal)) quality = "maj" + quality[1..];
        else if (quality.StartsWith("M", StringComparison.Ordinal)) quality = quality.Length == 1 ? string.Empty : "maj" + quality[1..];
        else if (quality.StartsWith('-')) quality = "m" + quality[1..];
        return quality;
    }

    /// <summary>
    /// Splits a chord symbol like <c>"Cmaj7"</c> / <c>"F#m7"</c> /
    /// <c>"Bbmaj9"</c> into (root pitch class, quality fragment).
    /// Returns nulls when the input doesn't start with a note letter.
    /// </summary>
    /// <remarks>
    /// Anything after the optional accidental is returned as the quality
    /// fragment; <see cref="ParseChordName"/> trims tags and bass from it.
    /// </remarks>
    private static (int? RootPitchClass, string? Quality) ParseChordSymbol(string symbol)
    {
        if (string.IsNullOrEmpty(symbol)) return (null, null);

        var noteIndex = char.ToUpperInvariant(symbol[0]) switch
        {
            'C' => 0, 'D' => 2, 'E' => 4, 'F' => 5, 'G' => 7, 'A' => 9, 'B' => 11,
            _   => -1,
        };
        if (noteIndex < 0) return (null, null);

        var i = 1;
        if (i < symbol.Length)
        {
            switch (symbol[i])
            {
                case '#': noteIndex = (noteIndex + 1) % 12; i++; break;
                case 'b': noteIndex = (noteIndex + 11) % 12; i++; break;
            }
        }

        var quality = i < symbol.Length ? symbol[i..] : string.Empty;
        return (noteIndex, quality);
    }
}
