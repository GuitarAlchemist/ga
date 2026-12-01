namespace GA.Domain.Services.Chords.Parsing;

/// <summary>
///     Where a chord symbol or note name may start and end inside chat text, in any script.
///     Use <see cref="Start"/> and <see cref="End"/> around a chord pattern instead of <c>\b</c>.
/// </summary>
/// <remarks>
///     <c>\b</c> treats CJK, Arabic and Hangul letters as word characters. Chinese and Japanese are
///     written without spaces, so in "和弦C、Am、F、G是什么调" the first and last chords had no word
///     boundary and were not read. These boundaries reject only Latin and Greek letters, digits and
///     <c>_</c>, the characters that can extend a chord symbol or make it part of a word ("Am" in
///     "Amazing", "A" in "Aéroport"). A letter of another script (<c>\p{Lo}</c>) is a separator.
///     ø and Δ are Latin and Greek letters, so <see cref="End"/> still keeps "Cø7" and "CΔ7" whole.
/// </remarks>
public static class ChordMentionBoundary
{
    private const string WordCharacter = @"[\p{Lu}\p{Ll}\p{Lt}\p{Lm}\p{Nd}_]";

    /// <summary>The previous character, if any, does not continue a word.</summary>
    public const string Start = "(?<!" + WordCharacter + ")";

    /// <summary>The next character, if any, does not continue a word.</summary>
    public const string End = "(?!" + WordCharacter + ")";
}
