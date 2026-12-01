namespace GA.Business.ML.Tests.Unit;

using GA.Business.ML.Agents.Skills;
using GA.Domain.Services.Atonal.Grothendieck;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

/// <summary>
/// Pins <see cref="GA.Business.ML.Agents.AgentResponse.Declined"/>: a skill reached by a
/// message without its input shape declines so the orchestrator can answer elsewhere, while a
/// recognized but unresolvable request keeps its deterministic error.
/// </summary>
/// <remarks>The declining prompts are follow-ups that the live 2026-09-13 router sent to these skills.</remarks>
[TestFixture]
public sealed class SkillDeclineTests
{
    [Test]
    public async Task Capo_MessageWithoutCapoPhrase_Declines()
    {
        var response = await new CapoSkill(NullLogger<CapoSkill>.Instance)
            .ExecuteAsync("Describe his playing style in two sentences.");

        Assert.That(response.Declined, Is.True);
    }

    [Test]
    public async Task Capo_RecognizedButOutOfRangeFret_DoesNotDecline()
    {
        var response = await new CapoSkill(NullLogger<CapoSkill>.Instance)
            .ExecuteAsync("I play a C shape with capo 25, what does it sound like?");

        Assert.That(response.Declined, Is.False, response.Result);
    }

    [Test]
    public async Task RememberThis_MessageWithoutRememberPhrase_Declines()
    {
        var response = await new RememberThisSkill(NullLogger<RememberThisSkill>.Instance)
            .ExecuteAsync("What is my name, and who is my favorite guitarist?");

        Assert.That(response.Declined, Is.True);
    }

    [Test]
    public async Task KeyIdentification_MessageWithoutChords_Declines()
    {
        var response = await new KeyIdentificationSkill(Mock.Of<IChatClient>(), NullLogger<KeyIdentificationSkill>.Instance)
            .ExecuteAsync("Which key did I say I am composing in? Answer in one sentence.");

        Assert.That(response.Declined, Is.True);
    }

    // Long sessions (2026-11-29): "I'm playing Am F C G over and over." then "What key am I in?"
    // declined here, and the voicing agent answered with wrong Roman numerals. The progression
    // of an earlier user turn is the one asked about.
    [Test]
    public async Task KeyIdentification_FollowUpWithoutChords_UsesTheEarlierProgression()
    {
        var chat = new Mock<IChatClient>();
        chat.Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, "not json")));
        GA.Business.ML.Agents.ChatHistoryTurn[] history =
        [
            new("user", "I'm playing Am F C G over and over."),
            new("assistant", "That loop fits A minor and C major."),
        ];
        GA.Business.ML.Agents.IOrchestratorSkill skill =
            new KeyIdentificationSkill(chat.Object, NullLogger<KeyIdentificationSkill>.Instance);

        var response = await skill.ExecuteAsync("What key am I in?", history);

        Assert.Multiple(() =>
        {
            Assert.That(response.Declined, Is.False, response.Result);
            Assert.That(response.Evidence, Does.Contain("Chords analysed: Am, F, C, G"));
        });
    }

    // "The A section goes Cm7 F7 ..." also read "A" as an A major chord (live 2026-11-29): the
    // progression is the run of consecutive chords, not every capital letter in the sentence.
    [Test]
    public async Task KeyIdentification_FollowUp_TakesTheRunOfChordsNotAWordOfTheSentence()
    {
        var chat = new Mock<IChatClient>();
        chat.Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, "not json")));
        GA.Business.ML.Agents.ChatHistoryTurn[] history =
        [
            new("user", "I'm learning Autumn Leaves. The A section goes Cm7 F7 Bbmaj7 Ebmaj7 Am7b5 D7 Gm."),
            new("assistant", "This A section is in Bb major."),
        ];
        GA.Business.ML.Agents.IOrchestratorSkill skill =
            new KeyIdentificationSkill(chat.Object, NullLogger<KeyIdentificationSkill>.Instance);

        var response = await skill.ExecuteAsync("What key is it in?", history);

        Assert.That(response.Evidence, Does.Contain("Chords analysed: Cm7, F7, Bbmaj7, Ebmaj7, Am7b5, D7, Gm"));
    }

    [Test]
    public async Task KeyIdentification_FollowUpWithNoEarlierProgression_Declines()
    {
        GA.Business.ML.Agents.ChatHistoryTurn[] history =
        [
            new("user", "I'm writing a sad song."),
            new("assistant", "Minor keys suit that."),
        ];
        GA.Business.ML.Agents.IOrchestratorSkill skill =
            new KeyIdentificationSkill(Mock.Of<IChatClient>(), NullLogger<KeyIdentificationSkill>.Instance);

        var response = await skill.ExecuteAsync("What key am I in?", history);

        Assert.That(response.Declined, Is.True, response.Result);
    }

    // A skill whose required argument is absent declines instead of answering with its parse
    // error, so the turn continues to the LLM agent path. The first two prompts were answered
    // with the parse error on the live chat (2026-11-16).
    [Test]
    public async Task ChordSubstitution_MessageWithoutChordSymbol_Declines()
    {
        var response = await new ChordSubstitutionSkill(new GrothendieckService(), NullLogger<ChordSubstitutionSkill>.Instance)
            .ExecuteAsync("Explain modal interchange in two sentences.");

        Assert.That(response.Declined, Is.True, response.Result);
    }

    // A key named after "in" or "key of" is the context of the question, not a chord to
    // substitute. The first prompt was answered on the live chat (2026-11-17) with the ICV
    // neighbours of a C major triad.
    [TestCase("Explain modal interchange with one example in C major.")]
    [TestCase("Explain secondary dominants in the key of G.")]
    public async Task ChordSubstitution_KeyContextWithoutChord_Declines(string message)
    {
        var response = await new ChordSubstitutionSkill(new GrothendieckService(), NullLogger<ChordSubstitutionSkill>.Instance)
            .ExecuteAsync(message);

        Assert.That(response.Declined, Is.True, response.Result);
    }

    [TestCase("Alternative chord for F major in C", "**F**")]
    [TestCase("Suggest substitutions for G7 in a ii-V-I", "**G7**")]
    [TestCase("Tritone substitution for G7", "**G7**")]
    [TestCase("Substitutes for G7", "**G7**")]
    [TestCase("What can I play instead of Dm7?", "**Dm7**")]
    [TestCase("What can I play instead of Dm7 in C major?", "**Dm7**")]
    public async Task ChordSubstitution_ChordBesideKeyContext_Answers(string message, string source)
    {
        var response = await new ChordSubstitutionSkill(new GrothendieckService(), NullLogger<ChordSubstitutionSkill>.Instance)
            .ExecuteAsync(message);

        Assert.Multiple(() =>
        {
            Assert.That(response.Declined, Is.False, response.Result);
            Assert.That(response.Result, Does.StartWith($"Harmonic substitutions for {source}"));
        });
    }

    // A key is major or minor, so a seventh-chord symbol after "in" still names a chord
    // (Codex review on #911).
    [Test]
    public async Task ChordSubstitution_SeventhChordAfterIn_KeepsComparison()
    {
        var response = await new ChordSubstitutionSkill(new GrothendieckService(), NullLogger<ChordSubstitutionSkill>.Instance)
            .ExecuteAsync("Are the notes in G7 and Db7 related by a tritone substitution?");

        Assert.Multiple(() =>
        {
            Assert.That(response.Declined, Is.False, response.Result);
            Assert.That(response.Result, Does.StartWith("**G7** → **Db7** relationship analysis"));
        });
    }

    [Test]
    public async Task ChordInfo_MessageWithoutChordName_Declines()
    {
        // "Which common chords contain both E and G#?" used to decline here; issue #888 answers it
        // with the chords holding both notes, so this prompt names no chord and no note.
        var response = await new ChordInfoSkill(NullLogger<ChordInfoSkill>.Instance)
            .ExecuteAsync("Which common chords sound the saddest?");

        Assert.That(response.Declined, Is.True, response.Result);
    }

    [Test]
    public async Task FretSpan_MessageWithoutChordDiagram_Declines()
    {
        var response = await new FretSpanSkill(NullLogger<FretSpanSkill>.Instance)
            .ExecuteAsync("How hard is a barre chord to play for a beginner?");

        Assert.That(response.Declined, Is.True, response.Result);
    }

    [Test]
    public async Task FretSpan_DiagramWithoutPressedFret_DoesNotDecline()
    {
        var response = await new FretSpanSkill(NullLogger<FretSpanSkill>.Instance)
            .ExecuteAsync("What is the fret span of x00000?");

        Assert.That(response.Declined, Is.False, response.Result);
    }

    [Test]
    public async Task Interval_MessageWithoutTwoNotes_Declines()
    {
        var response = await new IntervalSkill(NullLogger<IntervalSkill>.Instance)
            .ExecuteAsync("Which interval sounds the most dissonant?");

        Assert.That(response.Declined, Is.True, response.Result);
    }

    [Test]
    public async Task Interval_PairWithNoStandardName_DoesNotDecline()
    {
        var response = await new IntervalSkill(NullLogger<IntervalSkill>.Instance)
            .ExecuteAsync("interval from B# to Fb");

        Assert.That(response.Declined, Is.False, response.Result);
    }

    [Test]
    public async Task ScaleInfo_MessageWithoutKeyName_Declines()
    {
        var response = await new ScaleInfoSkill(NullLogger<ScaleInfoSkill>.Instance)
            .ExecuteAsync("Which notes should I practice first on guitar?");

        Assert.That(response.Declined, Is.True, response.Result);
    }

    [Test]
    public async Task VoiceLeading_MessageWithoutTwoChords_Declines()
    {
        var response = await new VoiceLeadingSkill(NullLogger<VoiceLeadingSkill>.Instance)
            .ExecuteAsync("What does good voice leading mean when comping chords on guitar?");

        Assert.That(response.Declined, Is.True, response.Result);
    }

    [Test]
    public async Task VoiceLeading_TwoChords_DoesNotDecline()
    {
        var response = await new VoiceLeadingSkill(NullLogger<VoiceLeadingSkill>.Instance)
            .ExecuteAsync("voice leading from C to F");

        Assert.That(response.Declined, Is.False, response.Result);
    }

    // The article "a" is not a chord root: "a sus4 chord" names no chord, so the skill declines
    // instead of answering "A sus4 chord contains A, D, and E."
    [Test]
    public async Task ChordInfo_ArticleBeforeQuality_Declines()
    {
        var response = await new ChordInfoSkill(NullLogger<ChordInfoSkill>.Instance)
            .ExecuteAsync("What is a sus4 chord and how does it usually resolve?");

        Assert.That(response.Declined, Is.True, response.Result);
    }

    [TestCase("What notes are in a C major triad", "C, E, and G")]
    [TestCase("What is an A sus4 chord?", "A, D, and E")]
    public async Task ChordInfo_RootAfterArticle_Answers(string question, string notes)
    {
        var response = await new ChordInfoSkill(NullLogger<ChordInfoSkill>.Instance).ExecuteAsync(question);

        Assert.Multiple(() =>
        {
            Assert.That(response.Declined, Is.False, response.Result);
            Assert.That(response.Result, Does.Contain(notes));
        });
    }
}
