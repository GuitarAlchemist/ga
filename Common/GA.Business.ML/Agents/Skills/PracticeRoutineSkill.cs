namespace GA.Business.ML.Agents.Skills;

using GA.Business.ML.Agents.Plugins;
using GA.Business.ML.Extensions;
using Microsoft.Extensions.Logging;

/// <summary>
/// Suggests a structured practice routine for a stated goal — jazz comping,
/// soloing, ear training, fingerstyle technique, etc. A reference skill: the LLM
/// answers the question from the templates in <c>skills/practice-routine/SKILL.md</c>.
/// </summary>
/// <remarks>
/// It was a catalog skill that returned the whole page for any question, so "I have 30 minutes,
/// how should I split it?" or "explain the first exercise" got the same six templates (chatbot
/// eval 2026-11-27: free-improv-progress, free-practice-routine-30, conv-practice-then-detail).
/// </remarks>
[GuitarAlchemist.Registry.GaSkill("PracticeRoutine", "theory")]
public sealed class PracticeRoutineSkill(
    IMcpToolsProvider toolsProvider,
    IChatClientFactory chatClientFactory,
    ILoggerFactory loggerFactory)
    : SkillMdDrivenWrapperBase(toolsProvider, chatClientFactory, loggerFactory)
{
    protected override string SkillFolderName      => "practice-routine";
    protected override string ResponseAgentId      => AgentIds.Theory;
    protected override string DegradedResponseText =>
        "Practice routines should match your goal: jazz comping, improvisation, ear training, fingerstyle, repertoire, or technique. Pick a 15-30 minute daily slot you can sustain rather than the time you'd ideally like.";

    public override string Name        => "PracticeRoutine";
    public override string Description =>
        "Builds a practice plan for guitar/piano goals — jazz comping, soloing, " +
        "ear training, fingerstyle, repertoire, barre technique — from verified " +
        "templates with daily timings and drills, fitted to the time and goal asked.";

    // PR (post-baseline-2026-05-11) — expanded to cover the "schedule" /
    // "outline" / "daily" / "minute" surface that the labeled eval corpus
    // uses. The prior set led to 3/5 prompts falling BELOW the router's
    // 0.65 confidence threshold (returning "(none)") because "20 minute
    // practice routine" / "30 minute practice schedule" / "daily practice
    // outline" don't share enough lexical signal with the previous
    // "routine / plan / drill / exercises" wording.
    public override IReadOnlyList<string> ExamplePrompts =>
    [
        "give me a 20 minute practice routine",
        "build a 30 minute practice schedule",
        "daily practice outline for guitar",
        "what's a good practice plan for improvisation",
        "give me a practice routine for jazz comping",
        "weekly practice plan for fingerstyle",
        // PR #178 review (LOW): keep one example for the "what should I
        // practice [today|first|now]" temporal-instruction shape. Without
        // it, beginnerchords' "first chords to learn" centroid wins.
        "what should I practice today",
        "drill for barre chords",
        "exercises for soloing over changes",
    ];
}
