namespace GA.Business.ML.Tests.Unit;

using GA.Business.ML.Agents.Intents;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

[TestFixture]
public class SemanticIntentRouterTests
{
    // No-op hint provider so tests exercise pure cosine routing without
    // boost interference. The DefaultRoutingHintProvider has surface-pattern
    // boosts that the embedding-similarity tests below specifically don't want
    // to entangle with — those are covered separately in DefaultRoutingHintProviderTests.
    private sealed class EmptyHintProvider : IRoutingHintProvider
    {
        public static readonly EmptyHintProvider Instance = new();
        public IReadOnlyDictionary<string, float> GetDeltas(string query) =>
            new Dictionary<string, float>();
    }

    private sealed class StubIntent(
        string id,
        string description,
        IReadOnlyList<string> examples,
        string answer = "stub answer") : IIntent
    {
        public string Id => id;
        public string Description => description;
        public IReadOnlyList<string> ExamplePrompts => examples;

        public Task<IntentResult> ExecuteAsync(string query, CancellationToken cancellationToken = default) =>
            Task.FromResult(new IntentResult(answer));
    }

    /// <summary>
    /// Returns an embedding generator that produces deterministic vectors
    /// keyed by string identity — same string → same vector, different
    /// strings → orthogonal-ish vectors. Lets us drive cosine similarity
    /// without standing up a real embedder.
    /// </summary>
    /// <remarks>
    /// Case-insensitive lookup. The production
    /// <see cref="SemanticIntentRouter"/> normalises queries and examples
    /// to lower case before embedding (PR #152, "Router case-normalize for
    /// embedding routing"); this helper mirrors that so test fixtures
    /// remain readable in original casing without silently zero-vectoring.
    /// </remarks>
    private static IEmbeddingGenerator<string, Embedding<float>> StubEmbedder(
        Dictionary<string, float[]> vectors)
    {
        // Re-key for case-insensitive lookup. Tests author vectors in their
        // natural casing; the router queries with NormalizeForEmbedding(...)
        // (Trim + ToLowerInvariant). Without this remap the test
        // "What is C major?" vector silently misses the runtime
        // "what is c major?" lookup.
        var normalised = new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in vectors)
        {
            normalised[key.Trim()] = value;
        }

        var mock = new Mock<IEmbeddingGenerator<string, Embedding<float>>>();
        mock.Setup(e => e.GenerateAsync(
                It.IsAny<IEnumerable<string>>(),
                It.IsAny<EmbeddingGenerationOptions?>(),
                It.IsAny<CancellationToken>()))
            .Returns<IEnumerable<string>, EmbeddingGenerationOptions?, CancellationToken>(
                (inputs, _, _) =>
                {
                    var fallback = new float[] { 0f, 0f, 0f, 0f };
                    var list = inputs.Select(input =>
                        normalised.TryGetValue(input?.Trim() ?? string.Empty, out var v)
                            ? new Embedding<float>(v)
                            : new Embedding<float>(fallback))
                        .ToList();
                    return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(list));
                });
        return mock.Object;
    }

    private static IServiceProvider Services(params IIntent[] intents)
    {
        var sc = new ServiceCollection();
        foreach (var intent in intents) sc.AddSingleton(intent);
        return sc.BuildServiceProvider();
    }

    [Test]
    public async Task RouteAsync_ExactMatch_ReturnsIntent()
    {
        var algebraIntent = new StubIntent(
            id: "algebra",
            description: "set theory",
            examples: ["are 0146 and 0137 z-related"],
            answer: "yes Z-related");

        var vectors = new Dictionary<string, float[]>
        {
            ["are 0146 and 0137 z-related"] = [1f, 0f, 0f, 0f],
            ["set theory"]                   = [0.5f, 0f, 0f, 0f],
            // The query the user typed:
            ["are 0146 and 0137 z-related?"] = [1f, 0f, 0f, 0f],
        };

        var router = new SemanticIntentRouter(
            StubEmbedder(vectors),
            EmptyHintProvider.Instance,
            NullLogger<SemanticIntentRouter>.Instance);

        var match = await router.RouteAsync("are 0146 and 0137 z-related?", Services(algebraIntent));

        Assert.That(match, Is.Not.Null);
        Assert.That(match!.Value.Intent.Id, Is.EqualTo("algebra"));
        Assert.That(match.Value.Confidence, Is.GreaterThan(0.99f));
    }

    private sealed class FixedHintProvider(string intentId) : IRoutingHintProvider
    {
        public IReadOnlyDictionary<string, float> GetDeltas(string query) =>
            new Dictionary<string, float> { [intentId] = 0.06f };
    }

    // The hint only breaks near-ties: when it lifts the winner over an intent with a higher
    // cosine, the match names that intent so the caller can dispatch it if the winner declines.
    [TestCase("hinted", "semantic")]
    [TestCase("semantic", null)]
    public async Task RouteAsync_HintLiftsWinnerOverHigherCosine_NamesTheSemanticFallback(
        string hintedId, string? expectedFallback)
    {
        var hintedIntent = new StubIntent("hinted", "hinted description", ["hinted example"]);
        var semantic = new StubIntent("semantic", "semantic description", ["semantic example"]);
        var vectors = new Dictionary<string, float[]>
        {
            ["the question"]     = [1f, 0f, 0f, 0f],
            ["hinted example"]   = [1f, 0.4f, 0f, 0f], // cosine 0.93
            ["semantic example"] = [1f, 0.2f, 0f, 0f], // cosine 0.98
        };
        var router = new SemanticIntentRouter(
            StubEmbedder(vectors),
            new FixedHintProvider(hintedId),
            NullLogger<SemanticIntentRouter>.Instance);

        var match = await router.RouteAsync("the question", Services(hintedIntent, semantic));

        Assert.That(match, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(match!.Value.Intent.Id, Is.EqualTo(hintedId));
            Assert.That(match.Value.SemanticFallback?.Intent.Id, Is.EqualTo(expectedFallback));
        });
    }

    // The hinted winner already had the higher cosine (0.995 vs 0.989); its boosted score is
    // clamped to 1, so Score - Boost (0.94) would wrongly rank it below the runner-up.
    [Test]
    public async Task RouteAsync_HintedWinnerWithHigherCosineNearOne_NamesNoFallback()
    {
        var hintedIntent = new StubIntent("hinted", "hinted description", ["hinted example"]);
        var semantic = new StubIntent("semantic", "semantic description", ["semantic example"]);
        var vectors = new Dictionary<string, float[]>
        {
            ["the question"]     = [1f, 0f, 0f, 0f],
            ["hinted example"]   = [1f, 0.1f, 0f, 0f],  // cosine 0.995
            ["semantic example"] = [1f, 0.15f, 0f, 0f], // cosine 0.989
        };
        var router = new SemanticIntentRouter(
            StubEmbedder(vectors),
            new FixedHintProvider("hinted"),
            NullLogger<SemanticIntentRouter>.Instance);

        var match = await router.RouteAsync("the question", Services(hintedIntent, semantic));

        Assert.That(match, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(match!.Value.Intent.Id, Is.EqualTo("hinted"));
            Assert.That(match.Value.SemanticFallback, Is.Null);
        });
    }

    [Test]
    public async Task RouteAsync_PicksHighestScorer_AcrossIntents()
    {
        var algebra = new StubIntent("algebra", "set theory",
            ["are these z-related"]);
        var modes = new StubIntent("skill.modes", "modes of major scale",
            ["modes of the major scale"]);

        var vectors = new Dictionary<string, float[]>
        {
            ["are these z-related"]        = [1f, 0f, 0f, 0f],
            ["set theory"]                 = [0.9f, 0.1f, 0f, 0f],
            ["modes of the major scale"]   = [0f, 1f, 0f, 0f],
            ["modes of major scale"]       = [0.1f, 0.9f, 0f, 0f],
            // Query: closer to modes than algebra
            ["what are the modes"]         = [0f, 0.95f, 0f, 0f],
        };

        var router = new SemanticIntentRouter(
            StubEmbedder(vectors),
            EmptyHintProvider.Instance,
            NullLogger<SemanticIntentRouter>.Instance);

        var match = await router.RouteAsync("what are the modes", Services(algebra, modes));

        Assert.That(match, Is.Not.Null);
        Assert.That(match!.Value.Intent.Id, Is.EqualTo("skill.modes"));
    }

    [Test]
    public async Task RouteAsync_BelowThreshold_ReturnsNull()
    {
        var algebra = new StubIntent("algebra", "set theory",
            ["are these z-related"]);

        var vectors = new Dictionary<string, float[]>
        {
            ["are these z-related"]   = [1f, 0f, 0f, 0f],
            ["set theory"]            = [1f, 0f, 0f, 0f],
            // Query: orthogonal — no match
            ["what is for breakfast"] = [0f, 0f, 0f, 1f],
        };

        var router = new SemanticIntentRouter(
            StubEmbedder(vectors),
            EmptyHintProvider.Instance,
            NullLogger<SemanticIntentRouter>.Instance) { MinConfidence = 0.5f };

        var match = await router.RouteAsync("what is for breakfast", Services(algebra));

        Assert.That(match, Is.Null);
    }

    [Test]
    public async Task RouteAsync_NoEmbedder_ReturnsNull()
    {
        var algebra = new StubIntent("algebra", "set theory", ["z-related"]);

        var router = new SemanticIntentRouter(
            textEmbeddings: null,
            EmptyHintProvider.Instance,
            NullLogger<SemanticIntentRouter>.Instance);

        var match = await router.RouteAsync("anything", Services(algebra));

        Assert.That(match, Is.Null);
    }

    private sealed class KeywordStubIntent(string id, string keyword, IReadOnlyList<string> examples) : IIntent
    {
        public string Id => id;
        public string Description => id;
        public IReadOnlyList<string> ExamplePrompts => examples;

        public bool MatchesWithoutEmbeddings(string query) =>
            query.Contains(keyword, StringComparison.OrdinalIgnoreCase);

        public Task<IntentResult> ExecuteAsync(string query, CancellationToken cancellationToken = default) =>
            Task.FromResult(new IntentResult(id));
    }

    private static IEmbeddingGenerator<string, Embedding<float>> FailingEmbedder()
    {
        var mock = new Mock<IEmbeddingGenerator<string, Embedding<float>>>();
        mock.Setup(e => e.GenerateAsync(
                It.IsAny<IEnumerable<string>>(),
                It.IsAny<EmbeddingGenerationOptions?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Connection refused"));
        return mock.Object;
    }

    [Test]
    public async Task RouteAsync_EmbeddingBackendDown_FallsBackToFirstKeywordMatch()
    {
        // Offline host (Ollama unreachable): neither the examples nor the query can
        // be embedded. Deterministic intents must still be reachable through their
        // keyword predicate, in registration order, instead of the router giving up.
        var scaleInfo = new KeywordStubIntent("skill.scaleinfo", "notes", ["What notes are in C major?"]);
        var relativeKey = new KeywordStubIntent("skill.relativekey", "relative", ["Relative minor of G major"]);
        var fretSpan = new KeywordStubIntent("skill.fretspan", "relative", []);

        var router = new SemanticIntentRouter(
            FailingEmbedder(),
            EmptyHintProvider.Instance,
            NullLogger<SemanticIntentRouter>.Instance);

        var match = await router.RouteAsync(
            "What is the relative minor of C major?",
            Services(scaleInfo, relativeKey, fretSpan));

        Assert.That(match, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(match!.Value.Intent.Id, Is.EqualTo("skill.relativekey"));
            Assert.That(match.Value.MatchedExample, Is.EqualTo(SemanticIntentRouter.KeywordFallbackSource));
            Assert.That(match.Value.Confidence, Is.EqualTo(router.MinConfidence));
        });
    }

    [Test]
    public async Task RouteAsync_EmbeddingBackendDown_NoKeywordMatch_ReturnsNull()
    {
        var relativeKey = new KeywordStubIntent("skill.relativekey", "relative", ["Relative minor of G major"]);
        var plain = new StubIntent("skill.modes", "modes", ["modes of C"]);

        var router = new SemanticIntentRouter(
            FailingEmbedder(),
            EmptyHintProvider.Instance,
            NullLogger<SemanticIntentRouter>.Instance);

        var match = await router.RouteAsync("Why does a ii-V-I sound resolved?", Services(relativeKey, plain));

        Assert.That(match, Is.Null);
    }

    [Test]
    public async Task RouteAsync_EmbeddingsWork_KeywordPredicateIsIgnored()
    {
        // The keyword predicate is an offline fallback only: with a working
        // embedder, a below-threshold query still falls through (returns null).
        var relativeKey = new KeywordStubIntent("skill.relativekey", "relative", ["relative minor of g major"]);

        var vectors = new Dictionary<string, float[]>
        {
            ["relative minor of g major"] = [1f, 0f, 0f, 0f],
            ["skill.relativekey"]         = [1f, 0f, 0f, 0f],
            ["a relative question"]       = [0f, 0f, 0f, 1f],
        };

        var router = new SemanticIntentRouter(
            StubEmbedder(vectors),
            EmptyHintProvider.Instance,
            NullLogger<SemanticIntentRouter>.Instance);

        var match = await router.RouteAsync("a relative question", Services(relativeKey));

        Assert.That(match, Is.Null);
    }

    [Test]
    public async Task RouteAsync_NoIntentsWithExamples_ReturnsNull()
    {
        var bareIntent = new StubIntent("bare", "no examples", []);

        var router = new SemanticIntentRouter(
            StubEmbedder([]),
            EmptyHintProvider.Instance,
            NullLogger<SemanticIntentRouter>.Instance);

        var match = await router.RouteAsync("anything", Services(bareIntent));

        Assert.That(match, Is.Null);
    }

    [Test]
    public async Task RouteAsync_NullOrWhitespaceQuery_ReturnsNull()
    {
        var algebra = new StubIntent("algebra", "set theory", ["z-related"]);
        var router = new SemanticIntentRouter(
            StubEmbedder([]),
            EmptyHintProvider.Instance,
            NullLogger<SemanticIntentRouter>.Instance);

        Assert.That(await router.RouteAsync("",      Services(algebra)), Is.Null);
        Assert.That(await router.RouteAsync("   ",   Services(algebra)), Is.Null);
        Assert.That(await router.RouteAsync(null!,   Services(algebra)), Is.Null);
    }

    [Test]
    public async Task RouteAsync_ExampleEmbeddingsAreCachedAcrossCalls()
    {
        var algebra = new StubIntent("algebra", "set theory", ["z-related"]);

        var callCount = 0;
        var mock = new Mock<IEmbeddingGenerator<string, Embedding<float>>>();
        mock.Setup(e => e.GenerateAsync(
                It.IsAny<IEnumerable<string>>(),
                It.IsAny<EmbeddingGenerationOptions?>(),
                It.IsAny<CancellationToken>()))
            .Returns<IEnumerable<string>, EmbeddingGenerationOptions?, CancellationToken>(
                (inputs, _, _) =>
                {
                    callCount++;
                    var dummy = new float[] { 1f, 0f };
                    var list = inputs.Select(_ => new Embedding<float>(dummy)).ToList();
                    return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(list));
                });

        var router = new SemanticIntentRouter(
            mock.Object,
            EmptyHintProvider.Instance,
            NullLogger<SemanticIntentRouter>.Instance);

        var sp = Services(algebra);
        await router.RouteAsync("first call",  sp);
        await router.RouteAsync("second call", sp);
        await router.RouteAsync("third call",  sp);

        // Three queries → 3 query-embedding calls + 1 startup intent embedding.
        Assert.That(callCount, Is.EqualTo(4),
            "intent example embeddings must be cached across queries; only the per-query embedding repeats");
    }

    [Test]
    public async Task RouteAsync_OnScoreTie_PrefersIntentWithShorterDescription()
    {
        // Reproduces the ChordInfo-vs-KeyIdentification ambiguity: two intents have
        // an example that tie at score=1.0; the SHORTER description should win
        // because it signals tighter scope.
        var chordInfo = new StubIntent(
            id: "skill.chordinfo",
            description: "Returns chord intervals.",
            examples: ["What is a C major chord?"]);

        var keyId = new StubIntent(
            id: "skill.keyidentification",
            description: "Identifies the most likely musical key from a list of chords or notes, " +
                         "with confidence scoring across all 24 major and minor keys.",
            examples: ["What is a C major chord?"]);

        // Both example strings tie at 1.0 against the query; descriptions diverge.
        var queryVec = new float[] { 1f, 0f };
        var vectors = new Dictionary<string, float[]>
        {
            ["What is a C major chord?"] = queryVec,                     // shared example text
            ["Returns chord intervals."] = [0f, 1f],                     // description (orthogonal)
            ["Identifies the most likely musical key from a list of chords or notes, " +
             "with confidence scoring across all 24 major and minor keys."] = [0f, 1f],
        };

        var router = new SemanticIntentRouter(
            StubEmbedder(vectors),
            EmptyHintProvider.Instance,
            NullLogger<SemanticIntentRouter>.Instance);

        var match = await router.RouteAsync(
            "What is a C major chord?",
            Services(chordInfo, keyId));

        Assert.That(match, Is.Not.Null);
        Assert.That(match!.Value.Intent.Id, Is.EqualTo("skill.chordinfo"),
            "tie at score=1.0 should resolve to the intent with the shorter description");
    }

    [Test]
    public async Task RouteAsync_BareWhatIsXMajor_RoutesToScaleInfoNotLLM()
    {
        // Regression for the user-reported bug: "What is C major?" was falling
        // back to the LLM path because no example prompt was structurally
        // close enough to score above the 0.65 threshold. Fix in PR-pending:
        // ScaleInfoSkill.ExamplePrompts now includes the bare
        // "What is C major?" / "What is A minor?" patterns.
        //
        // This test uses stub embeddings calibrated to mirror the real-world
        // scenario: the bare query has high cosine similarity with the new
        // ScaleInfo example (literal match → 1.0) and lower similarity with
        // ChordInfo's "What is a C major chord?" (different vector → 0.6).
        var scaleInfo = new StubIntent(
            id: "skill.scaleinfo",
            description: "Returns the notes of a major or minor key.",
            examples: ["What is C major?", "What is A minor?", "What notes are in C major?"]);

        var chordInfo = new StubIntent(
            id: "skill.chordinfo",
            description: "Returns chord intervals.",
            examples: ["What is a C major chord?", "What notes are in Dm7?"]);

        // Calibrated to mirror likely nomic-embed-text behaviour:
        // - Literal-string ScaleInfo example matches at 1.0
        // - ChordInfo's "What is a C major chord?" is a strong-but-not-literal
        //   match at ~0.85 (realistic per PR #94 review — original 0.6 was
        //   too pessimistic and didn't stress-test the close-competitor case).
        // The test must still resolve to scale-info because the literal match
        // dominates the close cousin, NOT because the cousin is far away.
        var queryVec       = new float[] { 1f, 0f, 0f, 0f };
        var chordExampleV  = new float[] { 0.85f, 0.5267f, 0f, 0f };  // |v|=1.0, cos vs queryVec ≈ 0.85
        var vectors = new Dictionary<string, float[]>
        {
            ["What is C major?"]               = queryVec,         // literal match, score 1.0
            ["What is A minor?"]               = [0.9f, 0.4359f, 0f, 0f],     // cos ≈ 0.9
            ["What notes are in C major?"]     = [0.7f, 0.7141f, 0f, 0f],     // cos ≈ 0.7
            ["What is a C major chord?"]       = chordExampleV,
            ["What notes are in Dm7?"]         = [0f, 1f, 0f, 0f],
            ["Returns the notes of a major or minor key."] = [0f, 0f, 1f, 0f],
            ["Returns chord intervals."]                   = [0f, 0f, 0f, 1f],
        };

        var router = new SemanticIntentRouter(
            StubEmbedder(vectors),
            EmptyHintProvider.Instance,
            NullLogger<SemanticIntentRouter>.Instance);

        var match = await router.RouteAsync(
            "What is C major?",
            Services(scaleInfo, chordInfo));

        Assert.That(match, Is.Not.Null,
            "bare 'What is C major?' must route — the regression that drove this fix was LLM fallback at 0% confidence");
        Assert.That(match!.Value.Intent.Id, Is.EqualTo("skill.scaleinfo"),
            "bare 'What is X major' phrasing should route to scale-info (key/scale lookup), not chord-info");
        Assert.That(match.Value.Confidence, Is.GreaterThanOrEqualTo(0.65f),
            "must clear the MinConfidence threshold the production router applies");
    }

    [Test]
    public async Task IntentMatch_RecordsMatchedExample()
    {
        var modes = new StubIntent("skill.modes", "modes of major scale",
            ["List the diatonic modes", "What are the modes of the major scale?"]);

        var vectors = new Dictionary<string, float[]>
        {
            // Two examples with distinct vectors; description is orthogonal so
            // it never wins. Query is exactly the first example so it scores 1.0
            // there and < 1.0 elsewhere.
            ["List the diatonic modes"]                 = [1f, 0f, 0f],
            ["What are the modes of the major scale?"]  = [0f, 1f, 0f],
            ["modes of major scale"]                    = [0f, 0f, 1f],
            ["List the diatonic modes please"]          = [1f, 0f, 0f],
        };

        var router = new SemanticIntentRouter(
            StubEmbedder(vectors),
            EmptyHintProvider.Instance,
            NullLogger<SemanticIntentRouter>.Instance);

        var match = await router.RouteAsync("List the diatonic modes please", Services(modes));

        Assert.That(match, Is.Not.Null);
        Assert.That(match!.Value.MatchedExample, Is.EqualTo("List the diatonic modes"));
    }

    // ── Ambiguity: a low score that barely leads the runner-up claims nothing ──
    //
    // Free-form questions ("How do I develop a good finger vibrato?") reach a skill at a
    // middling score with another, unrelated skill right behind it. Neither is specific to
    // the question, so the router falls through to the LLM agent path instead.

    private static (SemanticIntentRouter Router, IServiceProvider Services) TwoIntentRouter(
        float topScore, float runnerUpScore, float ambiguousBelow, float minMargin)
    {
        var top = new StubIntent("skill.top", "top description", ["top example"]);
        var runnerUp = new StubIntent("skill.runnerup", "runner-up description", ["runner-up example"]);

        // The query is the unit x vector, so each example's cosine is its x component.
        float[] At(float cosine) => [cosine, MathF.Sqrt(1f - cosine * cosine), 0f, 0f];
        float[] Below(float cosine) => [cosine, 0f, MathF.Sqrt(1f - cosine * cosine), 0f];
        var vectors = new Dictionary<string, float[]>
        {
            ["top example"]        = At(topScore),
            ["top description"]    = At(topScore - 0.2f),
            ["runner-up example"]     = Below(runnerUpScore),
            ["runner-up description"] = Below(runnerUpScore - 0.2f),
            ["the question"]       = [1f, 0f, 0f, 0f],
        };

        var router = new SemanticIntentRouter(
            StubEmbedder(vectors),
            EmptyHintProvider.Instance,
            NullLogger<SemanticIntentRouter>.Instance)
        {
            MinConfidence = 0.64f,
            AmbiguousBelow = ambiguousBelow,
            MinMargin = minMargin,
        };
        return (router, Services(top, runnerUp));
    }

    [Test]
    public async Task RouteAsync_LowScoreWithinMarginOfRunnerUp_FallsThrough()
    {
        var (router, services) = TwoIntentRouter(topScore: 0.70f, runnerUpScore: 0.69f, ambiguousBelow: 0.75f, minMargin: 0.03f);

        var match = await router.RouteAsync("the question", services);

        Assert.That(match, Is.Null);
    }

    [Test]
    public async Task RouteAsync_LowScoreWithClearLead_Routes()
    {
        var (router, services) = TwoIntentRouter(topScore: 0.70f, runnerUpScore: 0.60f, ambiguousBelow: 0.75f, minMargin: 0.03f);

        var match = await router.RouteAsync("the question", services);

        Assert.That(match?.Intent.Id, Is.EqualTo("skill.top"));
    }

    [Test]
    public async Task RouteAsync_HighScoreWithinMarginOfRunnerUp_Routes()
    {
        var (router, services) = TwoIntentRouter(topScore: 0.90f, runnerUpScore: 0.89f, ambiguousBelow: 0.75f, minMargin: 0.03f);

        var match = await router.RouteAsync("the question", services);

        Assert.That(match?.Intent.Id, Is.EqualTo("skill.top"));
    }

    [Test]
    public async Task RouteAsync_AmbiguityRuleOffByDefault()
    {
        var (router, services) = TwoIntentRouter(topScore: 0.70f, runnerUpScore: 0.69f, ambiguousBelow: 0f, minMargin: 0f);

        var match = await router.RouteAsync("the question", services);

        Assert.That(match?.Intent.Id, Is.EqualTo("skill.top"));
    }
}
