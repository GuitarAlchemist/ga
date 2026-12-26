namespace GA.Business.ML.Agents.Skills;

using System.Text;
using System.Text.RegularExpressions;
using GA.Business.Config;
using Microsoft.FSharp.Core;

/// <summary>
/// Domain-backed modes skill — pulls families and modes from
/// <see cref="ModesConfig.GetModalFamilies"/> (which reads <c>Modes.yaml</c>
/// and exposes 31 mode families: Major Scale, Melodic Minor, Harmonic Minor,
/// Harmonic Major, Whole Tone, Diminished, Hungarian Major, Hirajoshi, In Sen,
/// Neapolitan, Bebop, Prometheus, Enigmatic, Double Harmonic, etc.).
/// Zero hardcoded music-theory content — the skill is a thin adapter that
/// classifies the query, calls the domain, and formats the result.
/// </summary>
/// <remarks>
/// <para>
/// This is the PILOT refactor for the Domain-Backed Skills architecture
/// (<c>docs/plans/2026-05-13-skills-domain-backed-refactor-plan.md</c>).
/// Predecessor: 7 hand-written diatonic rows in this same class plus a
/// frozen <c>skills/modes/SKILL.md</c> catalog body. Both were point-in-time
/// snapshots that ignored 24 of 31 mode families already modelled in
/// <c>GA.Business.Config/Modes.yaml</c>.
/// </para>
/// <para>
/// Surfaced live 2026-05-13 when the user asked "what are other famous modes?"
/// and got back only the 7 diatonic ones. This commit closes that gap by
/// querying the domain at request time so the skill's coverage is bounded
/// by the YAML config, not by what the skill author happened to write.
/// </para>
/// </remarks>
[GuitarAlchemist.Registry.GaSkill("Modes", "scale")]
public sealed partial class ModesSkill(ILogger<ModesSkill> logger) : IOrchestratorSkill
{
    public string Name        => "Modes";
    public string Description =>
        "Modes across all configured families: diatonic (Ionian–Locrian), " +
        "melodic minor (incl. Lydian dominant, altered scale), harmonic minor " +
        "(incl. Phrygian dominant, Hungarian minor), harmonic major, symmetric " +
        "(whole-tone, diminished/octatonic, augmented), and folk/world (Hirajoshi, " +
        "In Sen, Prometheus, Enigmatic, etc.). Domain-backed — every answer is " +
        "sourced live from GA.Business.Config.ModesConfig.";

    public IReadOnlyList<string> ExamplePrompts =>
    [
        "What are the modes of the major scale",
        "List the diatonic modes",
        "What are other famous modes",
        "What are the modes of melodic minor",
        "Modes of harmonic minor",
        "What is Lydian dominant",
        "What is Phrygian dominant",
        "What is the altered scale",
        "Tell me about Hungarian minor",
        "What is the whole tone scale",
        "What is the diminished scale",
        "What modes are non-diatonic",
        "Show me all the mode families",
        "What is Hirajoshi",
        // Bare diatonic-mode names without scale-family qualifiers.
        // Without these, "What is dorian" scored below the routing
        // threshold against the longer phrases and fell through to the
        // LLM cascade where it timed out (corpus regression #216,
        // 2026-05-16). Each canonical name needs its own embedding anchor.
        "What is Dorian",
        "What is Phrygian",
        "What is Lydian",
        "What is Mixolydian",
        "What is Aeolian",
        "What is Ionian",
        "What is Locrian",
        // Regional alt-names (Modes.yaml AlternateNames). Without these the
        // semantic router misroutes queries like "Tell me about Hijaz" to
        // fallback even though the alias is plumbed through to ModesSkill.
        "Tell me about Hijaz",
        "What is Maqam Hijaz",
        "What is Freygish",
        "What is Bhairavi",
        "What is the Byzantine scale",
        "What is the Spanish Gypsy scale",
        "What is Ahava Rabbah",
        "What modes have a major 7th",
        "Mixolydian versus Ionian differences",
        "Characteristics of Locrian",
        // A chord follow-up to a mode question; the history overload finds the mode or declines.
        "Which chord does this mode fit best?",
        "What chord goes with this mode?",
        // Atonal-catalog queries (~200 families indexed by ICV)
        "What families have ICV <2 5 4 3 6 1>",
        "What is Forte number 7-29",
        "List symmetric families",
        "List atonal modal families",
        "List unnamed modal families",
        "What are modes of limited transposition",
    ];

    private static readonly Regex ModesPattern =
        new(@"\bmodes?\b|\bscale\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Deterministic fast-path: "what is <bareword>" / "tell me about <bareword>"
    // where the bareword is a known mode / mode-family name. The semantic
    // router used to handle these via embedding similarity, but bare queries
    // like "What is dorian" scored below threshold against ExamplePrompts
    // and fell through to the LLM cascade — which then timed out and
    // produced fallback-direct (corpus regression #216, 2026-05-16).
    public bool CanHandle(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        if (AtonalListingRegex().IsMatch(message) || NamesOneModeOrFamily(message)) return true;
        var match = QuestionLeadInRegex().Match(message);
        if (!match.Success) return false;

        // Strip lead-in + trailing punctuation; treat remainder as a name query.
        var remainder = message
            .Substring(match.Length)
            .Trim()
            .TrimEnd('?', '.', '!')
            .Trim();
        if (remainder.Length == 0 || remainder.Length > 60) return false;

        // Chord/triad in the remainder signals chord-construction intent,
        // not mode intent — route to ChordInfoSkill instead. Without this,
        // "tell me about a major seventh chord" matches the YAML entry
        // "Major Seventh Chord Family" and ModesSkill answers a chord
        // question with a phantom mode family (#220).
        var lowerRemainder = remainder.ToLowerInvariant();
        if (lowerRemainder.Contains("chord", StringComparison.Ordinal) ||
            lowerRemainder.Contains("triad", StringComparison.Ordinal))
        {
            return false;
        }

        // Check known family + mode aliases (case-insensitive). Cheap —
        // ModesConfig is in-memory. Chord/triad families are filtered out
        // because they describe chord *construction*, not modal families.
        var families = GetTonalModalFamilies();
        if (families.Count == 0) return false;
        var lower = remainder.ToLowerInvariant();

        foreach (var family in families)
        {
            foreach (var alias in ExtractNameAliases(family.Name))
                if (lower == alias) return true;
            foreach (var mode in family.Modes)
                foreach (var alias in ExtractNameAliases(mode.Name))
                    if (lower == alias) return true;
        }
        return false;
    }

    /// <summary>
    /// True when the whole message is a question about one mode or family that
    /// <see cref="ExecuteAsync(string, CancellationToken)"/> answers from the catalog: "modes of
    /// melodic minor", "the byzantine modes", "What is the altered scale", "Phrygian dominant".
    /// The name must match an alias exactly. The keyword fallback takes the first skill that
    /// claims a message, so a mode named inside a longer question is left to the later skills.
    /// </summary>
    private static bool NamesOneModeOrFamily(string message)
    {
        var question = ModeQuestionRegex().Match(message);
        if (!question.Success) return false;

        var name = Regex.Replace(question.Groups["name"].Value.ToLowerInvariant(), @"\s+", " ");
        if (!question.Groups["modes"].Success && !question.Groups["scale"].Success)
        {
            // The catalog also names scales after intervals; "a major third" is the interval.
            if (question.Groups["indefinite"].Success || IntervalNameRegex().IsMatch(name)) return false;
            // A single bare word ("Chinese") says too little.
            if (!question.Groups["ask"].Success && !name.Contains(' ')) return false;
        }

        return GetTonalModalFamilies()
            .SelectMany(f => ExtractNameAliases(StripFamilySuffix(f.Name)).Concat(f.Modes.SelectMany(GetAllAliasesForMode)))
            .Any(alias => alias == name || alias == name + " scale");
    }

    [GeneratedRegex(@"^\s*(?:(?<ask>what\s+is|what\s+are|what's|whats|tell\s+me\s+about|describe|explain|list|show\s+me|give\s+me)\s+)?" +
        @"(?:all\s+)?(?:the\s+|(?<indefinite>an?)\s+)?" +
        @"(?:(?<modes>modes)\s+(?:of|in)\s+(?:the\s+)?(?<name>[^?!.,;]{3,60}?)(?:\s+scale)?|(?<name>[^?!.,;]{3,60}?)(?:\s+(?:(?<modes>modes)|(?<scale>scale|mode)))?)\s*[?!.]*\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ModeQuestionRegex();

    [GeneratedRegex(@"^(?:perfect|major|minor)\s+(?:second|third|fourth|fifth|sixth|seventh)$", RegexOptions.CultureInvariant)]
    private static partial Regex IntervalNameRegex();

    // The listings TryAnswerAtonal recognises.
    [GeneratedRegex(@"^\s*(?:list\s+atonal\s+modal|(?:list|show\s+me|what\s+are)\s+(?:the\s+)?(?:symmetric\s+atonal|symmetric|atonal))\s+families\s*[?!.]*\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AtonalListingRegex();

    [GeneratedRegex(@"^\s*(what\s+is|what's|whats|tell\s+me\s+about|describe)\s+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QuestionLeadInRegex();

    [GeneratedRegex(@"\b(differ\w*|compar\w*|contrast\w*|versus|vs|between|or)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ComparisonWordingRegex();

    public Task<AgentResponse> ExecuteAsync(string message, CancellationToken cancellationToken = default)
    {
        var query = (message ?? string.Empty).ToLowerInvariant();

        // Try the atonal-catalog path first when the query mentions
        // atonal-theory vocabulary or matches an ICV / Forte-number
        // pattern. This domain has ~200 families enumerated from
        // PitchClassSet.Items (vs ~31 named tonal families); the user
        // explicitly asked for coverage of "modes" here so atonal lookups
        // get routed to the same skill rather than a sibling.
        var atonalAnswer = TryAnswerAtonal(query, message ?? string.Empty);
        if (atonalAnswer is not null)
            return Task.FromResult(atonalAnswer);

        var families = GetTonalModalFamilies();
        if (families.Count == 0)
        {
            logger.LogWarning("ModesSkill: ModesConfig returned 0 families — falling back to a minimal answer");
            return Task.FromResult(MinimalFallback());
        }

        var asksForFamilyListing = AsksForFamilyListing(query);

        // Classify the query against the domain. Order matters — more
        // specific intents win.

        // 1) Family-listing pattern ("modes of X", "X modes", "the X family")
        //    + a recognised family name. Wins over single-mode match because
        //    "modes of melodic minor" contains "melodic minor" which is BOTH a
        //    mode name and a family-name prefix. Fixed 2026-05-13 after pilot
        //    smoke test showed "modes of melodic minor" returning one mode
        //    instead of seven.
        var familyHit = TryFindFamilyByName(families, query);
        if (familyHit is not null && asksForFamilyListing)
            return Task.FromResult(FormatFamily(familyHit, families.Count));

        // 2) Two or more modes named ("difference between Dorian and Aeolian") →
        //    compare them. Before this, the longest alias won and the answer
        //    described Aeolian alone.
        //    Without comparison wording, a family's first mode named beside another
        //    of its modes is context ("Dorian b2 in melodic minor"), not a second mode.
        var namedModes = FindNamedModes(families, query);
        if (namedModes.Count >= 2 && !ComparisonWordingRegex().IsMatch(query))
        {
            namedModes = namedModes
                .Where(n => n.Mode.Name != n.Family.Modes[0].Name ||
                            !namedModes.Any(o => o.Family.Name == n.Family.Name && o.Mode.Name != n.Mode.Name))
                .ToList();
            if (namedModes.Count == 1)
            {
                var (family, mode) = namedModes[0];
                return Task.FromResult(FormatSingleMode(family, mode, FindRootBefore(message ?? string.Empty, mode)));
            }
        }
        if (namedModes.Count >= 2)
            return Task.FromResult(FormatComparison(namedModes));

        // 3) Specific mode by name (e.g. "what is lydian dominant").
        var modeHit = TryFindModeByName(families, query);
        if (modeHit is var (modeFamily, modeData) && modeFamily is not null && modeData is not null)
            return Task.FromResult(FormatSingleMode(modeFamily, modeData, FindRootBefore(message ?? string.Empty, modeData)));

        // 4) Family name without an explicit listing pattern — interpret as
        //    "tell me about that family" (e.g. "harmonic minor").
        if (familyHit is not null)
            return Task.FromResult(FormatFamily(familyHit, families.Count));

        // 5) "Other / more / non-diatonic / all" → cross-family summary.
        if (AsksForBroadOverview(query))
            return Task.FromResult(FormatAllFamilies(families));

        // A message that names no mode or family and does not ask about modes is not a
        // modes request (e.g. "Which chord does it fit best?" routed with the previous turn):
        // decline so an agent with the conversation answers it.
        if (!query.Contains("mode", StringComparison.Ordinal) && !query.Contains("modal", StringComparison.Ordinal))
            return Task.FromResult(NotAModesRequest());

        // 6) Default → diatonic family. Same behaviour as the legacy
        //    "what are the modes of the major scale" answer.
        var diatonic = families.FirstOrDefault(f =>
            f.Name.Contains("Major Scale", StringComparison.OrdinalIgnoreCase));
        if (diatonic is not null)
            return Task.FromResult(FormatFamily(diatonic, families.Count));

        // Last resort.
        return Task.FromResult(FormatAllFamilies(families));
    }

    /// <summary>
    /// A chord question that names no mode ("Which chord does it fit best?") is about the mode
    /// the user's latest earlier turn named, and gets that mode's tonic seventh chord. With no
    /// such turn the skill declines, so the question goes to the agents instead of getting the
    /// default list of diatonic modes.
    /// </summary>
    public Task<AgentResponse> ExecuteAsync(
        string message,
        IReadOnlyList<ChatHistoryTurn> history,
        CancellationToken cancellationToken = default)
    {
        var query = (message ?? string.Empty).ToLowerInvariant();
        var families = GetTonalModalFamilies();
        if (families.Count == 0
            || !query.Contains("chord", StringComparison.Ordinal)
            || FindNamedModes(families, query).Count > 0
            || TryFindFamilyByName(families, query) is not null)
        {
            return ExecuteAsync(message ?? string.Empty, cancellationToken);
        }

        for (var i = history.Count - 1; i >= 0; i--)
        {
            if (!history[i].Role.Equals("user", StringComparison.OrdinalIgnoreCase)) continue;
            var named = FindNamedModes(families, history[i].Content.ToLowerInvariant());
            if (named.Count != 1) continue;

            var (_, mode) = named[0];
            // A tonic named in the follow-up ("with this mode in E") wins over the earlier one;
            // two or more note names leave the tonic unclear, so the agents answer.
            var asked = Regex.Matches(message ?? string.Empty, @"(?<![\p{L}\p{N}#])[A-G][#b]?(?![\p{L}\p{N}#])")
                .Select(m => m.Value).Distinct(StringComparer.Ordinal).ToList();
            if (asked.Count > 1) break;
            var root = asked.Count == 1 ? asked[0] : FindRootBefore(history[i].Content, mode);
            if (TonicSeventhChord(mode.Notes, root is null ? null : TransposeNotes(mode.Notes, root)) is not { } chord)
                break;
            return Task.FromResult(new AgentResponse
            {
                AgentId    = AgentIds.Theory,
                Result     = $"{root ?? "C"} {mode.Name} fits `{chord.Symbol}` (`{chord.Notes}`), the seventh chord on its tonic, " +
                             "built on degrees 1, 3, 5 and 7: every chord tone is in the mode.",
                Confidence = 1.0f,
                Evidence   =
                [
                    "Source: ModesConfig.GetModalFamilies()",
                    $"Mode from the earlier user turn: {mode.Name}",
                ],
            });
        }

        return Task.FromResult(new AgentResponse
        {
            Declined   = true,
            AgentId    = AgentIds.Theory,
            Result     = "Name the mode, e.g. \"which chord does Mixolydian fit?\"",
            Confidence = 0.1f,
        });
    }

    private static readonly string[] FamilyListingMarkers =
    [
        "modes of",
        "modes in",
        " modes",       // matches "harmonic minor modes", "melodic minor modes"
        "scale modes",
        "scale family",
        "mode family",
    ];

    private static bool AsksForFamilyListing(string lowerQuery)
    {
        foreach (var marker in FamilyListingMarkers)
            if (lowerQuery.Contains(marker)) return true;
        return false;
    }

    // ── Query classification ─────────────────────────────────────────────────

    private static (ModesConfig.ModalFamilyInfo? Family, ModesConfig.ModeData? Mode) TryFindModeByName(
        IReadOnlyList<ModesConfig.ModalFamilyInfo> families,
        string lowerQuery)
    {
        // Build a flat (alias, family, mode) list so we can search across both
        // the canonical name and any alt-names extracted from parens. Then
        // longest-alias-wins so "Phrygian Dominant" beats "Phrygian" and
        // "Double Harmonic (Byzantine)" can match a bare "byzantine" query.
        // Surfaced 2026-05-13 pilot smoke test: queries for "Byzantine" hit
        // the default branch because the canonical mode name is "Double
        // Harmonic (Byzantine)" and substring lookup couldn't see the
        // parenthesised alt.
        var aliasedModes = families
            .SelectMany(f => f.Modes
                .SelectMany(m => GetAllAliasesForMode(m).Select(a => (Alias: a, Family: f, Mode: m))))
            .OrderByDescending(t => t.Alias.Length)
            .ToList();

        foreach (var (alias, family, mode) in aliasedModes)
        {
            if (string.IsNullOrWhiteSpace(alias)) continue;
            if (lowerQuery.Contains(alias))
                return (family, mode);
        }
        return (null, null);
    }

    /// <summary>
    /// Every distinct mode named in the query, in query order. Aliases are matched
    /// longest first on word boundaries and their span is blanked, so the "lydian"
    /// inside "lydian dominant" or "mixolydian" is not counted as a second mode.
    /// </summary>
    private static List<(ModesConfig.ModalFamilyInfo Family, ModesConfig.ModeData Mode)> FindNamedModes(
        IReadOnlyList<ModesConfig.ModalFamilyInfo> families,
        string lowerQuery)
    {
        var aliasedModes = families
            .SelectMany(f => f.Modes
                .SelectMany(m => GetAllAliasesForMode(m).Select(a => (Alias: a, Family: f, Mode: m))))
            .Where(t => !string.IsNullOrWhiteSpace(t.Alias))
            .OrderByDescending(t => t.Alias.Length);

        var remaining = lowerQuery.ToCharArray();
        var found = new List<(int Position, ModesConfig.ModalFamilyInfo Family, ModesConfig.ModeData Mode)>();
        foreach (var (alias, family, mode) in aliasedModes)
        {
            var hit = Regex.Match(new string(remaining), $@"(?<![\p{{L}}\p{{N}}#]){Regex.Escape(alias)}(?![\p{{L}}\p{{N}}#])");
            if (!hit.Success) continue;
            for (var i = hit.Index; i < hit.Index + hit.Length; i++) remaining[i] = ' ';
            if (found.All(f => f.Mode.Name != mode.Name || f.Family.Name != family.Name))
                found.Add((hit.Index, family, mode));
        }
        return found.OrderBy(f => f.Position).Select(f => (f.Family, f.Mode)).ToList();
    }

    /// <summary>
    /// Union of every searchable label for a mode: canonical name, the
    /// inside of any parenthesised "Foo (Bar)" alt, plus every entry in
    /// the YAML <c>AlternateNames</c> list. The last bucket covers cross-
    /// tradition names that Western theory doesn't surface — Phrygian
    /// Dominant → ["Spanish Phrygian", "Jewish Scale"], Dorian #4 →
    /// ["Romanian", "Ukrainian Dorian"], etc. — and was previously hidden
    /// behind a different domain type that GetModalFamilies didn't expose.
    /// </summary>
    private static IEnumerable<string> GetAllAliasesForMode(ModesConfig.ModeData mode)
    {
        foreach (var alias in ExtractNameAliases(mode.Name))
            yield return alias;

        if (mode.AlternateNames is null) yield break;
        foreach (var alt in mode.AlternateNames)
        {
            if (string.IsNullOrWhiteSpace(alt)) continue;
            foreach (var inner in ExtractNameAliases(alt))
                yield return inner;
        }
    }

    /// <summary>
    /// Extract searchable aliases from a mode name. The YAML uses
    /// "Canonical (Alt)" to record an alternate label — e.g.
    /// "Double Harmonic (Byzantine)" or "Major Pentatonic (Yo)". We want
    /// both the full name AND the inside of the parens to be matchable, so
    /// a query for "byzantine" hits the right mode.
    /// </summary>
    private static IEnumerable<string> ExtractNameAliases(string modeName)
    {
        if (string.IsNullOrWhiteSpace(modeName)) yield break;
        var trimmed = modeName.Trim();
        yield return trimmed.ToLowerInvariant();

        var open = trimmed.IndexOf('(');
        var close = trimmed.IndexOf(')');
        if (open >= 0 && close > open)
        {
            var canonical = trimmed[..open].Trim();
            var alt       = trimmed[(open + 1)..close].Trim();
            if (canonical.Length > 0)
                yield return canonical.ToLowerInvariant();
            if (alt.Length > 0)
                yield return alt.ToLowerInvariant();
        }
    }

    private static ModesConfig.ModalFamilyInfo? TryFindFamilyByName(
        IReadOnlyList<ModesConfig.ModalFamilyInfo> families,
        string lowerQuery)
    {
        // Two-pass lookup so we can tolerate (a) parenthesised aliases in the
        // family name and (b) word-order variations between query and YAML
        // ("Bebop dominant" vs "Dominant Bebop"). Pass 1: longest exact-
        // substring match. Pass 2: all-tokens-present (fallback). Pass 1
        // never returns a shorter match than a longer-name alternative.
        ModesConfig.ModalFamilyInfo? bestSubstringMatch = null;
        var bestSubstringLen = 0;
        ModesConfig.ModalFamilyInfo? tokenMatch = null;
        var bestTokenLen = 0;

        foreach (var family in families)
        {
            foreach (var alias in ExtractNameAliases(StripFamilySuffix(family.Name)))
            {
                if (string.IsNullOrWhiteSpace(alias)) continue;

                if (lowerQuery.Contains(alias) && alias.Length > bestSubstringLen)
                {
                    bestSubstringMatch = family;
                    bestSubstringLen   = alias.Length;
                }
                else if (AllTokensPresent(lowerQuery, alias) && alias.Length > bestTokenLen)
                {
                    tokenMatch     = family;
                    bestTokenLen   = alias.Length;
                }
            }
        }

        return bestSubstringMatch ?? tokenMatch;
    }

    /// <summary>
    /// True iff every space-separated token of <paramref name="phrase"/> of
    /// length &gt; 2 appears somewhere in <paramref name="query"/>. Lets
    /// "Bebop dominant" match "Dominant Bebop". Tokens of length &le; 2
    /// ("of", "in") are skipped to avoid over-matching English filler.
    /// </summary>
    private static bool AllTokensPresent(string query, string phrase)
    {
        var tokens = phrase.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 2) return false; // Single-word phrases already covered by substring.
        foreach (var token in tokens)
        {
            if (token.Length <= 2) continue;
            if (!query.Contains(token)) return false;
        }
        return true;
    }

    private static readonly string[] BroadOverviewMarkers =
    [
        "other mode",
        "other famous mode",
        "non-diatonic",
        "non diatonic",
        "all mode",
        "every mode",
        "all the mode",
        "list mode familie",
        "mode familie",
        "what modes are",
        "show me all",
        "more modes",
        "different modes",
        "additional modes",
        "exotic mode",
    ];

    private static bool AsksForBroadOverview(string lowerQuery)
    {
        foreach (var marker in BroadOverviewMarkers)
            if (lowerQuery.Contains(marker)) return true;
        return false;
    }

    // ── Output formatting ────────────────────────────────────────────────────

    private AgentResponse FormatSingleMode(ModesConfig.ModalFamilyInfo family, ModesConfig.ModeData mode, string? root = null)
    {
        var sb = new StringBuilder();
        var degree = family.Modes.ToList().FindIndex(m => m.Name == mode.Name) + 1;
        sb.Append($"**{mode.Name}** is mode {degree} of the **{StripFamilySuffix(family.Name)}** family");
        if (!string.IsNullOrWhiteSpace(mode.Notes))
        {
            // The YAML spells every mode on C; a root the user named ("E mixolydian")
            // used to be ignored, so the answer listed C Mixolydian.
            var onRoot = root is null ? null : TransposeNotes(mode.Notes, root);
            if (onRoot is not null)
                sb.Append($"; on {root} its notes are `{onRoot}`");
            else
                sb.Append($"; on C its notes are `{mode.Notes}`");
            var formula = ComputeFormulaFromNotes(mode.Notes);
            if (!string.IsNullOrEmpty(formula))
                sb.Append($" (formula `{formula}`)");
        }
        sb.Append('.');
        sb.AppendLine();
        var characteristic = CharacteristicDegrees(ComputeFormulaFromNotes(mode.Notes));
        if (characteristic.Degrees.Count > 0)
        {
            sb.AppendLine();
            sb.Append($"Characteristic interval(s) against {characteristic.Reference}: ");
            sb.Append(string.Join(", ", characteristic.Degrees.Select(i => $"`{i}`")));
            sb.Append('.');
        }

        if (TonicSeventhChord(mode.Notes, root is null ? null : TransposeNotes(mode.Notes, root)) is { } chord)
        {
            sb.AppendLine();
            sb.AppendLine();
            sb.Append($"Chord it fits: `{chord.Symbol}` (`{chord.Notes}`), built on degrees 1, 3, 5 and 7.");
        }

        logger.LogDebug("ModesSkill: returning single-mode answer for {Family}/{Mode}",
            family.Name, mode.Name);

        return new AgentResponse
        {
            AgentId    = AgentIds.Theory,
            Result     = sb.ToString(),
            Confidence = 1.0f,
            Evidence   =
            [
                $"Source: ModesConfig.GetModalFamilies()",
                $"Family: {family.Name} ({family.Modes.Count} modes)",
                $"Mode: {mode.Name} (degree {degree})",
            ],
        };
    }

    // The seventh chord on a mode's tonic, from degrees 1, 3, 5 and 7 of its formula. Only
    // seven-note modes name one: pentatonic and blues scales are played over several chord
    // qualities, and an unusual combination names no chord rather than a guessed one.
    private static (string Symbol, string Notes)? TonicSeventhChord(string cNotes, string? rootNotes)
    {
        var formula = ComputeFormulaFromNotes(cNotes);
        if (string.IsNullOrEmpty(formula)) return null;
        var tokens = formula.Split(' ');
        if (tokens.Length != 7) return null;
        // A scale that sounds both a minor and a major third above its tonic (Altered:
        // Eb and Fb) has no one tonic chord: the letters say m7b5, but it is played over 7alt.
        var semitones = cNotes.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(n => (PitchSemitone[n] - PitchSemitone[cNotes.Split(' ')[0]] + 12) % 12).ToHashSet();
        if (semitones.Contains(3) && semitones.Contains(4)) return null;
        var notes = (rootNotes ?? cNotes).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (notes.Length != tokens.Length) return null;

        string? Only(string degree)
        {
            var matches = tokens.Where(t => t.TrimStart('b', '#') == degree).ToList();
            return matches.Count == 1 ? matches[0] : null;
        }

        var (third, fifth, seventh) = (Only("3"), Only("5"), Only("7"));
        if (third is null || fifth is null || seventh is null) return null;
        var quality = (third, fifth, seventh) switch
        {
            ("3", "5", "7")    => "maj7",
            ("3", "5", "b7")   => "7",
            ("b3", "5", "b7")  => "m7",
            ("b3", "5", "7")   => "m(maj7)",
            ("b3", "b5", "b7") => "m7b5",
            ("b3", "b5", "bb7") => "dim7",
            ("3", "#5", "7")   => "maj7#5",
            _ => null,
        };
        if (quality is null) return null;

        var chordNotes = new[] { "1", third, fifth, seventh }
            .Select(t => notes[Array.IndexOf(tokens, t)]);
        return ($"{notes[0]}{quality}", string.Join(' ', chordNotes));
    }

    private AgentResponse FormatComparison(
        IReadOnlyList<(ModesConfig.ModalFamilyInfo Family, ModesConfig.ModeData Mode)> modes)
    {
        var sb = new StringBuilder();
        var formulas = new List<(string Name, string[] Tokens)>();
        foreach (var (family, mode) in modes)
        {
            var degree = family.Modes.ToList().FindIndex(m => m.Name == mode.Name) + 1;
            var formula = ComputeFormulaFromNotes(mode.Notes);
            sb.Append($"- **{mode.Name}** is mode {degree} of the **{StripFamilySuffix(family.Name)}** family");
            if (!string.IsNullOrWhiteSpace(mode.Notes))
                sb.Append($"; on C: `{mode.Notes}`");
            if (!string.IsNullOrEmpty(formula))
            {
                sb.Append($" (formula `{formula}`)");
                formulas.Add((mode.Name, formula.Split(' ')));
            }
            sb.AppendLine(".");
        }

        // Degree by degree, which alterations each mode uses ("6" vs "b6").
        if (formulas.Count == modes.Count)
        {
            static string DegreeOf(string token) => token.TrimStart('b', '#');
            var degrees = formulas.SelectMany(f => f.Tokens.Select(DegreeOf)).Distinct()
                .OrderBy(int.Parse).ToList();
            var differences = new List<string>();
            foreach (var d in degrees)
            {
                var perMode = formulas
                    .Select(f => (f.Name, Value: string.Join("/", f.Tokens.Where(t => DegreeOf(t) == d))))
                    .ToList();
                if (perMode.Select(p => p.Value).Distinct().Count() > 1)
                    differences.Add($"degree {d}: " + string.Join(", ",
                        perMode.Select(p => $"{p.Name} `{(p.Value.Length == 0 ? "none" : p.Value)}`")));
            }

            sb.AppendLine();
            sb.Append(differences.Count == 0
                ? "They use the same degrees."
                : "Differences: " + string.Join("; ", differences) + ".");

            if (formulas.Count == 2 && modes.All(m => m.Mode.Notes.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length
                    == formulas.First(f => f.Name == m.Mode.Name).Tokens.Length))
                AppendHowTheyDiffer(sb, modes[0].Mode, formulas[0].Tokens, modes[1].Mode, formulas[1].Tokens);
        }

        logger.LogDebug("ModesSkill: returning comparison of {Modes}",
            string.Join(", ", modes.Select(m => m.Mode.Name)));

        return new AgentResponse
        {
            AgentId    = AgentIds.Theory,
            Result     = sb.ToString(),
            Confidence = 1.0f,
            Evidence   =
            [
                $"Source: ModesConfig.GetModalFamilies()",
                $"Compared: {string.Join(", ", modes.Select(m => $"{m.Mode.Name} ({m.Family.Name})"))}",
            ],
        };
    }

    // What a listener hears: a mode whose differing degrees are all a half step higher sounds
    // brighter, and the first differing degree, played over the tonic, is where to hear it.
    // Degrees one mode lacks or spells twice are left out; they have no single height.
    private static void AppendHowTheyDiffer(
        StringBuilder sb,
        ModesConfig.ModeData a, string[] aTokens,
        ModesConfig.ModeData b, string[] bTokens)
    {
        static string DegreeOf(string token) => token.TrimStart('b', '#');
        static int Alteration(string token) => token.Count(c => c == '#') - token.TakeWhile(c => c == 'b').Count();

        var aNotes = a.Notes.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var bNotes = b.Notes.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var compared = new List<(string Degree, int Height, string ANote, string BNote)>();
        foreach (var degree in aTokens.Select(DegreeOf).Distinct())
        {
            var ai = Array.FindAll(Enumerable.Range(0, aTokens.Length).ToArray(), i => DegreeOf(aTokens[i]) == degree);
            var bi = Array.FindAll(Enumerable.Range(0, bTokens.Length).ToArray(), i => DegreeOf(bTokens[i]) == degree);
            if (ai.Length != 1 || bi.Length != 1) continue;
            var height = Alteration(aTokens[ai[0]]) - Alteration(bTokens[bi[0]]);
            if (height != 0) compared.Add((degree, height, aNotes[ai[0]], bNotes[bi[0]]));
        }

        if (compared.Count == 0) return;

        static string Degrees(IEnumerable<string> ds)
        {
            var list = ds.ToList();
            return (list.Count == 1 ? "degree " : "degrees ") + string.Join(" and ", list);
        }

        sb.AppendLine();
        sb.AppendLine();
        var aHigher = compared.Where(c => c.Height > 0).Select(c => c.Degree).ToList();
        var bHigher = compared.Where(c => c.Height < 0).Select(c => c.Degree).ToList();
        var subject = compared.Count == 1 ? "The differing degree is" : "Every differing degree is";
        if (bHigher.Count == 0)
            sb.Append($"{subject} higher in {a.Name}, so {a.Name} sounds brighter than {b.Name}.");
        else if (aHigher.Count == 0)
            sb.Append($"{subject} higher in {b.Name}, so {b.Name} sounds brighter than {a.Name}.");
        else
            sb.Append($"{a.Name} is higher on {Degrees(aHigher)}, {b.Name} on {Degrees(bHigher)}, so neither is simply brighter.");

        var first = compared[0];
        sb.Append($" To hear it, play each over a C drone and land on degree {first.Degree}: " +
                  $"`{first.ANote}` in C {a.Name}, `{first.BNote}` in C {b.Name}.");
    }

    private AgentResponse FormatFamily(ModesConfig.ModalFamilyInfo family, int totalFamilies)
    {
        var sb = new StringBuilder();
        var familyLabel = StripFamilySuffix(family.Name);
        sb.AppendLine($"The **{familyLabel}** family has {family.Modes.Count} mode{(family.Modes.Count == 1 ? "" : "s")}:");
        sb.AppendLine();

        var idx = 1;
        foreach (var mode in family.Modes)
        {
            sb.Append($"{idx}. **{mode.Name}**");
            if (!string.IsNullOrWhiteSpace(mode.Notes))
                sb.Append($" — on C: `{mode.Notes}`");
            var characteristic = CharacteristicDegrees(ComputeFormulaFromNotes(mode.Notes));
            if (characteristic.Degrees.Count > 0)
                sb.Append($" — characteristic: {string.Join(", ", characteristic.Degrees.Select(i => $"`{i}`"))}");
            sb.AppendLine();
            idx++;
        }

        sb.AppendLine();
        sb.Append($"There are {totalFamilies} mode families in the catalog overall. Ask about a specific family (\"modes of melodic minor\", \"harmonic major modes\") or a single mode (\"what is Lydian dominant?\") for more, or \"what are other famous modes?\" for the cross-family overview.");

        logger.LogDebug("ModesSkill: returning family answer for {Family} ({Count} modes)",
            family.Name, family.Modes.Count);

        return new AgentResponse
        {
            AgentId    = AgentIds.Theory,
            Result     = sb.ToString(),
            Confidence = 1.0f,
            Evidence   =
            [
                $"Source: ModesConfig.GetModalFamilies()",
                $"Family: {family.Name}",
                $"Modes returned: {family.Modes.Count}",
                $"Total families available: {totalFamilies}",
            ],
        };
    }

    private AgentResponse FormatAllFamilies(IReadOnlyList<ModesConfig.ModalFamilyInfo> families)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"The catalog has **{families.Count} mode families** total — these are the named scale collections from which modes are derived:");
        sb.AppendLine();

        foreach (var family in families)
        {
            var label = StripFamilySuffix(family.Name);
            var firstFew = family.Modes.Take(3).Select(m => m.Name);
            var more = family.Modes.Count > 3 ? $" + {family.Modes.Count - 3} more" : "";
            sb.AppendLine($"- **{label}** ({family.Modes.Count} mode{(family.Modes.Count == 1 ? "" : "s")}): {string.Join(", ", firstFew)}{more}");
        }

        sb.AppendLine();
        sb.Append("Ask about a specific family (e.g. \"modes of harmonic minor\", \"melodic minor modes\", \"whole tone scale\") or a specific mode (\"what is Phrygian dominant?\", \"what is the altered scale?\") for detail.");

        logger.LogDebug("ModesSkill: returning cross-family overview ({Count} families)", families.Count);

        return new AgentResponse
        {
            AgentId    = AgentIds.Theory,
            Result     = sb.ToString(),
            Confidence = 1.0f,
            Evidence   =
            [
                $"Source: ModesConfig.GetModalFamilies()",
                $"Families returned: {families.Count}",
                $"Total modes: {families.Sum(f => f.Modes.Count)}",
            ],
        };
    }

    private static AgentResponse MinimalFallback() => new()
    {
        AgentId    = AgentIds.Theory,
        Result     = "The mode catalog is unavailable in this environment. Try again later, or ask about a specific scale by name.",
        Confidence = 0.3f,
        Evidence   = ["Source: ModesConfig.GetModalFamilies() returned empty"],
    };

    private static AgentResponse NotAModesRequest() => new()
    {
        Declined   = true,
        AgentId    = AgentIds.Theory,
        Result     = "Ask about a mode or a mode family by name (\"What is Lydian dominant\", \"modes of melodic minor\").",
        Confidence = 0.1f,
        Evidence   = ["ModesSkill: the message names no mode and does not ask about modes"],
    };

    private static string StripFamilySuffix(string familyName) =>
        familyName.Replace(" Family", "", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Returns ModesConfig families with chord/triad entries filtered out.
    /// Modes.yaml contains 4 entries that describe chord construction
    /// (Major/Diminished/Augmented Triad, Major Seventh Chord) rather than
    /// modal families. They were leaking into mode-query answers (#220) —
    /// e.g. "tell me about a major seventh chord" returned a fake mode
    /// family. Filtering at the skill layer keeps the YAML intact for any
    /// cross-references (AtonalModalFamiliesConfig.TonalSubfamilies).
    /// </summary>
    private static IReadOnlyList<ModesConfig.ModalFamilyInfo> GetTonalModalFamilies()
    {
        var all = ModesConfig.GetModalFamilies();
        return all
            .Where(f => !IsChordOrTriadFamilyName(f.Name))
            .ToList();
    }

    private static bool IsChordOrTriadFamilyName(string name) =>
        name.Contains("Chord Family", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Triad Family", StringComparison.OrdinalIgnoreCase);

    // ── Atonal path ──────────────────────────────────────────────────────────

    private static readonly Regex IcvPattern =
        new(@"<\s*\d+\s+\d+\s+\d+\s+\d+\s+\d+\s+\d+\s*>", RegexOptions.Compiled);
    private static readonly Regex FortePattern =
        new(@"\b\d{1,2}-Z?\d{1,3}\b", RegexOptions.Compiled);

    private static readonly string[] AtonalMarkers =
    [
        "atonal mode",
        "atonal famil",
        "atonal scale",
        "all atonal",
        "list atonal",
        "icv",
        "interval class vector",
        "forte number",
        "forte numbers",
        "unnamed famil",
        "without a name",
        "have no traditional name",
        "all 200",
        "every modal famil",
        "all modal famil",
    ];

    private AgentResponse? TryAnswerAtonal(string lowerQuery, string originalQuery)
    {
        // 1) Explicit ICV pattern in the query — look up that exact family.
        var icvMatch = IcvPattern.Match(originalQuery);
        if (icvMatch.Success)
        {
            var familyOpt = AtonalModalFamiliesConfig.TryGetByIntervalClassVector(icvMatch.Value);
            if (FSharpOption<AtonalModalFamiliesConfig.AtonalModalFamily>.get_IsSome(familyOpt))
                return FormatAtonalFamily(familyOpt.Value);
            // ICV pattern but no match — explain that's not a valid ICV.
            return new AgentResponse
            {
                AgentId    = AgentIds.Theory,
                Result     = $"No modal family with interval class vector `{icvMatch.Value}` exists in the atonal catalog. Valid ICVs have six non-negative integers separated by spaces inside angle brackets.",
                Confidence = 0.8f,
                Evidence   = [$"AtonalModalFamiliesConfig.TryGetByIntervalClassVector({icvMatch.Value}) = None"],
            };
        }

        // 2) Forte-number pattern — look up by that label. A "-Z" infix is
        //    valid for hexachord Z-pairs (e.g. "6-Z29").
        var forteMatch = FortePattern.Match(originalQuery);
        if (forteMatch.Success && ContainsAnyOf(lowerQuery, "forte", "atonal", "pitch class set", "pc set", "set class"))
        {
            var families = AtonalModalFamiliesConfig.TryGetByForteNumber(forteMatch.Value);
            if (families.Length > 0)
                return FormatAtonalForteResults(forteMatch.Value, families);
            return new AgentResponse
            {
                AgentId    = AgentIds.Theory,
                Result     = $"No modal family with Forte number `{forteMatch.Value}` exists in the atonal catalog.",
                Confidence = 0.8f,
                Evidence   = [$"AtonalModalFamiliesConfig.TryGetByForteNumber({forteMatch.Value}) = []"],
            };
        }

        // 3) "symmetric modes" / "Messiaen modes" → list symmetric families.
        if (ContainsAnyOf(lowerQuery, "symmetric mode", "symmetric famil", "messiaen mode", "modes of limited transposition"))
        {
            var symmetric = AtonalModalFamiliesConfig.GetSymmetricFamilies().ToList();
            return FormatAtonalSymmetricListing(symmetric);
        }

        // 4) "unnamed families" / "families with no name" — pedagogical
        //    curiosity; surfaces what the atonal catalog has beyond the
        //    tonal-tradition naming.
        if (ContainsAnyOf(lowerQuery, "unnamed famil", "no traditional name", "without a name", "forte-numbered famil"))
        {
            var unnamed = AtonalModalFamiliesConfig.GetUnnamedFamilies().Take(20).ToList();
            var total   = AtonalModalFamiliesConfig.GetUnnamedFamilies().Count();
            return FormatAtonalUnnamedListing(unnamed, total);
        }

        // 5) Generic "atonal" / "ICV" / "interval class vector" — summary stats.
        var saysAtonal = false;
        foreach (var marker in AtonalMarkers)
            if (lowerQuery.Contains(marker)) { saysAtonal = true; break; }
        if (saysAtonal)
        {
            var all       = AtonalModalFamiliesConfig.GetAll().ToList();
            var symmetric = all.Count(f => f.IsSymmetric);
            var named     = all.Count(f => !f.FamilyName.StartsWith("Family-", StringComparison.Ordinal));
            return FormatAtonalSummary(all.Count, named, symmetric);
        }

        return null;
    }

    private static AgentResponse FormatAtonalFamily(AtonalModalFamiliesConfig.AtonalModalFamily family)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"**{family.FamilyName}** — ICV `{family.IntervalClassVector}`, {family.NoteCount}-note set, {family.DistinctModeCount} distinct mode{(family.DistinctModeCount == 1 ? "" : "s")}{(family.IsSymmetric ? " (symmetric — modes of limited transposition)" : "")}.");
        if (family.ForteNumbers.Any())
            sb.AppendLine($"Forte number{(family.ForteNumbers.Length == 1 ? "" : "s")}: {string.Join(", ", family.ForteNumbers)}.");
        if (family.TonalSubfamilies.Any())
            sb.AppendLine($"Tonal analogs: {string.Join(", ", family.TonalSubfamilies)}.");

        sb.AppendLine();
        sb.AppendLine($"Modes ({family.Modes.Length}):");
        var idx = 1;
        foreach (var mode in family.Modes.Take(12))
        {
            var label = FSharpOption<string>.get_IsSome(mode.TonalAnalog) ? mode.TonalAnalog.Value : $"(unnamed mode {mode.Position})";
            sb.Append($"  {idx}. {label}");
            if (!string.IsNullOrWhiteSpace(mode.PitchClasses))
                sb.Append($" — PCs: `{mode.PitchClasses}`");
            sb.AppendLine();
            idx++;
        }
        if (family.Modes.Length > 12)
            sb.AppendLine($"  … + {family.Modes.Length - 12} more");

        return new AgentResponse
        {
            AgentId    = AgentIds.Theory,
            Result     = sb.ToString(),
            Confidence = 1.0f,
            Evidence   =
            [
                $"Source: AtonalModalFamiliesConfig",
                $"Family: {family.FamilyName}",
                $"ICV: {family.IntervalClassVector}",
                $"Modes: {family.Modes.Length}",
            ],
        };
    }

    private static AgentResponse FormatAtonalForteResults(string forte, IReadOnlyList<AtonalModalFamiliesConfig.AtonalModalFamily> families)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Forte number **{forte}** matches {families.Count} famil{(families.Count == 1 ? "y" : "ies")}:");
        sb.AppendLine();
        foreach (var f in families)
        {
            sb.AppendLine($"- **{f.FamilyName}** — ICV `{f.IntervalClassVector}` — {f.NoteCount} notes, {f.DistinctModeCount} mode{(f.DistinctModeCount == 1 ? "" : "s")}{(f.IsSymmetric ? " (symmetric)" : "")}");
            if (f.TonalSubfamilies.Any())
                sb.AppendLine($"  Tonal analogs: {string.Join(", ", f.TonalSubfamilies)}");
        }
        return new AgentResponse
        {
            AgentId    = AgentIds.Theory,
            Result     = sb.ToString(),
            Confidence = 1.0f,
            Evidence   = [$"AtonalModalFamiliesConfig.TryGetByForteNumber({forte}) returned {families.Count} match(es)"],
        };
    }

    private static AgentResponse FormatAtonalSymmetricListing(IReadOnlyList<AtonalModalFamiliesConfig.AtonalModalFamily> symmetric)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"**{symmetric.Count} symmetric / modes-of-limited-transposition families** in the atonal catalog:");
        sb.AppendLine();
        foreach (var f in symmetric.OrderBy(f => f.NoteCount).ThenBy(f => f.IntervalClassVector))
        {
            sb.AppendLine($"- **{f.FamilyName}** — ICV `{f.IntervalClassVector}` — {f.NoteCount} notes" + (f.ForteNumbers.Any() ? $" (Forte {string.Join("/", f.ForteNumbers)})" : ""));
        }
        sb.AppendLine();
        sb.Append("These are Messiaen's classical category — scales that repeat under rotation by fewer than 12 transpositions. The whole-tone scale (2 transpositions), octatonic (3), and hexatonic (4) are the most common in jazz / film vocabulary.");
        return new AgentResponse
        {
            AgentId    = AgentIds.Theory,
            Result     = sb.ToString(),
            Confidence = 1.0f,
            Evidence   = [$"AtonalModalFamiliesConfig.GetSymmetricFamilies() returned {symmetric.Count} families"],
        };
    }

    private static AgentResponse FormatAtonalUnnamedListing(IReadOnlyList<AtonalModalFamiliesConfig.AtonalModalFamily> unnamed, int total)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"**{total} modal families have no traditional name** in the atonal catalog — they're labelled `Family-{{ForteNumber}}` and indexed by interval class vector. First {unnamed.Count}:");
        sb.AppendLine();
        foreach (var f in unnamed)
            sb.AppendLine($"- **{f.FamilyName}** — ICV `{f.IntervalClassVector}` — {f.NoteCount} notes, {f.DistinctModeCount} mode{(f.DistinctModeCount == 1 ? "" : "s")}");
        sb.AppendLine();
        sb.Append("Ask for a specific ICV (e.g. `<2 5 4 3 6 1>`) or Forte number (e.g. `6-Z29`) for full detail.");
        return new AgentResponse
        {
            AgentId    = AgentIds.Theory,
            Result     = sb.ToString(),
            Confidence = 1.0f,
            Evidence   = [$"AtonalModalFamiliesConfig.GetUnnamedFamilies() count = {total}"],
        };
    }

    private static AgentResponse FormatAtonalSummary(int total, int named, int symmetric)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"The **atonal modal-families catalog** has **{total} families** indexed by interval class vector (ICV):");
        sb.AppendLine();
        sb.AppendLine($"- **{named}** have traditional names from Modes.yaml (Major Scale, Melodic Minor, Whole Tone, etc.)");
        sb.AppendLine($"- **{total - named}** are labelled `Family-{{ForteNumber}}` — they exist mathematically but no tradition names them");
        sb.AppendLine($"- **{symmetric}** are symmetric (modes of limited transposition) — whole-tone, octatonic, augmented, etc.");
        sb.AppendLine();
        sb.Append("Try: \"what families have ICV `<2 5 4 3 6 1>`?\", \"what is Forte number 7-29?\", \"list symmetric families\", \"list unnamed families\".");
        return new AgentResponse
        {
            AgentId    = AgentIds.Theory,
            Result     = sb.ToString(),
            Confidence = 1.0f,
            Evidence   =
            [
                $"AtonalModalFamiliesConfig: {total} families total",
                $"Named (tonal analog): {named}",
                $"Symmetric: {symmetric}",
            ],
        };
    }

    private static bool ContainsAnyOf(string s, params string[] markers)
    {
        foreach (var m in markers)
            if (s.Contains(m)) return true;
        return false;
    }

    // ── Formula derivation (notes → scale-degree formula like "1 2 3 #4 5 6 b7")
    // Lifted to skill-level since no domain helper exists yet for this; once the
    // domain-backed refactor sweeps Tier 1, this belongs in ModeFormula.

    private static readonly Dictionary<string, int> PitchSemitone =
        new(StringComparer.Ordinal)
        {
            { "C",   0 }, { "C#",  1 }, { "Db",  1 }, { "D",   2 },
            { "D#",  3 }, { "Eb",  3 }, { "E",   4 }, { "Fb",  4 },
            { "E#",  5 }, { "F",   5 }, { "F#",  6 }, { "Gb",  6 },
            { "G",   7 }, { "G#",  8 }, { "Ab",  8 }, { "A",   9 },
            { "A#", 10 }, { "Bb", 10 }, { "B",  11 }, { "Cb", 11 },
            { "B#",  0 },
            // Double accidentals — show up in some altered/symmetric scales
            { "Dbb", 0 }, { "Ebb", 2 }, { "Fbb", 3 }, { "Gbb", 5 },
            { "Abb", 7 }, { "Bbb", 9 }, { "Cbb", 10 },
            { "C##", 2 }, { "D##", 4 }, { "E##", 6 }, { "F##", 7 },
            { "G##", 9 }, { "A##", 11 }, { "B##", 1 },
        };

    // Major-scale reference: semitone offset for each natural degree 1..7.
    private static readonly int[] DegreeSemitones = [0, 2, 4, 5, 7, 9, 11];

    private const string Letters = "CDEFGAB";

    /// <summary>
    /// The note name written right before one of the mode's names ("E mixolydian",
    /// "F# lydian dominant"), normalised to "E" / "F#", or null. A bare lowercase "a"
    /// is the article ("what is a dorian scale"), not the note A.
    /// </summary>
    private static string? FindRootBefore(string message, ModesConfig.ModeData mode)
    {
        foreach (var alias in GetAllAliasesForMode(mode).Where(a => a.Length > 0).OrderByDescending(a => a.Length))
        {
            var hit = Regex.Match(message,
                $@"(?<![\p{{L}}\p{{N}}#])(?<root>[A-G][#b]?|[b-g][#b]?|a[#b])\s+(?i:{Regex.Escape(alias)})(?![\p{{L}}\p{{N}}#])");
            if (hit.Success)
            {
                var root = hit.Groups["root"].Value;
                return char.ToUpperInvariant(root[0]) + root[1..];
            }
        }
        return null;
    }

    /// <summary>
    /// Respells a mode written on its first note onto <paramref name="root"/>, keeping
    /// each note's letter distance from the root (C Mixolydian → E F# G# A B C# D on E).
    /// Null when a note would need more than a double accidental.
    /// </summary>
    private static string? TransposeNotes(string notes, string root)
    {
        var tokens = notes.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0 ||
            !PitchSemitone.TryGetValue(tokens[0], out var fromSemi) ||
            !PitchSemitone.TryGetValue(root, out var rootSemi))
            return null;
        var fromLetter = Letters.IndexOf(tokens[0][0]);
        var rootLetter = Letters.IndexOf(root[0]);

        var spelled = new List<string>(tokens.Length);
        foreach (var token in tokens)
        {
            if (!PitchSemitone.TryGetValue(token, out var semi)) return null;
            var letter = Letters[(rootLetter + Letters.IndexOf(token[0]) - fromLetter + 7) % 7];
            var target = (rootSemi + semi - fromSemi + 24) % 12;
            var diff = target - PitchSemitone[letter.ToString()];
            if (diff > 6) diff -= 12;
            if (diff < -6) diff += 12;
            if (Math.Abs(diff) > 2) return null;
            spelled.Add(letter + (diff > 0 ? new string('#', diff) : new string('b', -diff)));
        }
        return string.Join(" ", spelled);
    }

    private static readonly string[] IonianFormula = ["1", "2", "3", "4", "5", "6", "7"];
    private static readonly string[] AeolianFormula = ["1", "2", "b3", "4", "5", "b6", "b7"];

    /// <summary>
    /// The degrees of <paramref name="formula"/> that differ from its reference mode:
    /// Aeolian when the formula has a minor third, Ionian otherwise, as
    /// <c>ScaleMode.RefMode</c> does in the domain. Modes.yaml's CharacteristicIntervals
    /// lists a mode's available tensions instead (2, 3, 6, 7 for Ionian), so it cannot be
    /// shown under this label.
    /// </summary>
    private static (string Reference, IReadOnlyList<string> Degrees) CharacteristicDegrees(string formula)
    {
        if (string.IsNullOrEmpty(formula)) return (string.Empty, []);
        var degrees = formula.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var minor = degrees.Contains("b3");
        var reference = minor ? AeolianFormula : IonianFormula;
        return (minor ? "Aeolian (natural minor)" : "Ionian (major)",
            degrees.Where(d => !reference.Contains(d)).ToList());
    }

    private static string ComputeFormulaFromNotes(string notes)
    {
        if (string.IsNullOrWhiteSpace(notes)) return string.Empty;
        var tokens = notes.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0 || !PitchSemitone.TryGetValue(tokens[0], out var rootSemi))
            return string.Empty;
        var rootLetter = Letters.IndexOf(tokens[0][0]);

        var parts = new List<string>(tokens.Length);
        for (var i = 0; i < tokens.Length; i++)
        {
            if (!PitchSemitone.TryGetValue(tokens[i], out var semi))
                return string.Empty;  // unknown token — bail rather than guess
            // The degree is the letter distance from the root, not the position in
            // the list: position broke every scale that skips a letter — major
            // pentatonic C D E G A came out as "1 2 3 ##4 ##5" instead of "1 2 3 5 6".
            var degree = (Letters.IndexOf(tokens[i][0]) - rootLetter + 7) % 7;
            var expected = (rootSemi + DegreeSemitones[degree]) % 12;
            var diff = semi - expected;
            if (diff > 6) diff -= 12;
            if (diff < -6) diff += 12;
            var acc = diff switch
            {
                -2 => "bb",
                -1 => "b",
                  0 => "",
                  1 => "#",
                  2 => "##",
                  _ => string.Empty  // out of expected range — omit accidental rather than emit garbage
            };
            parts.Add($"{acc}{degree + 1}");
        }
        return string.Join(" ", parts);
    }
}
