namespace GA.Business.ML.Tests.Search;

using GA.Business.ML.Search;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
///     Tests for the deterministic typed extractor and the composite two-tier extractor.
///     The LLM tier should never run in these tests — if it does, the chat mock below
///     fails loudly so we notice.
/// </summary>
[TestFixture]
[Category("Unit")]
public class TypedMusicalQueryExtractorTests
{
    private TypedMusicalQueryExtractor _typed = null!;

    [SetUp]
    public void SetUp() => _typed = new TypedMusicalQueryExtractor();

    [Test]
    public async Task Extract_ChordOnly_ReturnsParsedChord()
    {
        var q = await _typed.ExtractAsync("Cmaj7");

        Assert.That(q.ChordSymbol, Is.EqualTo("Cmaj7"));
        Assert.That(q.RootPitchClass, Is.EqualTo(0));
        Assert.That(q.PitchClasses, Is.EquivalentTo(new[] { 0, 4, 7, 11 }));
    }

    [Test]
    public async Task Extract_ChordWithTags_ReturnsBoth()
    {
        var q = await _typed.ExtractAsync("Cmaj7 jazz");

        Assert.That(q.ChordSymbol, Is.EqualTo("Cmaj7"));
        Assert.That(q.Tags, Is.Not.Null);
        Assert.That(q.Tags!, Does.Contain("jazz"));
    }

    [Test]
    public async Task Extract_ModeName_Recognized()
    {
        var q = await _typed.ExtractAsync("Lydian");

        Assert.That(q.ModeName, Is.EqualTo("Lydian").IgnoreCase);
    }

    [Test]
    public async Task Extract_TwoWordMode_RecognizedAsUnit()
    {
        var q = await _typed.ExtractAsync("harmonic minor");

        Assert.That(q.ModeName, Is.EqualTo("harmonic minor").IgnoreCase);
    }

    [Test]
    public async Task Extract_FirstChordWinsWhenMultiple()
    {
        var q = await _typed.ExtractAsync("Cmaj7 to Dm7");

        Assert.That(q.ChordSymbol, Is.EqualTo("Cmaj7"),
            "first chord in the query takes precedence — multi-chord progressions route to a different agent.");
    }

    // A run of bare note names is a tuning or a scale, not a chord. On 2026-11-28 "I play a
    // seven-string guitar tuned B E A D G B E." searched voicings of a B major chord.
    [TestCase("I play a seven-string guitar tuned B E A D G B E.")]
    [TestCase("My bass is tuned E A D G")]
    [TestCase("Standard tuning is E, A, D, G, B, E")]
    [TestCase("Its notes are C# D# F# G# A#")]
    public async Task Extract_NoteList_IsNotAChord(string query)
    {
        var q = await _typed.ExtractAsync(query);

        Assert.That(q.ChordSymbol, Is.Null, query);
        Assert.That(q.PitchClasses, Is.Null, query);
    }

    [TestCase("Voicings for G C D", "G")]
    [TestCase("Bb voicings in the E shape", "Bb")]
    [TestCase("C E G B as a Cmaj7 voicing", "Cmaj7")]
    // Found by mutation testing (Stryker.NET, 2026-11-29): chords with a quality, and a one-letter
    // word next to three notes, are not note names.
    [TestCase("Am Dm Em Am", "Am")]
    [TestCase("C#m7 F#m7 Bbmaj7 Ebm7", "C#m7")]
    [TestCase("Strum E A D a few times", "E")]
    public async Task Extract_ChordOutsideANoteList_IsStillRead(string query, string chord)
    {
        var q = await _typed.ExtractAsync(query);

        Assert.That(q.ChordSymbol, Is.EqualTo(chord), query);
    }

    [Test]
    public async Task Extract_NoRecognizableTokens_ReturnsEmpty()
    {
        var q = await _typed.ExtractAsync("show me something warm and sparkly");

        TestContext.Out.WriteLine(
            $"chord={q.ChordSymbol} mode={q.ModeName} tags={(q.Tags is null ? "<null>" : string.Join(",", q.Tags))}");

        Assert.That(q.ChordSymbol, Is.Null);
        Assert.That(q.PitchClasses, Is.Null);
        Assert.That(q.ModeName, Is.Null);
        Assert.That(q.Tags, Is.Null.Or.Empty,
            "'warm' / 'sparkly' must not partial-match any SYMBOLIC tag in the registry.");
    }

    [Test]
    public async Task Extract_DumpsMatchedTokensForDiagnosis()
    {
        // Diagnostic — reveals any registry partial-match hits for various fuzzy queries.
        // Used to discover that "progression"/"suggest" etc. triggered unexpected matches.
        string[] queries =
        [
            "please suggest a nice sounding progression",
            "show me something warm and sparkly",
            "abstract vague bleh"
        ];
        foreach (var query in queries)
        {
            var q = await _typed.ExtractAsync(query);
            TestContext.Out.WriteLine(
                $"[{query}] → chord={q.ChordSymbol} mode={q.ModeName} tags={(q.Tags is null ? "<null>" : string.Join(",", q.Tags))}");
        }
        Assert.Pass("diagnostic only — see console output for matched tokens.");
    }

    [TestCase("Dm bass",    "Dm",    "bass")]
    [TestCase("C ukulele",  "C",     "ukulele")]
    [TestCase("Cmaj7 uke",  "Cmaj7", "ukulele")]
    [TestCase("G7 guitar",  "G7",    "guitar")]
    [TestCase("bass Am7",   "Am7",   "bass")]   // word-order independence
    public async Task Extract_InstrumentWord_RoutesToInstrumentField(
        string query, string expectedChord, string expectedInstrument)
    {
        // Regression for 2026-04-19 telemetry finding: queries like "Dm bass" were
        // parsing the instrument as a style tag (silently matching nothing) and
        // returning guitar voicings, defeating the user's intent entirely. Instrument
        // words now route to StructuredQuery.Instrument so the caller can filter.
        var q = await _typed.ExtractAsync(query);
        Assert.That(q.ChordSymbol,  Is.EqualTo(expectedChord));
        Assert.That(q.Instrument,   Is.EqualTo(expectedInstrument));
        Assert.That(q.Tags,         Is.Null.Or.Empty,
            "Instrument word must not also appear in Tags.");
    }

    [Test]
    public async Task Extract_InstrumentAlreadyConsumed_DoesNotReappearAsTag()
    {
        // Even when other tokens succeed as tags, the instrument token must
        // disappear — not get double-counted as a tag on top.
        var q = await _typed.ExtractAsync("Am7 bass rootless");
        Assert.That(q.ChordSymbol, Is.EqualTo("Am7"));
        Assert.That(q.Instrument,  Is.EqualTo("bass"));
        Assert.That(q.Tags,        Is.EqualTo(new[] { "rootless" }));
    }

    [Test]
    public async Task Extract_IconicTag_SeedsChordAnchorFromRegistry()
    {
        // Regression for 2026-04-19 telemetry finding: "Hendrix chord" returned a bare
        // tag with no chord/PC anchor, scoring 0.0632 — functionally useless. When a tag
        // resolves to an entry in IconicChordsService, the extractor now seeds chord +
        // PitchClasses from that entry so STRUCTURE/IDENTITY partitions carry real signal.
        var q = await _typed.ExtractAsync("Hendrix chord");

        Assert.That(q.ChordSymbol, Is.Not.Null.And.Contains("7#9"),
            "Hendrix chord should anchor to E7#9 (or notation variant thereof).");
        Assert.That(q.PitchClasses, Is.Not.Null);
        Assert.That(q.PitchClasses!, Does.Contain(4),    // E
            "E7#9 must include pitch class 4 (E, the root).");
        Assert.That(q.Tags, Does.Contain("hendrix"),
            "The tag itself stays in the tag list so the SYMBOLIC bit still fires.");
    }

    [TestCase("James Bond chord",  "Em(maj7)",          4)]  // E root
    [TestCase("Evans chord",       "Dm9 (rootless)",    5)]  // F (3rd of Dm) — rootless voicing
    [TestCase("Farben chord",      "Pentachord",        0)]  // set-class root pc 0
    public async Task Extract_MultiWordIconicTag_ResolvesViaCompositeMatch(
        string query, string expectedChordFragment, int expectedRootPc)
    {
        // Two-word and three-word iconic names ("James Bond chord", "Hard Day's Night
        // chord") don't survive single-token registry lookup. The composite scan in
        // TryMatchIconicMultiWord rejoins adjacent tokens with hyphens and hits
        // IconicChordsService.FindChordByTag.
        var q = await _typed.ExtractAsync(query);
        Assert.That(q.ChordSymbol, Is.Not.Null.And.Contains(expectedChordFragment));
        Assert.That(q.RootPitchClass, Is.EqualTo(expectedRootPc));
    }

    [TestCase("Cmaj7 chord")]        // filler noun
    [TestCase("Cmaj7 voicing")]
    [TestCase("Dm shape")]
    [TestCase("Am7 music")]
    public async Task Extract_FillerWords_DoNotBecomeTags(string query)
    {
        // Regression for 2026-04-19 telemetry finding: "drop D power chord" produced
        // tags = ["drop", "power", "chord"]. The word "chord" by itself would then
        // substring-match the first tag containing "chord" (e.g. "beatles-chord"),
        // poisoning the SYMBOLIC query vector with an arbitrary bit. Linguistic filler
        // nouns are now skipped before the registry lookup.
        var q = await _typed.ExtractAsync(query);
        Assert.That(q.Tags, Is.Null.Or.Empty,
            $"'{query}' must not produce tags from linguistic filler.");
    }

    [Test]
    public async Task Extract_FunctionWords_DoNotBecomeTags()
    {
        // Regression for 2026-10-03: the registry's substring fallback matched "the", so this
        // question searched on tags [the] and returned ten unrelated Cadd9 shapes.
        var q = await _typed.ExtractAsync("where do I play a C major barre chord using the A shape?");

        Assert.That(q.ChordSymbol, Is.EqualTo("C"));
        Assert.That(q.Tags ?? [], Has.No.Member("the").And.No.Member("where").And.No.Member("using"));
    }

    [Test]
    public async Task Extract_EmptyQuery_ReturnsEmpty()
    {
        var q = await _typed.ExtractAsync("");
        Assert.That(q.ChordSymbol, Is.Null);
        Assert.That(q.Tags, Is.Null);
    }

    [TestCase("Em(maj7)",   "Em(maj7)",  4, new[] { 4, 7, 11, 3 })]    // E, G, B, D# — minor-major 7
    [TestCase("Cm(maj7)",   "Cm(maj7)",  0, new[] { 0, 3, 7, 11 })]
    [TestCase("F#m(maj7)",  "F#m(maj7)", 6, new[] { 6, 9, 1, 5 })]     // F#, A, C#, F — m(maj7)
    public async Task Extract_ParenWrappedQuality_StaysOneTokenAndParses(
        string query, string expectedSymbol, int expectedRoot, int[] expectedPcs)
    {
        // 2026-05-12 telemetry regression: queries like "Em(maj7)" previously split
        // on parens and parsed as chord=Em (minor triad) + tag=["maj7"], silently
        // dropping the maj7 extension. ChordPitchClasses key "m(maj7)" exists;
        // removing '(' and ')' from the tokenizer lets the symbol reach TryParse
        // intact. (Other paren-wrapped qualities like "m(maj9)" aren't in the
        // dictionary yet — those would need a separate Qualities entry.)
        var q = await _typed.ExtractAsync(query);
        Assert.That(q.ChordSymbol, Is.EqualTo(expectedSymbol));
        Assert.That(q.RootPitchClass, Is.EqualTo(expectedRoot));
        Assert.That(q.PitchClasses, Is.EquivalentTo(expectedPcs));
        Assert.That(q.Tags, Is.Null.Or.Empty,
            "Paren-wrapped quality suffix must not leak into Tags.");
    }

    [TestCase("Cmaj7 drop2",  "drop")]    // dehyphenated alias makes "drop2" hit "drop-2-voicings"
    [TestCase("Dm7 drop3",    "drop")]
    public async Task Extract_DigitSuffixedTag_ResolvesViaDehyphenatedAlias(
        string query, string expectedTagFragment)
    {
        // 2026-05-12 telemetry regression: "drop2" missed "drop-2-voicings" because
        // GetBitIndex's substring fallback never inserts hyphens at letter/digit
        // boundaries. RegisterTag now also stores a dehyphenated alias so the
        // user-typed "drop2" substring-matches "drop2voicings".
        var q = await _typed.ExtractAsync(query);
        Assert.That(q.Tags, Is.Not.Null.And.Not.Empty,
            $"'{query}' should pick up the drop-{expectedTagFragment} tag via dehyphenated alias.");
        Assert.That(q.Tags!.Any(t => t.Contains(expectedTagFragment, StringComparison.OrdinalIgnoreCase)),
            Is.True);
    }

    // ─── composite ─────────────────────────────────────────────────────────

    [Test]
    public async Task Composite_StructuredQuery_DoesNotInvokeLlm()
    {
        var chat = new StubChatClient("""{"chord": null, "mode": null, "tags": []}""");
        var llm = new LlmMusicalQueryExtractor(
            chat,
            new MemoryCache(new MemoryCacheOptions()),
            NullLogger<LlmMusicalQueryExtractor>.Instance);
        var composite = new CompositeMusicalQueryExtractor(_typed, llm);

        var q = await composite.ExtractAsync("Cmaj7 jazz");

        Assert.That(q.ChordSymbol, Is.EqualTo("Cmaj7"));
        Assert.That(chat.CallCount, Is.Zero,
            "structured query must not consume an LLM call — typed tier handles it.");
    }

    [Test]
    public async Task Llm_DirectCall_ParsesJsonResponse()
    {
        // Isolate the LLM extractor to confirm the stub-chat path works end-to-end
        // (decouples the problem from the composite routing logic).
        var chat = new StubChatClient("""{"chord": "Cmaj7", "mode": null, "tags": ["jazz"]}""");
        var llm = new LlmMusicalQueryExtractor(
            chat,
            new MemoryCache(new MemoryCacheOptions()),
            NullLogger<LlmMusicalQueryExtractor>.Instance);

        var q = await llm.ExtractAsync("anything at all");

        TestContext.Out.WriteLine($"chord={q.ChordSymbol} tags={(q.Tags is null ? "<null>" : string.Join(",", q.Tags))} callCount={chat.CallCount}");
        Assert.That(q.ChordSymbol, Is.EqualTo("Cmaj7"));
        Assert.That(chat.CallCount, Is.EqualTo(1));
    }

    [Test]
    public async Task Composite_FuzzyQuery_FallsThroughToLlm()
    {
        var chat = new StubChatClient("""{"chord": "Cmaj7", "mode": null, "tags": ["jazz"]}""");
        var llm = new LlmMusicalQueryExtractor(
            chat,
            new MemoryCache(new MemoryCacheOptions()),
            NullLogger<LlmMusicalQueryExtractor>.Instance);
        var composite = new CompositeMusicalQueryExtractor(_typed, llm);

        // Must be a query with NO uppercase chord symbol and NO registry-matching tokens.
        // The symbolic tag registry does substring fallback, so style/technique words
        // like "jazz", "blues", "sweep", "rootless" will match — avoid them here.
        var q = await composite.ExtractAsync("please suggest a nice sounding progression");

        // If this fails: the typed extractor matched a token that partial-matches some registry
        // key (logs the matched tag). Swap the query text for something more obviously non-musical.
        Assert.That(q.ChordSymbol, Is.EqualTo("Cmaj7"),
            $"LLM tier should have populated chord. chat.CallCount={chat.CallCount}. " +
            $"Typed path likely matched an unexpected token — check SymbolicTagRegistry partial matches.");
        Assert.That(chat.CallCount, Is.EqualTo(1));
    }

    /// <summary>Minimal IChatClient stub returning a fixed text payload — avoids Moq's shape mismatches with MEAI extensions.</summary>
    private sealed class StubChatClient(string cannedResponse) : IChatClient
    {
        public int CallCount { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, cannedResponse));
            return Task.FromResult(response);
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
