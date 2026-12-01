namespace GA.Business.ML.Agents;

using System.Diagnostics;
using System.Text;
using GA.Business.ML.Notation;
using GA.Business.ML.Search;
using Microsoft.Extensions.AI;

/// <summary>
///     Agent specialized in retrieving guitar chord voicings by musical structure.
///     Owns the full OPTIC-K pipeline: the composite extractor parses chord/mode/tags from
///     the query, <see cref="MusicalQueryEncoder"/> composes a compact vector (124 dims for OPTIC-K v1.8) in the
///     same semantic space as the on-disk corpus, and the injected search service runs the
///     dot-product scan via <see cref="OptickSearchStrategy"/>.
///     <para>
///         Unlike the other domain agents that reason primarily via LLM, this agent's value
///         is *retrieval grounding*: it returns a structured list of voicings with diagrams
///         and scores that downstream agents (or a final chat-composition step) can cite.
///     </para>
/// </summary>
public sealed class VoicingAgent(
    IChatClient chatClient,
    ILogger<VoicingAgent> logger,
    EnhancedVoicingSearchService voicingSearch,
    IMusicalQueryExtractor extractor,
    MusicalQueryEncoder encoder)
    : GuitarAlchemistAgentBase(chatClient, logger)
{
    public override string AgentId => AgentIds.Voicing;
    public override string Name => "Voicing Agent";

    // The answer comes from the OPTIC-K search (or a CAGED template), and the agent declines
    // when nothing matches: a streamed turn must run ProcessAsync, not stream the model.
    public override bool StreamsModelAnswer => false;

    public override string Description =>
        "Finds playable guitar chord voicings matching a named chord, mode, or style. " +
        "Returns specific fingerings with diagrams (e.g. x-3-2-0-1-0) ranked by musical " +
        "similarity over partition-weighted OPTIC-K geometry, not text embeddings. " +
        "Use for queries like 'Cmaj7 drop2 jazz', 'F# Lydian shapes', 'rootless Dm7'.";

    public override IReadOnlyList<string> Capabilities =>
    [
        "Voicing retrieval by chord",
        "Voicing retrieval by mode/scale",
        "Voicing retrieval by style tag (jazz, blues, rock)",
        "Voicing retrieval by technique tag (drop2, drop3, shell, rootless, quartal, barre)",
        "Per-instrument filtering (guitar, bass, ukulele)",
    ];

    public override async Task<AgentResponse> ProcessAsync(
        AgentRequest request,
        CancellationToken cancellationToken = default)
    {
        Logger.LogInformation("VoicingAgent processing: {Query}", request.Query);

        // "C major in the A shape": the index cannot filter by CAGED shape on the production
        // OPTIC-K path, so spell the shape from its template instead of searching.
        if (CagedShapeVoicing.TryCreate(request.Query) is { } caged)
        {
            return new AgentResponse
            {
                AgentId = AgentId,
                Result = CagedShapeVoicing.Describe(caged),
                Confidence = 1.0f,
                Evidence = [$"{caged.ChordName} · {caged.Shape} shape · {caged.Diagram} (CAGED template, checked against the triad's pitch classes)"],
                Assumptions = ["Standard tuning (E A D G B E)."],
                Data = new { caged = new { chord = caged.ChordName, shape = caged.Shape.ToString(), diagram = caged.Diagram } }
            };
        }

        // Extract intent deterministically when possible; LLM fallback kicks in only for
        // fuzzy queries (composite extractor decides internally).
        var structured = await extractor.ExtractAsync(request.Query, cancellationToken);

        var namesMusic = structured.ChordSymbol is not null
                         || (structured.PitchClasses is { Length: > 0 })
                         || structured.ModeName is not null;
        var hasIntent = namesMusic || (structured.Tags is { Count: > 0 });

        // No chord, mode or tag to search by — often a follow-up whose referent is in the
        // conversation ("Which chord does it fit best?"). Decline so the next agent, which
        // reads the history, answers instead of this help text. A follow-up that carries only
        // a tag declines too: its referent is in the conversation, which this agent does not
        // read. "Show me an easy way to play it on guitar." after a D7 question searched the
        // "open" tag alone and returned augmented hexachords; taking the previous turn's chord
        // instead read "B" out of "tuned B E A D G B E" (2026-11-19).
        if (!hasIntent || (!namesMusic && request.ConversationHistory is { Count: > 0 }))
        {
            return AgentResponse.Decline(
                AgentId,
                "I couldn't find a chord name, mode, or style tag in your request. " +
                "Try naming a chord (e.g. 'Cmaj7'), a mode ('F# Lydian'), or a technique " +
                "('drop2', 'shell', 'rootless').");
        }

        var limit = request.Metadata is { } md
                    && md.TryGetValue("limit", out var limitRaw)
                    && limitRaw is int i && i > 0
            ? Math.Min(i, 50)
            : 10;

        var queryVector = encoder.Encode(structured);
        var filters = BuildSearchFilters(structured);

        Task<double[]> Generator(string _) => Task.FromResult(queryVector);
        var searchSw = Stopwatch.StartNew();
        var results = await voicingSearch.SearchAsync(
            request.Query, Generator, limit, filters, cancellationToken);

        // Geometric fallback. The OPTK index is ranked by pitch-class geometry, but a hard
        // ChordName filter rejects voicings the corpus never labelled with this exact symbol
        // (e.g. "G7b13", "Amaj7#5", "Galt") even when pc-matching voicings plainly exist. The
        // query vector already encodes the chord's pitch classes, so when the name-filtered
        // search finds nothing, retry on geometry alone — keeping the instrument/mode/tag
        // filters — so ANY valid chord grounds in real voicings instead of dropping to the LLM.
        // (Safe to retry: this is the dimension-clean OPTK strategy; on the old CPU strategy a
        // retry returned score-0.000 garbage, which is why an earlier attempt was reverted.)
        if (results.Count == 0 && filters is { ChordName: not null })
        {
            results = await voicingSearch.SearchAsync(
                request.Query, Generator, limit, filters with { ChordName = null }, cancellationToken);
        }
        searchSw.Stop();

        // One telemetry record per voicing query — the rich-filter chatbot path, previously
        // untelemetered. `dropped` records which requested filters the active strategy could not
        // honor (e.g. ModeName/Tags on the index-bound OPTK production path), the evidence that
        // scopes the index-enrichment reindex (ADR-0002). It reflects the ORIGINAL filters the user
        // asked for, not the geometric-fallback retry. Logged before the empty-result early return
        // so zero-result queries — the highest-value signal — are captured too.
        VoicingTelemetryLog.Append(new VoicingTelemetryRecord
        {
            Timestamp = DateTime.UtcNow.ToString("o"),
            Source = "chatbot",
            Query = request.Query,
            Chord = structured.ChordSymbol,
            Mode = structured.ModeName,
            Tags = structured.Tags,
            ResultCount = results.Count,
            TopScore = results.Count > 0 ? Math.Round(results[0].Score, 4) : null,
            InstrumentFilter = structured.Instrument,
            LatencyMs = searchSw.Elapsed.TotalMilliseconds,
            Dropped = filters is not null
                      && voicingSearch.UnsupportedPopulatedFilters(filters) is { Count: > 0 } drop
                ? drop
                : null,
        });

        if (results.Count == 0)
        {
            return new AgentResponse
            {
                AgentId = AgentId,
                Result = "The OPTIC-K index returned no matches for this query.",
                Confidence = 0.3f,
                Evidence = [],
                Assumptions = ["Corpus does not contain voicings matching this musical profile."],
                Data = new { interpreted = structured }
            };
        }

        // Every result scoring 0 means nothing musical matched: the query named no chord, mode
        // or known voicing tag ("finger vibrato", "CAGED system") and the index returned
        // arbitrary voicings. Decline so the request reaches another handler.
        if (results.All(r => r.Score <= 0.0))
        {
            return new AgentResponse
            {
                Declined = true,
                AgentId = AgentId,
                Result = "No voicing in the OPTIC-K index matches this query musically.",
                Confidence = 0.0f,
                Evidence = [],
                Assumptions = ["Every search result scored 0."],
                Data = new { interpreted = structured }
            };
        }

        var evidence = results
            .Take(Math.Min(results.Count, 5))
            .Select(r => $"{r.Document.ChordName ?? "?"} · {PlayableNotationFormatter.ToChartOrder(r.Document.Diagram)} · score={r.Score:F4}")
            .ToList();

        var sb = new StringBuilder();
        sb.AppendLine($"Found {results.Count} voicing{(results.Count == 1 ? "" : "s")} " +
                       $"matching {DescribeIntent(structured)}:");
        sb.AppendLine();
        foreach (var r in results)
        {
            AppendResultLine(sb, r.Document.ChordName, r.Document.Diagram, r.Document.VoicingType, r.Score);
        }

        // Top-score proxy for confidence. Partition-weighted cosine maxes around 1.0 for a
        // true musical match; 0.5+ is a strong hit on STRUCTURE alone.
        var confidence = (float)Math.Clamp(results[0].Score, 0.0, 1.0);

        return new AgentResponse
        {
            AgentId = AgentId,
            Result = sb.ToString(),
            Confidence = confidence,
            Evidence = evidence,
            Assumptions = [],
            Data = new
            {
                interpreted = structured,
                results = results.Select(r => new
                {
                    diagram = r.Document.Diagram,
                    chordName = r.Document.ChordName,
                    instrument = r.Document.VoicingType,
                    midiNotes = r.Document.MidiNotes,
                    pitchClasses = r.Document.PitchClasses,
                    score = r.Score
                }).ToList()
            }
        };
    }

    /// <summary>
    ///     One markdown bullet per search result, followed by its VexTab fence. Index diagrams
    ///     follow <c>Voicing.Diagram</c> order (string 1 = high E first), so the bullet shows the
    ///     diagram in chart order (<see cref="PlayableNotationFormatter.ToChartOrder"/>) and the fence
    ///     is built with <see cref="DiagramStringOrder.HighToLow"/>; the chat host's generic
    ///     augmentation (which assumes the guitarist's low-E-first order) then sees the fence
    ///     and leaves the line alone instead of rendering a mirrored tab.
    /// </summary>
    internal static void AppendResultLine(StringBuilder sb, string? chordName, string diagram, string? voicingType, double score)
    {
        sb.AppendLine($"- **{chordName ?? "Voicing"}** `{PlayableNotationFormatter.ToChartOrder(diagram)}` " +
                      $"({voicingType ?? "guitar"}, score {score:F3})");
        if (PlayableNotationFormatter.TryFormatChordDiagramAsVexTab(diagram, DiagramStringOrder.HighToLow) is { } notation)
        {
            sb.AppendLine("```vextab");
            sb.AppendLine(notation);
            sb.AppendLine("```");
        }
    }

    private static string DescribeIntent(StructuredQuery q)
    {
        var parts = new List<string>();
        if (q.ChordSymbol is not null) parts.Add($"chord {q.ChordSymbol}");
        if (q.ModeName is not null) parts.Add($"mode {q.ModeName}");
        if (q.Tags is { Count: > 0 }) parts.Add($"tags [{string.Join(", ", q.Tags)}]");
        return parts.Count == 0 ? "your query" : string.Join(" + ", parts);
    }

    internal const string DefaultInstrument = "guitar";

    internal static VoicingSearchFilters? BuildSearchFilters(StructuredQuery q)
    {
        var hasFilter = q.ChordSymbol is not null
                        || q.ModeName is not null
                        || q.Instrument is not null
                        || q.Tags is { Count: > 0 };

        if (!hasFilter)
        {
            return null;
        }

        // Guitar unless the user names another instrument: the index also holds bass and ukulele
        // voicings, and "drop-2 voicings for Cmaj7" ranked 4-string bass shapes first (2026-11-28).
        return new VoicingSearchFilters(
            VoicingType: q.Instrument ?? DefaultInstrument,
            ModeName: q.ModeName,
            Tags: q.Tags is { Count: > 0 } ? [.. q.Tags] : null,
            ChordName: q.ChordSymbol);
    }
}
