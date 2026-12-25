namespace GA.Business.ML.Tests.Eval;

using System.Reflection;
using System.Text.Json;
using Domain.Services.Fretboard.Voicings.Filtering;
using GA.Business.Core.Orchestration.Intents;
using GA.Business.Core.Orchestration.Services;
using GA.Business.ML.Agents;
using GA.Business.ML.Agents.Intents;
using GA.Business.ML.Agents.Plugins;
using GA.Business.ML.Agents.Skills;
using GA.Business.ML.Extensions;
using GA.Business.ML.Providers;
using GA.Business.ML.Search;
using GA.Business.ML.Text.Onnx;
using GA.Domain.Services.Atonal.Grothendieck;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ConversationTurn = GA.Business.Core.Orchestration.Models.ConversationTurn;

/// <summary>
/// Evaluation harness for <see cref="SemanticIntentRouter"/>. Runs a labeled
/// prompt set through the router with REAL embeddings (currently via Ollama
/// at localhost:11434) and reports per-intent precision/recall/F1 plus an
/// overall accuracy score. Writes a baseline JSON to
/// <c>state/quality/routing-eval-&lt;date&gt;.json</c> so successive runs can
/// detect regressions.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this exists:</b> Phase 3 task #81 (router-quality). Without an
/// evaluation harness we can't measure whether changes to threshold,
/// example prompts, or hint provider rules actually improve routing
/// accuracy. This is the foundation — future tuning iterations compare
/// against the baseline emitted here.
/// </para>
/// <para>
/// <b>Why [Explicit]:</b> running this requires a live Ollama instance
/// with a chat-embedding model. Normal CI doesn't have one wired, so the
/// test is excluded from default runs. Trigger manually with:
/// <code>dotnet test --filter "FullyQualifiedName~RoutingEvalHarness"</code>
/// </para>
/// <para>
/// <b>Future extension:</b> when CI gains an embedded vector cache (or a
/// stub embedder that proxies recorded responses), this can become a
/// regression gate — fail PRs that drop F1 below the previous baseline.
/// </para>
/// </remarks>
[TestFixture]
public class RoutingEvalHarness
{
    [Test]
    [Explicit("Requires the pinned production routing ONNX model; no chat model is used.")]
    public async Task ModeFollowUpReleaseGate()
    {
        Assert.That(OnnxDir, Is.Not.Null.And.Not.Empty, "Refuse fallback to a live model endpoint.");
        using var embedder = CreateEmbedder();
        var router = new SemanticIntentRouter(embedder, new DefaultRoutingHintProvider(), NullLogger<SemanticIntentRouter>.Instance)
        {
            MinConfidence = RouterMinConfidence,
            AmbiguousBelow = RouterAmbiguousBelow,
            MinMargin = RouterMinMargin,
        };
        var services = BuildProductionLikeIntentRegistry();
        var intents = services.GetServices<IIntent>().ToList();
        var cases = new[]
        {
            ("Spell the C major scale.", "Now start it from D. What mode is that?", "D dorian: D – E – F – G – A – B – C."),
            ("Spell the C major scale.", "Transpose it to D.", "D major: D – E – F# – G – A – B – C#."),
            ("Spell the F major scale.", "Start it from G.", "G dorian: G – A – Bb – C – D – E – F."),
            ("Spell the F major scale.", "Transpose it to G.", "G major: G – A – B – C – D – E – F#.")
        };
        const string command = "Start it from D.";
        var matching = intents.Single(i => i.Id == "skill.scaleinfo");
        ChatHistoryTurn[] scale = [new("user", "Spell the C major scale.")];
        ChatHistoryTurn[] stale = [.. scale, new("user", "Spell a G7 chord.")];
        Assert.That(SemanticIntentRouter.PickExplicitFollowUpResolver(intents, command, []), Is.Null);
        Assert.That(SemanticIntentRouter.PickExplicitFollowUpResolver(intents, command, stale), Is.Null);
        Assert.That(SemanticIntentRouter.PickExplicitFollowUpResolver(intents, "Start it from F#.", scale), Is.Null);
        Assert.That(SemanticIntentRouter.PickExplicitFollowUpResolver([matching, matching], command, scale), Is.Null);
        var ordinary = await router.RouteAsync("What notes are in D major?", services);
        Assert.That(ordinary?.Intent.Id, Is.EqualTo("skill.scaleinfo"), "Regular questions keep normal semantic routing.");

        var failures = new List<string>();
        foreach (var (prior, prompt, expected) in cases)
        {
            var answers = new Dictionary<string, IntentResult>();
            ChatHistoryTurn[] history = [new("user", prior)];
            async Task<bool> Declines(IIntent intent)
            {
                try
                {
                    var answer = await intent.ExecuteAsync(prompt, history);
                    answers[intent.Id] = answer;
                    return answer.Declined;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    TestContext.WriteLine($"Intent {intent.Id} threw {ex.GetType().Name}.");
                    return false;
                }
            }

            var explicitIntent = SemanticIntentRouter.PickExplicitFollowUpResolver(intents, prompt, history);
            var pick = explicitIntent is not null && !await Declines(explicitIntent)
                ? new FollowUpRoute(explicitIntent, 1f, "(explicit)", null, [])
                : await RouteFollowUpAsync(q => router.RouteAsync(q, services), Declines,
                    prompt, prior, intents, RouterMinMargin, RouterMinConfidence);
            var intentId = pick.Chosen?.Id ?? "(none)";
            var got = answers.TryGetValue(intentId, out var value) ? value.Answer : "(no answer)";
            TestContext.WriteLine($"prompt={prompt} | bare={pick.BareIntentId} | contextual={pick.ContextualIntentId} | selected={intentId} | score={pick.Confidence:F3} | answer={got}");
            if (intentId != "skill.scaleinfo" || !string.Equals(got, expected, StringComparison.Ordinal))
                failures.Add($"{prompt} -> {intentId}: {got}; expected {expected}");
        }
        Assert.That(failures, Is.Empty, "Named routing and rendered ordered notes must both pass.");
        TestContext.WriteLine("Executed 4/4 production-like mode cases");
    }

    // Env-var overrides per PR #162 review F-7 — operators can point at
    // a different embedder (e.g. Docker Model Runner, hosted Ollama)
    // without recompiling the harness.
    private static readonly string EmbeddingEndpoint =
        Environment.GetEnvironmentVariable("GA_EMBED_ENDPOINT") ?? "http://localhost:11434";

    // GA_EMBED_ONNX_DIR: embed in process with the model's ONNX export (onnx/model.onnx and
    // vocab.txt), as production GaApi does since 2026-12-01, instead of through Ollama.
    // GA_EMBED_ONNX_POOLING: cls (bge, the default) or mean (nomic).
    private static readonly string? OnnxDir = Environment.GetEnvironmentVariable("GA_EMBED_ONNX_DIR");

    private static string EmbedderDescription =>
        string.IsNullOrWhiteSpace(OnnxDir)
            ? $"Live Ollama at {EmbeddingEndpoint} with model '{EmbeddingModel}'"
            : $"ONNX model '{EmbeddingModel}' in {OnnxDir}";

    private static IEmbeddingGenerator<string, Embedding<float>> CreateEmbedder() =>
        string.IsNullOrWhiteSpace(OnnxDir)
            ? new OllamaEmbeddingGenerator(new Uri(EmbeddingEndpoint), EmbeddingModel)
            : OnnxEmbeddingConfig.Create(
                new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["Routing:OnnxDir"] = OnnxDir,
                        ["Routing:Pooling"] = Environment.GetEnvironmentVariable("GA_EMBED_ONNX_POOLING") ?? "cls",
                        ["Routing:Model"] = EmbeddingModel,
                    })
                    .Build(),
                "Routing");
    // The embedder/threshold pair the harness measures DEFAULTS to the pair
    // production routes with, read from GaApi's appsettings.Production.json with the
    // same keys and fallbacks production binds (ChatbotOrchestrationExtensions +
    // DefaultEmbeddingGeneratorFactory). Hardcoded defaults drifted twice: 0.65
    // while prod sat at 0.55 (dropped 2026-05-13), then nomic-embed-text @ 0.55
    // after prod moved to bge-large @ 0.64 (plan #420 Phase 2), so manual runs
    // measured a router prod never ran. RoutingDefaults_FollowProductionConfig
    // guards it.
    //
    // GA_EMBED_MODEL / GA_ROUTER_MIN_CONFIDENCE still override, together, because
    // the threshold is embedder-SPECIFIC: a stronger embedder scores higher, so a
    // bake-off candidate must be measured at its own recalibrated threshold.
    private const string ProductionAppsettings = "Apps/ga-server/GaApi/appsettings.Production.json";
    private static readonly IConfiguration? ProductionConfig = LoadProductionConfig();
    private static readonly string EmbeddingModel =
        ResolveEmbeddingModel(Environment.GetEnvironmentVariable("GA_EMBED_MODEL"), ProductionConfig);
    private static readonly float RouterMinConfidence =
        ResolveRouterMinConfidence(Environment.GetEnvironmentVariable("GA_ROUTER_MIN_CONFIDENCE"), ProductionConfig);

    // Production's ambiguity rule, with the keys and 0 (= off) fallbacks it binds: a middling top
    // score that barely leads the runner-up claims nothing, and a follow-up's near tie goes to the
    // intent that resolves follow-ups. Without them the harness measured a router prod never ran.
    // GA_ROUTER_AMBIGUOUS_BELOW / GA_ROUTER_MIN_MARGIN override them for a bake-off; 0 turns the
    // rule off, so a run at GA_ROUTER_MIN_CONFIDENCE=0.0001 records every prompt's raw winner and
    // lead for an offline threshold sweep.
    private static readonly float RouterAmbiguousBelow =
        ResolveRoutingSetting(Environment.GetEnvironmentVariable("GA_ROUTER_AMBIGUOUS_BELOW"), ProductionConfig, "AI:Routing:AmbiguousBelow");
    private static readonly float RouterMinMargin =
        ResolveRoutingSetting(Environment.GetEnvironmentVariable("GA_ROUTER_MIN_MARGIN"), ProductionConfig, "AI:Routing:MinMargin");

    /// <summary>An explicit override in [0, 1] wins; otherwise production's value; otherwise 0 (off).</summary>
    internal static float ResolveRoutingSetting(string? raw, IConfiguration? production, string key) =>
        float.TryParse(raw, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var v) && v is >= 0f and <= 1f
            ? v
            : production?.GetValue<float?>(key) ?? 0f;

    /// <summary>
    /// Loads <see cref="ProductionAppsettings"/> by walking up from the test bin
    /// dir. Null when the file is not found; the drift guard then fails loudly
    /// instead of the harness silently measuring the fallbacks.
    /// </summary>
    private static IConfiguration? LoadProductionConfig()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var path = Path.Combine(d.FullName, ProductionAppsettings);
            if (File.Exists(path))
                return new ConfigurationBuilder().AddJsonFile(path, optional: false).Build();
        }
        return null;
    }

    /// <summary>
    /// An explicit model override wins; otherwise production's routing model
    /// (<c>AI:Embedding:routing:Model</c>); otherwise the global default embedder,
    /// which for the Ollama provider is <c>Ollama:EmbeddingModel</c> or
    /// <see cref="OllamaProvider.DefaultEmbeddingModel"/>
    /// (<see cref="OllamaProvider.CreateEmbeddingGeneratorFromConfig"/>). The harness
    /// embeds through Ollama only, so a non-Ollama <c>AI:EmbeddingProvider</c> cannot
    /// be mirrored here.
    /// </summary>
    internal static string ResolveEmbeddingModel(string? raw, IConfiguration? production) =>
        !string.IsNullOrWhiteSpace(raw) ? raw
        : production?.GetValue<string>("AI:Embedding:routing:Model") is { } model && !string.IsNullOrWhiteSpace(model) ? model
        : production?.GetValue<string>("Ollama:EmbeddingModel") is { } global && !string.IsNullOrWhiteSpace(global) ? global
        : OllamaProvider.DefaultEmbeddingModel;

    /// <summary>
    /// Parses an explicit threshold override; null/blank/garbage/out-of-range
    /// input falls back to production's <c>AI:Routing:MinConfidence</c>, then to
    /// the const, exactly as production binds it. Pure + testable so the drift
    /// guard can assert the default path without touching process env.
    /// </summary>
    internal static float ResolveRouterMinConfidence(string? raw, IConfiguration? production) =>
        float.TryParse(raw, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var v) && v is > 0f and <= 1f
            ? v
            : production?.GetValue<float?>("AI:Routing:MinConfidence") ?? SemanticIntentRouter.DefaultMinConfidence;

    // Sentinel expectedIntentId for out-of-scope prompts: the router SHOULD
    // decline these (return null) so the caller can refuse a non-music query
    // instead of forcing it into the nearest skill. OOS-decline rate is the
    // metric the report's two-step-OOS-gate recommendation needs a baseline for.
    private const string OosSentinel = "__none__";

    // Override the labeled prompt set via GA_EVAL_DATA_PATH (absolute path) so the
    // harness can be run against an independent held-out set (e.g. the Hermes
    // Spike-A heldout-test) without clobbering the checked-in corpus. Mirrors the
    // GA_EMBED_* / GA_EVAL_USE_STUB_REGISTRY override pattern.
    private static readonly string DataPath =
        Environment.GetEnvironmentVariable("GA_EVAL_DATA_PATH")
        ?? Path.Combine(AppContext.BaseDirectory, "Data", "routing-eval-prompts.json");

    /// <summary>
    /// Resolves &lt;repo&gt;/state/quality by walking up from the test bin dir
    /// until we find a .git directory or AllProjects.slnx — robust to
    /// changes in test-project depth or build-config nesting.
    /// </summary>
    private static string ResolveQualityDir()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null)
        {
            if (Directory.Exists(Path.Combine(d.FullName, ".git")) ||
                File.Exists(Path.Combine(d.FullName, "AllProjects.slnx")))
            {
                return Path.Combine(d.FullName, "state", "quality");
            }
            d = d.Parent;
        }
        // Fallback: 6-up legacy behaviour, but warn loudly.
        TestContext.WriteLine("WARN: repo root marker not found via walk; falling back to 6-level relative path.");
        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "state", "quality"));
    }

    private static readonly string OutputDir = ResolveQualityDir();

    /// <summary>
    /// v0.2 smoke test (not [Explicit]) — pins that the reflection-load
    /// registry constructs every production <c>IOrchestratorSkill</c> and
    /// that the resulting <see cref="IIntent"/> set has ID values matching
    /// the <c>skill.{name}</c> convention. Catches breakage when (a) a new
    /// skill ctor adds a dependency we haven't stubbed, or (b) the
    /// reflection scan stops finding skills (namespace move, build issue).
    /// Runs without Ollama — fast, deterministic, in CI.
    /// </summary>
    [Test]
    [Category("Fast")]
    public void ProductionLikeRegistry_LoadsAllSkillIntents()
    {
        var sp = BuildProductionLikeIntentRegistry();
        var intents = sp.GetServices<IIntent>().ToList();

        Assert.That(intents.Count, Is.GreaterThanOrEqualTo(15),
            "Expected ≥15 IOrchestratorSkill-derived intents from GA.Business.ML " +
            $"(PR #160 / 2026-05-06 graduation count). Found {intents.Count}.");

        // An intent with zero ExamplePrompts is skipped by semantic routing
        // (and CanHandle only serves the offline keyword fallback), so it is
        // unreachable in chat — but it is not malformed; "empty Id" or
        // "missing skill. prefix" is.
        var malformed = intents
            .Where(i => string.IsNullOrWhiteSpace(i.Id) ||
                        !i.Id.StartsWith("skill.", StringComparison.Ordinal))
            .Select(i => $"id='{i.Id}'")
            .ToList();

        Assert.That(malformed, Is.Empty,
            "Reflection-loaded intents have malformed shape (empty Id or missing " +
            $"`skill.` prefix):\n  {string.Join("\n  ", malformed)}");

        // Separate (informational) count of intents that have zero example
        // prompts — these intents won't participate in semantic routing.
        // Logged so changes to the production set are visible in test output.
        var withoutExamples = intents.Where(i => i.ExamplePrompts.Count == 0).Select(i => i.Id).ToList();
        TestContext.WriteLine(
            $"Intents without ExamplePrompts (unreachable by semantic routing): " +
            $"{(withoutExamples.Count == 0 ? "(none)" : string.Join(", ", withoutExamples))}");

        // Spot-check: a few known skill IDs must be present. If these miss,
        // the reflection scan probably picked up the wrong assembly.
        var ids = intents.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var expected in new[] { "skill.chordinfo", "skill.modes", "skill.commontones" })
        {
            Assert.That(ids, Does.Contain(expected),
                $"Expected production intent '{expected}' missing from reflection-loaded registry. " +
                "Registry IDs: " + string.Join(", ", ids.OrderBy(x => x)));
        }
    }

    /// <summary>
    /// Guards the router-config drift bug: absent an explicit override, the harness
    /// MUST measure the embedder/threshold pair production routes with. Asserts the
    /// resolvers' DEFAULT paths against in-memory configs rather than the env-driven
    /// fields, so it stays green when a bake-off sets explicit overrides, and that
    /// the real production appsettings is found. Fails loudly the moment someone
    /// re-hardcodes a literal default — exactly how the harness drifted to 0.65
    /// while prod sat at 0.55, then to nomic @ 0.55 while prod ran bge-large @ 0.64.
    /// Fast, no Ollama, runs in CI.
    /// </summary>
    [Test]
    [Category("Fast")]
    public void RoutingDefaults_FollowProductionConfig()
    {
        var production = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AI:Embedding:routing:Model"] = "prod-embedder",
                ["AI:Routing:MinConfidence"] = "0.64",
                ["AI:Routing:AmbiguousBelow"] = "0.75",
                ["AI:Routing:MinMargin"] = "0.03",
            })
            .Build();
        var unset = new ConfigurationBuilder().Build();
        var globalOnly = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Ollama:EmbeddingModel"] = "global-embedder" })
            .Build();

        Assert.Multiple(() =>
        {
            Assert.That(ProductionConfig, Is.Not.Null,
                $"{ProductionAppsettings} not found above {AppContext.BaseDirectory}: the harness would measure the fallbacks, not production's router.");

            Assert.That(ResolveEmbeddingModel(null, production), Is.EqualTo("prod-embedder"),
                "no override → harness must measure production's routing embedder.");
            Assert.That(ResolveEmbeddingModel("  ", production), Is.EqualTo("prod-embedder"),
                "blank override → production's routing embedder.");
            Assert.That(ResolveEmbeddingModel("candidate", production), Is.EqualTo("candidate"),
                "a model override is honoured (the embedder bake-off path).");
            Assert.That(ResolveEmbeddingModel(null, globalOnly), Is.EqualTo("global-embedder"),
                "no routing override in config → the global Ollama embedder, as in production.");
            Assert.That(ResolveEmbeddingModel(null, unset), Is.EqualTo(OllamaProvider.DefaultEmbeddingModel),
                "no embedding model configured at all → Ollama's default, as in production.");

            Assert.That(ResolveRouterMinConfidence(null, production), Is.EqualTo(0.64f).Within(1e-6f),
                "no override → harness must measure production's configured threshold.");
            Assert.That(ResolveRouterMinConfidence("not-a-number", production), Is.EqualTo(0.64f).Within(1e-6f),
                "garbage override must fall back to production's threshold, never silently route at 0.");
            Assert.That(ResolveRouterMinConfidence("0.7", production), Is.EqualTo(0.7f).Within(1e-6f),
                "a valid override is honoured (a recalibrated candidate threshold).");
            Assert.That(ResolveRouterMinConfidence(null, unset), Is.EqualTo(SemanticIntentRouter.DefaultMinConfidence),
                "no threshold in config → the const, as in production.");

            Assert.That(ResolveRoutingSetting(null, production, "AI:Routing:AmbiguousBelow"), Is.EqualTo(0.75f).Within(1e-6f),
                "no override → harness must measure production's ambiguity ceiling.");
            Assert.That(ResolveRoutingSetting("0", production, "AI:Routing:MinMargin"), Is.EqualTo(0f),
                "0 turns the ambiguity rule off for a raw bake-off run.");
            Assert.That(ResolveRoutingSetting("1.5", production, "AI:Routing:MinMargin"), Is.EqualTo(0.03f).Within(1e-6f),
                "an out-of-range override falls back to production's margin.");
            Assert.That(ResolveRoutingSetting(null, unset, "AI:Routing:MinMargin"), Is.EqualTo(0f),
                "no margin in config → off, as in production.");
        });
    }

    /// <summary>
    /// Guards the follow-up dispatch order against production's: the bare message first, then
    /// the message read with the previous user turn, taken only by an intent that resolves
    /// follow-ups and accepts this one; after a declined pick, that read again; a message
    /// opening with a follow-up phrase is routed once, already prefixed. Fast, no embedder.
    /// </summary>
    [Test]
    [Category("Fast")]
    public async Task FollowUpRouting_FollowsProductionOrder()
    {
        const string previous = "With a capo on fret 2, what key does a G shape sound in?";
        const string message = "And a C shape?";
        const string withPrevious = $"{previous} {message}";
        var catalog  = new StubIntent("skill.catalog", "catalog", ["x"]);
        var decliner = new FollowUpIntent("skill.decliner", accepts: true);
        var resolver = new FollowUpIntent("skill.resolver", accepts: true);
        var refuser  = new FollowUpIntent("skill.refuser", accepts: false);

        // Scripted router: routes only the messages in the table and records every query;
        // only the decliner declines.
        async Task<(FollowUpRoute Route, List<string> Queries)> Run(string text, Dictionary<string, IIntent> table)
        {
            var queries = new List<string>();
            var route = await RouteFollowUpAsync(
                q =>
                {
                    queries.Add(q);
                    return Task.FromResult<IntentMatch?>(
                        table.TryGetValue(q, out var intent) ? new IntentMatch(intent, 0.8f, q) : null);
                },
                intent => Task.FromResult(intent.Id == decliner.Id),
                text,
                previous,
                [],
                minMargin: 0f,
                minConfidence: 0f);
            return (route, queries);
        }

        var claimed     = await Run(message, new() { [message] = catalog });
        var resolved    = await Run(message, new() { [withPrevious] = resolver });
        var notResolver = await Run(message, new() { [withPrevious] = catalog });
        var refused     = await Run(message, new() { [withPrevious] = refuser });
        var retried     = await Run(message, new() { [message] = decliner, [withPrevious] = resolver });
        var sameRetry   = await Run(message, new() { [message] = decliner, [withPrevious] = decliner });
        var prefixed    = await Run("what about a C shape?", []);

        Assert.Multiple(() =>
        {
            Assert.That(claimed.Route.Chosen?.Id, Is.EqualTo("skill.catalog"), "a claimed bare message keeps its pick");
            Assert.That(claimed.Queries, Is.EqualTo(new[] { message }), "no second pass after an answering pick");

            Assert.That(resolved.Route.Chosen?.Id, Is.EqualTo("skill.resolver"));
            Assert.That(resolved.Queries, Is.EqualTo(new[] { message, withPrevious }));

            Assert.That(notResolver.Route.Chosen, Is.Null, "an intent that does not resolve follow-ups cannot take one");
            Assert.That(notResolver.Route.ContextualIntentId, Is.EqualTo("skill.catalog"), "the gated-out pick is reported");

            Assert.That(refused.Route.Chosen, Is.Null, "AcceptsFollowUp=false refuses the follow-up");

            Assert.That(retried.Route.Chosen?.Id, Is.EqualTo("skill.resolver"), "a declined pick is retried with the previous turn");
            Assert.That(retried.Route.Declined, Is.EqualTo(new[] { "skill.decliner" }));

            Assert.That(sameRetry.Route.Chosen, Is.Null, "the retry never hands the message back to the intent that declined it");

            Assert.That(prefixed.Queries, Is.EqualTo(new[] { $"{previous} what about a C shape?" }),
                "a follow-up phrase is enriched up front and not read with the previous turn again");
        });
    }

    private sealed class FollowUpIntent(string id, bool accepts) : IIntent
    {
        public string Id => id;
        public string Description => id;
        public IReadOnlyList<string> ExamplePrompts => ["x"];
        public bool ResolvesFollowUps => true;
        public bool AcceptsFollowUp(string message) => accepts;
        public Task<IntentResult> ExecuteAsync(string query, CancellationToken cancellationToken = default)
            => Task.FromResult(new IntentResult($"(stub for {id})"));
    }

    [Test]
    [Explicit("Requires a live embedder: Ollama, or ONNX via GA_EMBED_ONNX_DIR. Run manually for baselines.")]
    public async Task RunBaseline_EmitReport()
    {
        var labeledPrompts = LoadLabeledPrompts();
        Assert.That(labeledPrompts.Prompts, Is.Not.Empty,
            $"Eval prompt set is empty at {DataPath} — cannot establish a baseline.");

        // v0.2 (task #105) — reflect-load real IOrchestratorSkill implementations
        // from the GA.Business.ML assembly and wrap them via OrchestratorSkillIntent,
        // so the harness measures discrimination against the PRODUCTION example
        // prompts rather than v0.1's hand-typed reconstruction. Set
        // GA_EVAL_USE_STUB_REGISTRY=1 to opt back into the v0.1 stub registry
        // for harness-validation runs (useful when comparing reflection-load
        // metrics to the hand-typed baseline).
        var services = string.Equals(
            Environment.GetEnvironmentVariable("GA_EVAL_USE_STUB_REGISTRY"),
            "1", StringComparison.Ordinal)
            ? BuildIntentRegistry()
            : BuildProductionLikeIntentRegistry();

        // Real embedder. If unreachable, fail fast with a clear message
        // rather than producing a meaningless all-null baseline.
        IEmbeddingGenerator<string, Embedding<float>> embedder;
        try
        {
            embedder = CreateEmbedder();
            // Warm-call to confirm the model is loaded
            var probe = await embedder.GenerateAsync(["probe"]);
            Assert.That(probe, Is.Not.Null, "Embedder probe returned null.");
        }
        catch (Exception ex)
        {
            Assert.Inconclusive(
                $"{EmbedderDescription} " +
                $"is required for the eval harness — {ex.GetType().Name}: {ex.Message}");
            return;
        }

        var router = new SemanticIntentRouter(
            embedder,
            new DefaultRoutingHintProvider(),
            NullLogger<SemanticIntentRouter>.Instance)
        {
            MinConfidence = RouterMinConfidence,
            AmbiguousBelow = RouterAmbiguousBelow,
            MinMargin = RouterMinMargin,
        };
        var intents = services.GetServices<IIntent>().ToList();

        var results = new List<PromptResult>();
        foreach (var p in labeledPrompts.Prompts)
        {
            var match = await router.RouteAsync(p.Prompt, services);
            var chosenId   = match?.Intent.Id;
            var confidence = match?.Confidence ?? 0f;
            var isOos      = string.Equals(p.ExpectedIntentId, OosSentinel, StringComparison.Ordinal);
            // OOS ("__none__") prompts are CORRECT iff the router declines
            // (returns null → caller falls through to the LLM / scope-decline
            // path). In-scope prompts are correct iff routed to the expected
            // intent. Without this split, a correctly-declined OOS query scored
            // as a failure (null != "__none__") and the OOS dimension was unmeasurable.
            var correct    = isOos ? chosenId is null
                                   : string.Equals(chosenId, p.ExpectedIntentId, StringComparison.Ordinal);
            // Top1−top2 margin — the escalate-on-ambiguity signal (route to the
            // LLM only when the two best intents are within ~0.05). Null when the
            // router declined (no winner) or only one candidate scored.
            float? margin  = match is { Ranking.Count: >= 2 } m
                ? m.Ranking[0].FinalScore - m.Ranking[1].FinalScore
                : null;
            results.Add(new PromptResult(
                p.Id, p.Prompt, p.ExpectedIntentId, chosenId, confidence, margin, correct, isOos, p.Tags));
        }

        // Elliptical follow-ups ("And a C shape?" after a capo question): scored apart from the
        // standalone prompts, routed with their previous user turn as production routes them.
        var followUpResults = new List<FollowUpResult>();
        foreach (var f in labeledPrompts.FollowUps ?? [])
        {
            Assert.That(f.ExpectedIntentId is null ^ f.NotIntentId is null, Is.True,
                $"Follow-up '{f.Id}' must set exactly one of expectedIntentId and notIntentId.");
            var route = await RouteFollowUpAsync(
                q => router.RouteAsync(q, services),
                intent => DeclinesAsync(intent, f.Message, f.PreviousUserTurn),
                f.Message,
                f.PreviousUserTurn,
                intents,
                RouterMinMargin,
                RouterMinConfidence);
            var chosenId = route.Chosen?.Id;
            var correct = f.NotIntentId is { } notId ? !string.Equals(chosenId, notId, StringComparison.Ordinal)
                : string.Equals(f.ExpectedIntentId, OosSentinel, StringComparison.Ordinal) ? chosenId is null
                : string.Equals(chosenId, f.ExpectedIntentId, StringComparison.Ordinal);
            followUpResults.Add(new FollowUpResult(
                f.Id, f.Message, f.PreviousUserTurn, f.ExpectedIntentId ?? $"not {f.NotIntentId}", chosenId,
                route.Confidence, route.BareIntentId, route.ContextualIntentId, route.Declined, correct,
                f.KnownGap, f.Tags));
        }

        // Aggregate metrics
        var overall = ComputeOverall(results);
        var perIntent = ComputePerIntent(results, labeledPrompts.IntentIdsCovered);
        var followUpCorrect = followUpResults.Count(r => r.Correct);
        var followUpOverall = new FollowUpMetrics(
            followUpResults.Count,
            followUpCorrect,
            followUpResults.Count == 0 ? 0.0 : (double)followUpCorrect / followUpResults.Count,
            followUpResults.Count(r => r.KnownGap is not null));

        var report = new
        {
            schemaVersion  = "0.2",
            generatedAt    = DateTime.UtcNow.ToString("o"),
            routerConfig   = new
            {
                minConfidence = RouterMinConfidence,
                ambiguousBelow = RouterAmbiguousBelow,
                minMargin = RouterMinMargin,
                embedder = EmbeddingModel,
            },
            totalPrompts   = results.Count,
            overall,
            perIntent,
            prompts        = results,
            // Not part of overall: the gate holds these to their own bar (every case not marked
            // as a known gap routes as labeled).
            followUps      = new { overall = followUpOverall, cases = followUpResults },
        };

        // Persist for cohort comparison
        Directory.CreateDirectory(OutputDir);
        var stamp = DateTime.UtcNow.ToString("yyyy-MM-dd");
        var outPath = Path.Combine(OutputDir, $"routing-eval-{stamp}.json");
        File.WriteAllText(outPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));

        TestContext.WriteLine($"Eval report written: {outPath}");
        TestContext.WriteLine($"Overall: correct={overall.Correct}/{overall.Total} accuracy={overall.Accuracy:P1}");
        TestContext.WriteLine(
            $"  in-scope: {overall.InScopeCorrect}/{overall.InScopeTotal} ({overall.InScopeAccuracy:P1})" +
            $"  ·  OOS-decline: {overall.OosCorrectlyDeclined}/{overall.OosTotal} ({overall.OosDeclineRate:P1})" +
            $"  ·  mean top1−top2 margin: {(overall.MeanInScopeMargin is { } mg ? mg.ToString("F3") : "n/a")}" +
            $"  ·  threshold: {RouterMinConfidence:F2}");
        foreach (var (intentId, m) in perIntent.OrderBy(kv => kv.Key))
        {
            if (m.Status == "no-prompts")
            {
                TestContext.WriteLine($"  {intentId,-32} (no labeled prompts)");
                continue;
            }
            TestContext.WriteLine(
                $"  {intentId,-32} prec={m.Precision:F2} recall={m.Recall:F2} f1={m.F1:F2} (n={m.Support})");
        }
        TestContext.WriteLine(
            $"Follow-ups (message + previous user turn): {followUpOverall.Correct}/{followUpOverall.Total} " +
            $"({followUpOverall.Accuracy:P1}), known gaps: {followUpOverall.KnownGaps}");
        foreach (var r in followUpResults)
        {
            var status = (r.Correct, r.KnownGap is null) switch
            {
                (true, true)  => "PASS",
                (true, false) => "PASS (known gap closed)",
                (false, true) => "FAIL",
                (false, false) => "GAP ",
            };
            TestContext.WriteLine(
                $"  {status} {r.Id,-22} expected={r.Expected} chosen={r.Chosen ?? "(none)"}" +
                $"  bare={r.BareIntentId ?? "(none)"} with-previous-turn={r.ContextualIntentId ?? "(not routed)"}" +
                $" declined=[{string.Join(",", r.Declined)}]");
        }

        // Soft assertions — the baseline run shouldn't FAIL, it should
        // RECORD. Future runs can gate on regression against this baseline.
        Assert.That(overall.Total, Is.GreaterThan(0));
    }

    /// <summary>
    /// Dumps the router's EMBEDDING ANCHORS — every routed intent's
    /// <see cref="IIntent.Description"/> + <see cref="IIntent.ExamplePrompts"/>,
    /// embedded with the SAME embedder and SAME normalization
    /// (<c>Trim().ToLowerInvariant()</c>) the production
    /// <see cref="SemanticIntentRouter"/> uses — to
    /// <c>state/quality/routing-diagnostic/routing-anchors-&lt;date&gt;.json</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why this exists:</b> <see cref="RunBaseline_EmitReport"/> measures
    /// routing <i>accuracy</i> (the symptom). It can't explain <i>why</i> a
    /// prompt misroutes. The router classifies a query by max-cosine against
    /// these anchors, so when two intents' anchor clouds overlap in embedding
    /// space you get misroutes. This dump is the raw material for the IX
    /// DuckDB diagnostic (<c>Scripts/routing-ambiguity-diagnostic.sql</c>):
    /// <c>ix_silhouette</c> scores per-intent separability, a nearest-wrong-
    /// neighbour cross-join names the confusable example-prompt PAIRS, and
    /// <c>ix_pca_project</c> gives a 2-D scatter. The output tells you exactly
    /// which example prompts to add/contrast to separate the clouds — the
    /// semantic, no-keyword-rule lever for fixing the router.
    /// </para>
    /// <para>
    /// <b>Why [Explicit]:</b> needs the live Ollama embedder, same as
    /// <see cref="RunBaseline_EmitReport"/>. Run with:
    /// <code>dotnet test --filter "FullyQualifiedName~DumpRoutingAnchors"</code>
    /// </para>
    /// </remarks>
    [Test]
    [Explicit("Requires a live embedder: Ollama, or ONNX via GA_EMBED_ONNX_DIR. Emits the routing-anchor embedding dump.")]
    public async Task DumpRoutingAnchors_ForAmbiguityDiagnostic()
    {
        var services = BuildProductionLikeIntentRegistry();

        // Only intents with example prompts participate in semantic routing —
        // mirror SemanticIntentRouter's `ExamplePrompts.Count > 0` candidate filter.
        var intents = services.GetServices<IIntent>()
            .Where(i => i.ExamplePrompts.Count > 0)
            .OrderBy(i => i.Id, StringComparer.Ordinal)
            .ToList();
        Assert.That(intents, Is.Not.Empty, "No routed intents with example prompts found.");

        IEmbeddingGenerator<string, Embedding<float>> embedder;
        try
        {
            embedder = CreateEmbedder();
            var probe = await embedder.GenerateAsync(["probe"]);
            Assert.That(probe, Is.Not.Null, "Embedder probe returned null.");
        }
        catch (Exception ex)
        {
            Assert.Inconclusive(
                $"{EmbedderDescription} is required — " +
                $"{ex.GetType().Name}: {ex.Message}");
            return;
        }

        var anchors = new List<AnchorRow>();
        var dimension = 0;
        foreach (var intent in intents)
        {
            // Same anchor set + order the router builds: [description, ...examples],
            // each normalized with Trim().ToLowerInvariant() (NormalizeForEmbedding).
            var texts = new List<(string Kind, string Text)> { ("description", intent.Description) };
            texts.AddRange(intent.ExamplePrompts.Select(p => ("example", p)));

            var inputs = texts.Select(t => NormalizeForEmbeddingLocal(t.Text)).ToList();
            var batch = await embedder.GenerateAsync(inputs);
            for (var i = 0; i < texts.Count; i++)
            {
                var vec = batch[i].Vector.ToArray();
                dimension = vec.Length;
                anchors.Add(new AnchorRow(intent.Id, texts[i].Kind, texts[i].Text, vec));
            }
        }

        var dump = new
        {
            schemaVersion = "0.1",
            generatedAt   = DateTime.UtcNow.ToString("o"),
            embedder      = EmbeddingModel,
            dimension,
            intentCount   = intents.Count,
            anchorCount   = anchors.Count,
            anchors,
        };

        var dir = Path.Combine(OutputDir, "routing-diagnostic");
        Directory.CreateDirectory(dir);
        var stamp = DateTime.UtcNow.ToString("yyyy-MM-dd");
        var outPath = Path.Combine(dir, $"routing-anchors-{stamp}.json");
        // Compact (not indented): the vectors are large; this file is consumed
        // by DuckDB read_json, not read by humans.
        File.WriteAllText(outPath, JsonSerializer.Serialize(dump));

        TestContext.WriteLine($"Routing-anchor dump written: {outPath}");
        TestContext.WriteLine($"  intents={intents.Count} anchors={anchors.Count} dim={dimension}");
        Assert.That(anchors, Has.Count.GreaterThan(intents.Count),
            "Expected more anchors than intents (each intent contributes a description + ≥1 example).");
    }

    // Local copy of SemanticIntentRouter.NormalizeForEmbedding (private there).
    // MUST stay byte-identical so the dumped anchor vectors match the vectors
    // the production router computes for the same text.
    private static string NormalizeForEmbeddingLocal(string? text) =>
        string.IsNullOrEmpty(text) ? string.Empty : text.Trim().ToLowerInvariant();

    private sealed record AnchorRow(string IntentId, string Kind, string Text, float[] Vector);

    // ─── Data shapes ─────────────────────────────────────────────────────

    private sealed record LabeledPrompt(
        string Id,
        string Prompt,
        string ExpectedIntentId,
        string[]? Tags);

    private sealed record LabeledPromptSet(
        string Version,
        IReadOnlyList<string> IntentIdsCovered,
        IReadOnlyList<LabeledPrompt> Prompts,
        IReadOnlyList<LabeledFollowUp>? FollowUps);

    /// <summary>A message routed with the user turn before it. Exactly one of
    /// <see cref="ExpectedIntentId"/> (the intent that must answer; <see cref="OosSentinel"/> for
    /// the agent path) and <see cref="NotIntentId"/> (an intent that must not answer, for an
    /// unrelated message after a turn that intent answered) is set. <see cref="KnownGap"/>
    /// says why a case misroutes today; the gate reports such a case without failing on it.</summary>
    private sealed record LabeledFollowUp(
        string Id,
        string Message,
        string PreviousUserTurn,
        string? ExpectedIntentId,
        string? NotIntentId,
        string? KnownGap,
        string[]? Tags);

    private sealed record FollowUpResult(
        string Id,
        string Message,
        string PreviousUserTurn,
        string Expected,
        string? Chosen,
        float Confidence,
        string? BareIntentId,
        string? ContextualIntentId,
        IReadOnlyList<string> Declined,
        bool Correct,
        string? KnownGap,
        string[]? Tags);

    private sealed record FollowUpMetrics(int Total, int Correct, double Accuracy, int KnownGaps);

    /// <summary>How a follow-up was dispatched. <see cref="Chosen"/> is the intent that answers,
    /// null for the agent path. <see cref="BareIntentId"/> is the pick for the message alone
    /// (enriched when it opens with a follow-up phrase); <see cref="ContextualIntentId"/> is the
    /// top pick for the message read with the previous user turn, before the follow-up check,
    /// or null when that pass did not run; <see cref="Declined"/> lists the intents that declined.</summary>
    internal sealed record FollowUpRoute(
        IIntent? Chosen,
        float Confidence,
        string? BareIntentId,
        string? ContextualIntentId,
        IReadOnlyList<string> Declined);

    // Any id: the empty store has no session, so the enricher reads the request history,
    // as it does for the React client, which posts its prior turns without a session id.
    private const string FollowUpSessionId = "routing-eval";

    /// <summary>
    /// Dispatches a follow-up as <c>ProductionOrchestrator.TryDispatchViaIntentAsync</c> does, with
    /// production's <see cref="RoutingContextEnricher"/>: first the message (prefixed with the
    /// previous user turn by <see cref="RoutingContextEnricher.EnrichIfFollowUp"/> when it opens
    /// with a follow-up phrase); when that claims no intent, the message read with the previous
    /// user turn (<see cref="RoutingContextEnricher.WithPriorUserTurn"/>), taken by the intent
    /// production's <see cref="SemanticIntentRouter.PickFollowUpResolver(IntentMatch, IEnumerable{IIntent}, string, float, float)"/>
    /// picks (<c>RouteWithPreviousTurnAsync</c>).
    /// When the picked intent declines, its semantic fallback is asked, then the message read
    /// with the previous turn, if it picks an intent other than those two.
    /// </summary>
    /// <param name="route">The semantic router.</param>
    /// <param name="declines">Whether an intent declines the raw message with the previous turn
    /// as history (the skill-side decline production reads from <see cref="IntentResult.Declined"/>).</param>
    /// <param name="message">The follow-up.</param>
    /// <param name="previousUserTurn">The user turn before it.</param>
    /// <param name="intents">The registered intents, to resolve a runner-up by id.</param>
    /// <param name="minMargin">The router's MinMargin (0: no runner-up takes a near tie).</param>
    /// <param name="minConfidence">The router's MinConfidence.</param>
    /// <remarks>Not reproduced: hook vetoes and the tab-intent check, which the harness registry
    /// has no intent for.</remarks>
    internal static async Task<FollowUpRoute> RouteFollowUpAsync(
        Func<string, Task<IntentMatch?>> route,
        Func<IIntent, Task<bool>> declines,
        string message,
        string previousUserTurn,
        IReadOnlyList<IIntent> intents,
        float minMargin,
        float minConfidence)
    {
        var enricher = new RoutingContextEnricher(new ConversationHistoryStore());
        IReadOnlyList<ConversationTurn> history = [new("user", previousUserTurn, DateTimeOffset.UnixEpoch)];
        var routingMessage = enricher.EnrichIfFollowUp(message, FollowUpSessionId, history);
        var contextualRoutingMessage = string.Equals(routingMessage, message, StringComparison.Ordinal)
            ? enricher.WithPriorUserTurn(message, FollowUpSessionId, history)
            : null;

        var declined = new List<string>();
        string? contextualIntentId = null;

        async Task<IntentMatch?> RouteWithPreviousTurn(string contextualMessage)
        {
            var contextual = await route(contextualMessage);
            contextualIntentId = contextual?.Intent.Id;
            return contextual is { } m
                ? SemanticIntentRouter.PickFollowUpResolver(m, intents, message, minMargin, minConfidence)
                : null;
        }

        async Task<bool> Answers(IIntent intent)
        {
            if (!await declines(intent)) return true;
            declined.Add(intent.Id);
            return false;
        }

        var match = await route(routingMessage);
        var bareIntentId = match?.Intent.Id;

        FollowUpRoute Result(IIntent? chosen, float confidence) =>
            new(chosen, confidence, bareIntentId, contextualIntentId, declined);

        var readWithPreviousTurn = false;
        if (match is null && contextualRoutingMessage is not null)
        {
            match = await RouteWithPreviousTurn(contextualRoutingMessage);
            readWithPreviousTurn = true;
        }

        if (match is not { } pick) return Result(null, 0f);
        if (await Answers(pick.Intent)) return Result(pick.Intent, pick.Confidence);

        var fallback = pick.SemanticFallback;
        if (fallback is { } next && await Answers(next.Intent)) return Result(next.Intent, next.Confidence);

        if (readWithPreviousTurn || contextualRoutingMessage is null) return Result(null, 0f);
        if (await RouteWithPreviousTurn(contextualRoutingMessage) is not { } retry) return Result(null, 0f);
        if (retry.Intent.Id == pick.Intent.Id || retry.Intent.Id == fallback?.Intent.Id) return Result(null, 0f);

        return await Answers(retry.Intent) ? Result(retry.Intent, retry.Confidence) : Result(null, 0f);
    }

    /// <summary>
    /// Runs <paramref name="intent"/> on the raw follow-up with the previous user turn as history,
    /// as production dispatches it, and reports whether it declined. A skill whose model the
    /// harness stubs fails or degrades instead of declining; with a real model it answers, so
    /// anything but an explicit decline counts as an answer.
    /// </summary>
    private static async Task<bool> DeclinesAsync(IIntent intent, string message, string previousUserTurn)
    {
        try
        {
            var result = await intent.ExecuteAsync(message, [new ChatHistoryTurn("user", previousUserTurn)]);
            return result.Declined;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    private sealed record PromptResult(
        string Id,
        string Prompt,
        string Expected,
        string? Chosen,
        float Confidence,
        float? Margin,
        bool Correct,
        bool IsOos,
        string[]? Tags);

    private sealed record IntentMetrics(
        int Support,
        int TruePositives,
        int FalsePositives,
        int FalseNegatives,
        double? Precision,
        double? Recall,
        double? F1,
        string Status);   // "measured" | "no-prompts" — disambiguates zero-support from real router failures (PR #162 review F-5)

    private sealed record OverallMetrics(
        int Total,
        int Correct,
        int UnmatchedFallthrough,
        double Accuracy,
        // In-scope routing accuracy (excludes OOS prompts) — the number directly
        // comparable to prior baselines, which had no OOS cases.
        int InScopeTotal,
        int InScopeCorrect,
        double InScopeAccuracy,
        // Out-of-scope decline dimension — of the OOS prompts, how many the router
        // correctly declined (returned null). 1.0 = never forces a non-music query
        // into a skill; lower = the over-firing the report flagged.
        int OosTotal,
        int OosCorrectlyDeclined,
        double OosDeclineRate,
        // Mean top1−top2 margin over in-scope prompts that produced a ranking.
        // The escalate-on-ambiguity tuning signal; null if no in-scope prompt ranked.
        double? MeanInScopeMargin);

    // ─── Helpers ─────────────────────────────────────────────────────────

    private static LabeledPromptSet LoadLabeledPrompts()
    {
        if (!File.Exists(DataPath))
            Assert.Fail($"Labeled prompt set not found at {DataPath} — copy from repo root or rebuild test fixtures.");
        var json = File.ReadAllText(DataPath);
        var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var parsed = JsonSerializer.Deserialize<LabeledPromptSet>(json, opts);
        Assert.That(parsed, Is.Not.Null, "Labeled prompt set parsed as null.");
        return parsed!;
    }

    /// <summary>
    /// Builds a stub IIntent registry mirroring the production intent IDs
    /// and example prompts.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>v0.1 LIMITATION (PR #162 review F-3):</b> this stub is the
    /// harness author's reconstruction of production examples — NOT the
    /// real <c>IOrchestratorSkill.ExamplePrompts</c> values registered by
    /// <c>GaPlugin</c>. For 8 of 17 intents the stub examples diverge
    /// from production, so F1 emitted by this harness measures the stub's
    /// discrimination, not the deployed router's.
    /// </para>
    /// <para>
    /// <b>Until v0.2 lands</b> (reflect-load from production DI), treat
    /// any baseline this harness produces as HARNESS-VALIDATION ONLY,
    /// not a production regression gate.
    /// </para>
    /// <para>
    /// Excluded intents:
    /// <list type="bullet">
    ///   <item><c>skill.fretspan</c> — not stubbed yet. It had no ExamplePrompts, so it was
    ///         unreachable (production has no CanHandle foreach); it now declares examples
    ///         and can be added here with the next labeled-corpus update.</item>
    /// </list>
    /// </para>
    /// </remarks>
    private static IServiceProvider BuildIntentRegistry()
    {
        var sc = new ServiceCollection();
        AddStubIntent(sc, "skill.chordinfo", "Chord info — notes, intervals, quality.",
            ["what notes are in Cmaj7", "spell a chord", "notes of a Dm7", "what is a chord"]);
        AddStubIntent(sc, "skill.scaleinfo", "Scale info — notes of a named scale.",
            ["notes of a scale", "notes in the major scale", "what notes are in A minor"]);
        AddStubIntent(sc, "skill.modes", "Modes of the major scale — list and discuss.",
            [ "modes of the major scale", "list the modes", "what are the seven modes",
                    "what is Lydian mode", "what notes are in G mixolydian" ]);
        AddStubIntent(sc, "skill.interval", "Interval between two notes / interval naming.",
            ["interval between two notes", "what is a perfect fifth", "interval from C to G"]);
        // skill.fretspan EXCLUDED — see remarks above (not stubbed yet).
        AddStubIntent(sc, "skill.chordsubstitution", "Chord substitution suggestions for a given chord.",
            ["chord substitution", "substitute for a chord", "tritone sub", "what can substitute for"]);
        AddStubIntent(sc, "skill.beginnerchords", "Beginner chord suggestions.",
            ["easy chords for beginners", "first chords to learn", "beginner guitar chords"]);
        // Per PR #162 review F-2 — production's ProgressionMoodSkill is a
        // TRANSFORM skill ("make this progression sound darker/brighter"),
        // not a DESCRIPTIVE skill. Stub now reflects that semantics.
        AddStubIntent(sc, "skill.progressionmood",
            "Darken or brighten a chord progression via parallel-minor swaps, modal interchange, or borrowed chords.",
            [ "make this progression sound darker", "how do I make my song brighter",
                    "darken a major progression", "brighten this minor progression" ]);
        AddStubIntent(sc, "skill.circleoffifths", "Circle of fifths — positions, relationships.",
            ["circle of fifths", "circle of fourths", "fifths circle"]);
        AddStubIntent(sc, "skill.practiceroutine", "Practice routine suggestions.",
            ["practice routine", "give me a practice plan", "20 minute practice"]);
        AddStubIntent(sc, "skill.genreessentials", "Essential chords / scales for a genre.",
            ["essential chords for blues", "jazz essentials", "country guitar basics"]);
        AddStubIntent(sc, "skill.whatcanyoudo", "Meta — what the assistant can do.",
            ["what can you do", "what are your capabilities", "help me", "what do you know"]);
        AddStubIntent(sc, "skill.transpose", "Transpose a chord or progression by an interval.",
            ["transpose to a different key", "transpose down a half step", "transpose up a fifth"]);
        AddStubIntent(sc, "skill.commontones", "Common tones between two chords.",
            ["common tones between two chords", "what notes do these chords share"]);
        AddStubIntent(sc, "skill.diatonicchords", "Diatonic chords in a key.",
            ["diatonic chords in a key", "chords in the key of C", "what chords are in D major"]);
        AddStubIntent(sc, "skill.keyidentification", "Identify the key of a chord progression.",
            ["what key is this progression", "identify the key", "key of a progression"]);
        AddStubIntent(sc, "skill.progressioncompletion", "Suggest the next chord in a progression.",
            ["what chord comes next", "complete this progression", "suggest a chord to finish"]);
        return sc.BuildServiceProvider();
    }

    private static void AddStubIntent(IServiceCollection sc, string id, string description, string[] examples) => sc.AddSingleton<IIntent>(new StubIntent(id, description, examples));

    /// <summary>
    /// v0.2 (task #105) — reflect-loads every concrete
    /// <see cref="IOrchestratorSkill"/> implementation in the
    /// <c>GA.Business.ML</c> assembly, instantiates each via DI with minimal
    /// stubs for cross-cutting dependencies (logger, MCP tools, chat-client
    /// factory, Grothendieck service), and wraps each in
    /// production's <see cref="OrchestratorSkillIntent"/> so the router enumerates them as
    /// <see cref="IIntent"/>. The harness now measures the router against
    /// production <c>ExamplePrompts</c> values, not the v0.1 hand-typed
    /// reconstruction that diverged for 8 of 17 intents.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why the production adapter:</b> it also forwards
    /// <see cref="IIntent.ResolvesFollowUps"/> and <see cref="IIntent.AcceptsFollowUp"/>, which
    /// decide whether a follow-up read with the previous turn may go to an intent. A local
    /// mirror of it lacked both. Standalone prompts never execute an intent; follow-ups
    /// do, to read the skill-side declines production acts on (<see cref="DeclinesAsync"/>).
    /// </para>
    /// <para>
    /// <b>What this doesn't cover:</b> the four non-skill production
    /// intents (<c>algebra</c>, <c>tab.optimize</c>, <c>tab.analyze</c>,
    /// <c>skill.voicing</c>) registered directly in
    /// <c>ChatbotOrchestrationExtensions</c>. None of them appear in the
    /// v0.1 labeled prompt set, so excluding them doesn't change the
    /// observed F1. If the labeled corpus grows to include them, register
    /// them here from <c>GA.Business.Core.Orchestration</c>.
    /// </para>
    /// <para>
    /// <b>Failure mode:</b> if a skill ctor depends on a service we don't
    /// stub, instantiation throws and the test fails Inconclusive with a
    /// list of unresolvable types — actionable signal, not silent skip.
    /// </para>
    /// </remarks>
    private static IServiceProvider BuildProductionLikeIntentRegistry()
    {
        var sc = new ServiceCollection();

        // Logging — every skill takes ILogger<TSelf>.
        sc.AddLogging(b => b.AddProvider(NullLoggerProvider.Instance));

        // Cross-cutting stubs for skill dependencies. Routing never invokes
        // these — they're shape requirements for the ctors only.
        sc.TryAddSingleton<IGrothendieckService, GrothendieckService>();
        sc.TryAddSingleton<IMcpToolsProvider>(_ => new StubMcpToolsProvider());
        sc.TryAddSingleton<IChatClientFactory>(_ => new StubChatClientFactory());
        sc.TryAddSingleton<IChatClient>(_ => new StubChatClient());

        // Voicing-search stack — required by ChordVoicingsSkill (PR #251).
        // Mirrors the OrchestratorTestHarness wiring; the router never
        // exercises these, but the skill ctor demands them.
        sc.AddMemoryCache();
        sc.TryAddSingleton<VoicingIndexingService>();
        sc.TryAddSingleton<IVoicingSearchStrategy, CpuVoicingSearchStrategy>();
        sc.TryAddSingleton<EnhancedVoicingSearchService>();

        // Musical-query extractor stack — required by ChordVoicingsSkill
        // and ImprovisationSkill (PR #253). CompositeMusicalQueryExtractor
        // sits on top of Typed + Llm; both must be registered.
        // MusicalQueryEncoder depends on the four partition vector services
        // — AddMusicalEmbeddings wires them up alongside the rest of the
        // OPTIC-K embedding stack so future additions stay in lockstep with
        // production.
        sc.AddMusicalEmbeddings();
        sc.TryAddSingleton<MusicalQueryEncoder>();
        sc.TryAddSingleton<TypedMusicalQueryExtractor>();
        sc.TryAddSingleton<LlmMusicalQueryExtractor>();
        sc.TryAddSingleton<IMusicalQueryExtractor, CompositeMusicalQueryExtractor>();

        // Reflect-discover every concrete IOrchestratorSkill in the
        // GA.Business.ML assembly. (Skills implemented in host apps —
        // GaApi's VoicingComfortSkill, etc. — aren't covered by this scan
        // by design: they're host-specific and not part of the routed core.)
        var skillTypes = typeof(IOrchestratorSkill).Assembly
            .GetTypes()
            .Where(t => !t.IsAbstract && !t.IsInterface &&
                        typeof(IOrchestratorSkill).IsAssignableFrom(t) &&
                        // Skip SkillMdDrivenSkill itself — it requires a parsed
                        // SkillMd record and isn't routed directly; only its
                        // wrappers (SkillMdDrivenWrapperBase descendants) are.
                        t != typeof(SkillMdDrivenSkill))
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToList();

        Assert.That(skillTypes, Is.Not.Empty,
            "Reflection found zero IOrchestratorSkill implementations in GA.Business.ML — " +
            "either the namespace moved or the assembly load failed.");

        foreach (var skillType in skillTypes)
        {
            // Register the skill type itself + an IIntent factory that
            // resolves it through DI and wraps it. Singleton lifetime is
            // fine for routing — the router never calls ExecuteAsync.
            sc.AddSingleton(skillType);
            sc.AddSingleton<IIntent>(sp =>
            {
                var skill = (IOrchestratorSkill)sp.GetRequiredService(skillType);
                return new OrchestratorSkillIntent(skill);
            });
        }

        var sp = sc.BuildServiceProvider();

        // Eagerly resolve every IIntent so a missing dependency surfaces NOW
        // (with the skill type name) rather than mid-route with an obscure
        // null reference. Failure to resolve = test fails informatively.
        var failures = new List<string>();
        foreach (var skillType in skillTypes)
        {
            try { _ = sp.GetRequiredService(skillType); }
            catch (Exception ex)
            {
                failures.Add($"{skillType.Name}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        Assert.That(failures, Is.Empty,
            "BuildProductionLikeIntentRegistry could not construct one or more skills. " +
            "Add a stub for the missing dependency or exclude the skill explicitly:\n  " +
            string.Join("\n  ", failures));

        TestContext.WriteLine(
            $"v0.2 production-like registry loaded {skillTypes.Count} skills via reflection.");
        return sp;
    }

    // ─── Cross-cutting stubs ─────────────────────────────────────────────

    private sealed class StubMcpToolsProvider : IMcpToolsProvider
    {
        public ValueTask<IReadOnlyList<AIFunction>> GetToolsAsync(CancellationToken ct = default) =>
            ValueTask.FromResult<IReadOnlyList<AIFunction>>([]);
    }

    private sealed class StubChatClientFactory : IChatClientFactory
    {
        public IChatClient Create(string purpose) => new StubChatClient();
    }

    private sealed class StubChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException(
                "StubChatClient.GetResponseAsync was invoked — routing must not execute " +
                "ChatClient at routing time. Check the eval harness flow.");

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("StubChatClient.GetStreamingResponseAsync invoked unexpectedly.");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class StubIntent(string id, string description, IReadOnlyList<string> examples) : IIntent
    {
        public string Id => id;
        public string Description => description;
        public IReadOnlyList<string> ExamplePrompts => examples;
        public Task<IntentResult> ExecuteAsync(string query, CancellationToken cancellationToken = default)
            => Task.FromResult(new IntentResult($"(stub for {id})"));
    }

    private static OverallMetrics ComputeOverall(IReadOnlyList<PromptResult> results)
    {
        var total = results.Count;
        var correct = results.Count(r => r.Correct);
        var unmatched = results.Count(r => r.Chosen is null);

        var inScope = results.Where(r => !r.IsOos).ToList();
        var oos = results.Where(r => r.IsOos).ToList();
        var inScopeCorrect = inScope.Count(r => r.Correct);
        // For OOS prompts, "Correct" already means "declined" (see eval loop).
        var oosDeclined = oos.Count(r => r.Correct);
        var margins = inScope.Where(r => r.Margin.HasValue).Select(r => (double)r.Margin!.Value).ToList();

        return new OverallMetrics(
            Total: total,
            Correct: correct,
            UnmatchedFallthrough: unmatched,
            Accuracy: total == 0 ? 0.0 : (double)correct / total,
            InScopeTotal: inScope.Count,
            InScopeCorrect: inScopeCorrect,
            InScopeAccuracy: inScope.Count == 0 ? 0.0 : (double)inScopeCorrect / inScope.Count,
            OosTotal: oos.Count,
            OosCorrectlyDeclined: oosDeclined,
            OosDeclineRate: oos.Count == 0 ? 0.0 : (double)oosDeclined / oos.Count,
            MeanInScopeMargin: margins.Count == 0 ? null : margins.Average());
    }

    private static Dictionary<string, IntentMetrics> ComputePerIntent(
        IReadOnlyList<PromptResult> results,
        IReadOnlyList<string> intentIds)
    {
        var report = new Dictionary<string, IntentMetrics>();
        foreach (var intentId in intentIds)
        {
            var tp = results.Count(r => r.Expected == intentId && r.Chosen  == intentId);
            var fp = results.Count(r => r.Expected != intentId && r.Chosen  == intentId);
            var fn = results.Count(r => r.Expected == intentId && r.Chosen  != intentId);
            var support = results.Count(r => r.Expected == intentId);

            // Per PR #162 review F-5: distinguish "this intent has no
            // labeled prompts" from "router can't route to it." Without
            // this, a future reader sees F1=0 and assumes regression.
            if (support == 0)
            {
                report[intentId] = new IntentMetrics(
                    Support: 0, TruePositives: 0, FalsePositives: fp, FalseNegatives: 0,
                    Precision: null, Recall: null, F1: null, Status: "no-prompts");
                continue;
            }

            var precision = (tp + fp) == 0 ? 0.0 : (double)tp / (tp + fp);
            var recall    = (tp + fn) == 0 ? 0.0 : (double)tp / (tp + fn);
            var f1        = (precision + recall) == 0.0 ? 0.0 : 2.0 * precision * recall / (precision + recall);
            report[intentId] = new IntentMetrics(support, tp, fp, fn, precision, recall, f1, "measured");
        }
        return report;
    }
}
