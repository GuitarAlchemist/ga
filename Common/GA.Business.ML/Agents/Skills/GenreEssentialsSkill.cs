namespace GA.Business.ML.Agents.Skills;

using System.Text;

/// <summary>
/// Explains the harmonic, melodic, rhythmic, and timbral signatures of common
/// genres (blues, jazz, pop, folk, modal, country, rock). Catalog skill (see
/// <see cref="CatalogSkillBase"/>): body is loaded from
/// <c>skills/genre-essentials/SKILL.md</c>, zero LLM calls.
/// </summary>
[GuitarAlchemist.Registry.GaSkill("GenreEssentials", "catalog")]
public sealed class GenreEssentialsSkill(ILogger<GenreEssentialsSkill> logger) : CatalogSkillBase(logger)
{
    public override string Name        => "GenreEssentials";
    public override string Description =>
        "Returns harmonic / melodic / rhythmic / timbral signatures for blues, " +
        "jazz, pop, folk, modal, country, and rock. Catalog answer; the user " +
        "learns what makes a genre sound like itself. No LLM call.";

    // PR (post-baseline-2026-05-11) — rewrote examples to anchor on the
    // "essential / must-know / starter / key X for Y-genre" surface shape
    // that the labeled eval corpus uses. The prior set led to F1=0.00 on
    // this intent because the embeddings matched "what makes blues sound
    // like blues" against `chordinfo` and `beginnerchords` more strongly
    // than the user's actual ask pattern. New set explicitly carries:
    //   - the "essential / must-know / starter / key chords" surface,
    //   - the genre token (blues, jazz, country, rock, funk, pop, folk),
    //   - the "for / in" preposition that the labeled corpus uses.
    public override IReadOnlyList<string> ExamplePrompts =>
    [
        "essential chords for blues guitar",
        "essential scales for jazz guitar",
        "must-know progressions for rock",
        "country guitar starter chords",
        "key chords in funk music",
        "essential harmony for pop songs",
        "what defines blues harmony",
        "common chords in folk music",
    ];

    protected override string FolderName => "genre-essentials";
    protected override string Fallback   =>
        "Genres are defined by harmony, melody, rhythm, and timbre. Blues uses 12-bar I7-IV7-V7 forms; jazz uses extended chords and ii-V-I cadences; pop favours diatonic 4-chord loops like I-V-vi-IV; modal music vamps on one chord with characteristic intervals.";

    /// <summary>
    /// "I want to jam over a 12-bar blues in A. What are the chords?" gets the chords of that blues,
    /// not the genre page, which only gives the form in Roman numerals (session eval 2026-12-01).
    /// A minor blues ("in A minor") gets i m7 – iv m7 – V7 (Am7 – Dm7 – E7), not dominant sevenths.
    /// </summary>
    protected override AgentResponse? TryAnswerDirectly(string message)
    {
        if (BluesForm.Find(message) is not { } blues) return null;

        var bars = BluesForm.Bars(blues);
        var sb = new StringBuilder();
        sb.AppendLine(blues.Minor
            ? $"A 12-bar minor blues in **{blues.Name}** uses **{blues.I}** (i m7), **{blues.IV}** (iv m7) " +
              $"and **{blues.V}** (V7)."
            : $"A 12-bar blues in **{blues.Key}** uses three dominant-seventh chords: **{blues.I}** (I7), " +
              $"**{blues.IV}** (IV7) and **{blues.V}** (V7).");
        sb.AppendLine();
        sb.AppendLine($"- Bars 1–4: {string.Join(" | ", bars.Take(4))}");
        sb.AppendLine($"- Bars 5–8: {string.Join(" | ", bars.Skip(4).Take(4))}");
        sb.AppendLine($"- Bars 9–12: {string.Join(" | ", bars.Skip(8))}");
        sb.AppendLine();
        sb.AppendLine(blues.Minor
            ? $"{blues.V} comes from {blues.Key} harmonic minor: its third, {blues.LeadingTone}, is the leading tone " +
              $"that pulls back to {blues.Key}, which makes it the common choice (as in \"The Thrill Is Gone\"). " +
              $"**{blues.V[..^1]}m7**, the v of {blues.Key} natural minor, is a softer variant. The {blues.V} in " +
              $"bar 12 is the turnaround that leads back to bar 1."
            : $"A common variant, the quick change, plays {blues.IV} in bar 2. The {blues.V} in bar 12 is the " +
              $"turnaround that leads back to bar 1.");

        return new AgentResponse
        {
            AgentId    = AgentIds.Theory,
            Result     = sb.ToString().TrimEnd(),
            Confidence = 1.0f,
            Evidence   = [blues.Minor
                ? $"12-bar minor blues in {blues.Name}: i m7 {blues.I}, iv m7 {blues.IV}, V7 {blues.V}"
                : $"12-bar blues in {blues.Key}: I7 {blues.I}, IV7 {blues.IV}, V7 {blues.V}"],
        };
    }
}
