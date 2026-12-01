namespace GA.Business.ML.Agents.Skills;

using GA.Business.ML.Agents.Plugins;
using GA.Business.ML.Extensions;
using Microsoft.Extensions.Logging;

/// <summary>
/// Walks through the circle of fifths — key signatures, perfect-fifth
/// relationships, the order of sharps and flats, and the practical use for
/// navigation between keys. A reference skill: the LLM answers the question from
/// <c>skills/circle-of-fifths/SKILL.md</c>; one key's signature is answered directly
/// from the domain.
/// </summary>
/// <remarks>
/// It was a catalog skill that returned the whole page, so "How do I use the circle of fifths to
/// find the chords in a key?" got the page without the method (chatbot eval 2026-11-27).
/// </remarks>
[GuitarAlchemist.Registry.GaSkill("CircleOfFifths", "theory")]
public sealed class CircleOfFifthsSkill(
    IMcpToolsProvider toolsProvider,
    IChatClientFactory chatClientFactory,
    ILoggerFactory loggerFactory)
    : SkillMdDrivenWrapperBase(toolsProvider, chatClientFactory, loggerFactory)
{
    protected override string SkillFolderName      => "circle-of-fifths";
    protected override string ResponseAgentId      => AgentIds.Theory;
    protected override string DegradedResponseText =>
        "The circle of fifths arranges the twelve major keys so each clockwise step is a perfect fifth up. Each step adds one sharp (clockwise) or one flat (counter-clockwise). C major sits at the top with no sharps or flats.";

    public override string Name        => "CircleOfFifths";
    public override string Description =>
        "Explains the circle of fifths: key signatures, the order of sharps " +
        "(F C G D A E B) and flats (B E A D G C F), enharmonic equivalents at " +
        "the bottom, and practical use for modulation and finding a key's chords.";

    public override IReadOnlyList<string> ExamplePrompts =>
    [
        "Explain the circle of fifths",
        "How do key signatures work?",
        "What's the order of sharps in key signatures?",
        "Why do some keys have flats and others sharps?",
        "How many sharps does D major have?",
        "Walk me through the circle of fourths",
        // "Across the circle from [key]" / "[direction] around the circle"
        // pattern — was losing to KeyIdentificationSkill because the
        // tail "from D" read as identifying a key. Added 2026-05-12 to
        // close co-4 misroute. The "circle" word is the discriminator —
        // these examples make sure it dominates the embedding.
        "What key is across the circle from D?",
        "Across the circle from G major",
        "What's opposite C on the circle of fifths?",
        "Move three positions clockwise on the circle",
    ];

    /// <summary>
    /// "How many sharps are in the key of A major?" gets the key's signature, not the whole page:
    /// the router sends such questions here as well as to <see cref="RelativeKeySkill"/>.
    /// </summary>
    protected override AgentResponse? TryAnswerDirectly(string message) =>
        KeySignatureAnswers.TryAnswer(message, out var answer, out var evidence)
            ? new AgentResponse
            {
                AgentId    = AgentIds.Theory,
                Result     = answer,
                Confidence = 1.0f,
                Evidence   = ["Source: domain key signatures (KeySignatureAnswers)", evidence],
            }
            : null;
}
