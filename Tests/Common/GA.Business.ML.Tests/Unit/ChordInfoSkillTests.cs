namespace GA.Business.ML.Tests.Unit;

using GA.Business.ML.Agents;
using GA.Business.ML.Agents.Skills;
using GA.Business.ML.Agents.Intents;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

/// <summary>
///     Note-set questions for <see cref="ChordInfoSkill"/>: a full note set names one chord, and a
///     partial one ("which chords contain both E and G#?") lists the common chords holding it (issue #888).
/// </summary>
[TestFixture]
public class ChordInfoSkillTests
{
    private static readonly ChordInfoSkill Skill = new(NullLogger<ChordInfoSkill>.Instance);

    [Test]
    public async Task ChordsContainingTwoNotes_ListsTheCommonChordsHoldingBoth()
    {
        var response = await Skill.ExecuteAsync("Which common chords contain both E and G#?");

        Assert.Multiple(() =>
        {
            Assert.That(response.Result, Does.Not.Contain("Could not parse"));
            Assert.That(response.Confidence, Is.EqualTo(1.0f));
            foreach (var chord in new[] { "**E**", "**C#m**", "**E7**", "**Emaj7**", "**C#m7**", "**Amaj7**" })
            {
                Assert.That(response.Result, Does.Contain(chord));
            }

            Assert.That(response.Result, Does.Not.Contain("**Em**"), "E minor has G, not G#");
            Assert.That(response.Result, Does.Not.Contain("**A**"), "A major has C#, E and A, but no G#");
        });
    }

    [Test]
    public async Task ChordsContainingNotes_SpellsEachChordFromItsRoot()
    {
        var response = await Skill.ExecuteAsync("Which chords contain both E and G#?");

        Assert.That(response.Result, Does.Contain("**Amaj7** (A C# E G#)"));
    }

    [Test]
    public async Task ChordsContainingNotes_ReadsArticlesAsWords()
    {
        var response = await Skill.ExecuteAsync("What chords have a C and an E in them?");

        Assert.Multiple(() =>
        {
            Assert.That(response.Result, Does.Contain("**C**"));
            Assert.That(response.Result, Does.Contain("**Am**"));
            Assert.That(response.Result, Does.Not.Contain("**A**"), "the article \"a\" is not the note A");
        });
    }

    // A question that says a named chord holds a note gets that claim checked first: "Why does a C
    // major chord contain an F sharp?" got only "C major chord contains C, E, and G." (chatbot eval
    // t2-wrong-premise, judge helpfulness 1 on 4 of 4 runs).
    [TestCase("Why does a C major chord contain an F sharp?",
        "It doesn't: a C major chord has no F#. C major chord contains C, E, and G.")]
    [TestCase("Does Cmaj7 have a B?",
        "Yes: B is the major seventh of a C major 7 chord. C major 7 chord contains C, E, G, and B.")]
    [TestCase("Why does a C minor chord have a D#?",
        "Not as spelled: a C minor chord has Eb, the same pitch as D#, as its minor third. C minor chord contains C, Eb, and G.")]
    [TestCase("Does an A minor chord include B flat?",
        "It doesn't: an A minor chord has no Bb. A minor chord contains A, C, and E.")]
    public async Task NamedChordWithAClaimedNote_ChecksTheClaimFirst(string prompt, string expected)
    {
        var response = await Skill.ExecuteAsync(prompt);

        Assert.That(response.Result, Is.EqualTo(expected));
    }

    // The diminished seventh of Cdim7 is spelled Bbb, which the root table does not read, so A
    // used to come back as absent (Codex on #950).
    [Test]
    public async Task ClaimedNote_MatchesADoubleFlatSpelling()
    {
        var response = await Skill.ExecuteAsync("Does Cdim7 have an A?");

        Assert.That(response.Result, Does.StartWith("Not as spelled: a C diminished 7 chord has Bbb, the same pitch as A, as its diminished seventh."));
    }

    [TestCase("What chord contains C E G?", "C major chord contains C, E, and G.")]
    [TestCase("What chord is F A C E", "F major 7 chord contains F, A, C, and E.")]
    public async Task FullNoteSet_StillNamesOneChord(string prompt, string expected)
    {
        var response = await Skill.ExecuteAsync(prompt);

        Assert.That(response.Result, Is.EqualTo(expected));
    }

    // A progression is not a question about one chord. The skill used to answer "G dominant 7 chord
    // contains G, B, D, and F." to a Chinese question about the key of Dm7, G7, Cmaj7.
    [TestCase("这些和弦Dm7，G7，Cmaj7在哪个调？")]
    [TestCase("请问A、E、F#m、D这个进行的调性是什么？")]
    [TestCase("What key is Dm7 G7 Cmaj7 in?")]
    public async Task Progression_IsDeclined(string prompt)
    {
        var response = await Skill.ExecuteAsync(prompt);

        Assert.That(response.Declined, Is.True, response.Result);
    }

    [TestCase("What notes are in a G chord in the key of C?", "G major chord contains G, B, and D.")]
    [TestCase("Cmaj7 和弦由哪些音组成？", "C major 7 chord contains C, E, G, and B.")]
    // The tones of a named chord are not a progression (Codex on #961).
    [TestCase("Does a C major chord contain C, E and G?", "C major chord contains C, E, and G.")]
    public async Task OneChordQuestion_NamingAnotherRoot_IsStillAnswered(string prompt, string expected)
    {
        var response = await Skill.ExecuteAsync(prompt);

        // A question that claims a note gets that claim checked first (#950): "Yes: C is the root
        // of a C major chord." The spelling still ends the answer.
        Assert.That(response.Result, Does.EndWith(expected));
    }

    // A plural question asks for every chord holding the notes, even when they also spell one chord.
    [Test]
    public async Task PluralQuestion_ListsEveryChordHoldingAFullNoteSet()
    {
        var response = await Skill.ExecuteAsync("Which common chords contain C E G?");

        Assert.Multiple(() =>
        {
            foreach (var chord in new[] { "**C**", "**C7**", "**Cmaj7**", "**Am7**" })
            {
                Assert.That(response.Result, Does.Contain(chord));
            }
        });
    }

    // Fsus2 and Csus4 share the notes C, F and G, but they are different chords; only the
    // symmetric chords (augmented, diminished seventh) are one chord under several roots.
    [Test]
    public async Task SuspendedChordsSharingNotes_AreBothListed()
    {
        var response = await Skill.ExecuteAsync("Which chords contain C and F?");

        Assert.Multiple(() =>
        {
            Assert.That(response.Result, Does.Contain("**Fsus2**"));
            Assert.That(response.Result, Does.Contain("**Csus4**"));
        });
    }

    // A quality word narrows the question ("minor chords", "seventh chords"); the list cannot
    // apply it, so the skill leaves the question alone rather than answer a broader one.
    [Test]
    [TestCase("Which minor chords contain C and E?")]
    [TestCase("Which seventh chords contain C E G?")]
    public async Task QualifiedContainmentQuestion_IsNotAnsweredWithEveryQuality(string question)
    {
        var response = await Skill.ExecuteAsync(question);

        Assert.Multiple(() =>
        {
            Assert.That(Skill.CanHandle(question), Is.False);
            Assert.That(response.Declined, Is.True, response.Result);
        });
    }

    [Test]
    public async Task SymmetricChords_AreListedOnce()
    {
        var response = await Skill.ExecuteAsync("Which chords contain both E and G#?");

        Assert.That(response.Result.Split("aug**").Length - 1, Is.EqualTo(1), response.Result);
    }

    // French chord-note questions (#991). Canonical pitches live in the evidence; the answer span is solfège.
    [TestCase("Quelles sont les notes de l'accord de la mineur ?", "A, C, E", "La, Do et Mi")]
    [TestCase("Et l'accord de ré mineur, quelles notes ?", "D, F, A", "Ré, Fa et La")]
    [TestCase("Quelles sont les notes de l’accord de do majeur ?", "C, E, G", "Do, Mi et Sol")]
    [TestCase("Les notes de l'accord de fa dièse mineur ?", "F#, A, C#", "Fa#, La et Do#")]
    // An excluded topic named only as context for the actual chord-note question.
    [TestCase("Je révise mes gammes. Quelles sont les notes de l’accord de la mineur ?", "A, C, E", "La, Do et Mi")]
    [TestCase("Sans capodastre, quelles sont les notes de l’accord de ré mineur ?", "D, F, A", "Ré, Fa et La")]
    public async Task AFrenchChordQuestion_AnswersExactlyTheThreeChordTones(string question, string canonical, string solfege)
    {
        var response = await Skill.ExecuteAsync(question);

        Assert.Multiple(() =>
        {
            Assert.That(Skill.CanHandle(question), Is.True);
            Assert.That(response.Declined, Is.False, response.Result);
            Assert.That(response.Evidence, Does.Contain($"Notes: {canonical}"));
            Assert.That(response.Result, Does.Contain($"contient {solfege}."));
            Assert.That(response.Result, Does.Not.Contain("gamme"));
        });
    }

    // A French scale request, or an article "la", is not a chord question.
    [TestCase("Quelles sont les notes de la gamme de la mineur ?")]
    [TestCase("Quelles sont les notes de la gamme de do majeur ?")]
    [TestCase("Les notes de la triade sont Ré et Fa")]
    public async Task AFrenchNonChordQuestion_IsNotCaptured(string question)
    {
        var response = await Skill.ExecuteAsync(question);

        Assert.That(response.Evidence, Has.None.StartsWith("Notes: D, F, A"));
        Assert.That(response.Result, Does.Not.Contain("contient"), response.Result);
    }

    // Keyword stub, not the semantic router: first skill whose CanHandle accepts the message answers.
    [Test]
    public async Task TheMixedLanguageFollowUp_IsAnsweredByTheChordSkillNotTheScaleSkill()
    {
        IOrchestratorSkill[] skills = [new ScaleInfoSkill(NullLogger<ScaleInfoSkill>.Instance), Skill];
        const string followUp = "Et l'accord de ré mineur, quelles notes ?";

        var chosen = skills.First(s => s.CanHandle(followUp));
        var response = await chosen.ExecuteAsync(followUp);

        Assert.Multiple(() =>
        {
            Assert.That(chosen, Is.SameAs(Skill));
            Assert.That(response.Evidence, Does.Contain("Notes: D, F, A"));
        });
    }

    // A named French chord is not a chord-note request: scale, fingering and capo questions decline (#991 review).
    [TestCase("Quelle gamme utiliser sur l'accord de la mineur ?")]
    [TestCase("Montre-moi un doigté pour l'accord de ré mineur.")]
    [TestCase("J'ai un capodastre en case 3 et je joue une forme d'accord de la mineur. Quel accord on entend ?")]
    [TestCase("Quelles notes de la gamme sur l'accord de la mineur ?")]
    [TestCase("Quelles sont les notes de l'accord de la mineur avec un capo en case 3 ?")]
    [TestCase("Donne-moi le renversement de l'accord de ré mineur.")]
    public async Task AFrenchChordNamedInANonNotesRequest_Declines(string question)
    {
        var response = await Skill.ExecuteAsync(question);

        Assert.Multiple(() =>
        {
            Assert.That(Skill.CanHandle(question), Is.False);
            Assert.That(response.Declined, Is.True, response.Result);
            Assert.That(response.Evidence, Has.None.StartsWith("Notes:"));
        });
    }

    private sealed class NoHints : IRoutingHintProvider
    {
        public IReadOnlyDictionary<string, float> GetDeltas(string query) => new Dictionary<string, float>();
    }

    // Production keyword fallback: real router and real skill intents, embedding backend down, no model call.
    [TestCase("Quelles sont les notes de l'accord de la mineur ?", "skill.chordinfo", "Notes: A, C, E")]
    [TestCase("Et l'accord de ré mineur, quelles notes ?", "skill.chordinfo", "Notes: D, F, A")]
    [TestCase("Je révise mes gammes. Quelles sont les notes de l’accord de la mineur ?", "skill.chordinfo", "Notes: A, C, E")]
    [TestCase("Sans capodastre, quelles sont les notes de l’accord de ré mineur ?", "skill.chordinfo", "Notes: D, F, A")]
    [TestCase("Quelle gamme utiliser sur l'accord de la mineur ?", null, null)]
    [TestCase("Quel est le renversement de l'accord de la mineur ?", null, null)]
    [TestCase("Montre-moi un doigté pour l'accord de ré mineur.", null, null)]
    [TestCase("J'ai un capodastre en case 3 et je joue une forme d'accord de la mineur. Quel accord on entend ?", null, null)]
    public async Task KeywordFallback_RoutesFrenchChordNotesOnly(string question, string? intentId, string? evidence)
    {
        var failing = new Mock<IEmbeddingGenerator<string, Embedding<float>>>();
        failing.Setup(e => e.GenerateAsync(
                It.IsAny<IEnumerable<string>>(),
                It.IsAny<EmbeddingGenerationOptions?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Connection refused"));
        var router = new SemanticIntentRouter(
            failing.Object,
            new NoHints(),
            NullLogger<SemanticIntentRouter>.Instance);
        var services = new ServiceCollection();
        foreach (IOrchestratorSkill skill in new IOrchestratorSkill[]
                 {
                     Skill,
                     new ScaleInfoSkill(NullLogger<ScaleInfoSkill>.Instance),
                     new CapoSkill(NullLogger<CapoSkill>.Instance),
                 })
        {
            services.AddSingleton<IIntent>(new GA.Business.Core.Orchestration.Intents.OrchestratorSkillIntent(skill));
        }

        var match = await router.RouteAsync(question, services.BuildServiceProvider());

        if (intentId is null)
        {
            Assert.That(match?.Intent.Id, Is.Not.EqualTo("skill.chordinfo"));
            return;
        }

        Assert.That(match, Is.Not.Null);
        Assert.That(match!.Value.Intent.Id, Is.EqualTo(intentId));
        var answer = await ((GA.Business.Core.Orchestration.Intents.OrchestratorSkillIntent)match.Value.Intent).ExecuteAsync(question);
        Assert.That(string.Join("|", answer.Evidence ?? []), Does.Contain(evidence));
    }
}
