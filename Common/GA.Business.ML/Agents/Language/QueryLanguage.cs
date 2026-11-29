namespace GA.Business.ML.Agents.Language;

using System.Globalization;
using System.Text;

/// <summary>
/// Tells whether a chat message is English, without a model call, so only the others pay for a
/// translation. A message in a non-Latin script is not English; a Latin one is English unless it
/// holds more function words of another language than English ones, or accented letters and no
/// English word at all ("Ré majeur ?"). A message with no word to judge ("Cmaj7 voicings") counts
/// as English: chord symbols read the same in every language.
/// </summary>
public static class QueryLanguage
{
    private static readonly HashSet<string> EnglishWords =
    [
        "the", "is", "are", "and", "of", "to", "with", "for", "in", "on", "that", "this", "what",
        "which", "how", "why", "do", "does", "can", "should", "my", "me", "you", "your", "it", "from",
    ];

    // French, Spanish, Portuguese, German and Italian function words that are not English words.
    private static readonly HashSet<string> OtherWords =
    [
        "le", "la", "les", "des", "est", "une", "un", "pour", "avec", "dans", "et", "du", "que", "qui",
        "sur", "quelle", "quel", "quels", "quelles", "comment", "je", "tu", "il", "mon", "ma", "mes",
        "ce", "cette", "sont", "de", "en", "el", "los", "las", "es", "una", "por", "con", "para", "del",
        "qué", "cómo", "mi", "der", "die", "das", "ist", "und", "mit", "für", "ein", "eine", "wie",
        "ich", "os", "um", "uma", "com", "não", "como", "gli", "è", "per", "che",
    ];

    /// <summary>True when <paramref name="text"/> reads as English.</summary>
    public static bool LooksEnglish(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;

        var accented = false;
        foreach (var rune in text.EnumerateRunes())
        {
            if (!Rune.IsLetter(rune) || ChordSymbolLetters.Contains(rune.Value)) continue;
            if (rune.Value > 0x024F) return false; // beyond Latin Extended-B: Han, Arabic, Cyrillic, Greek...
            if (rune.Value > 0x007F) accented = true;
        }

        int english = 0, other = 0;
        foreach (var word in text.ToLower(CultureInfo.InvariantCulture)
                     .Split(Separators, StringSplitOptions.RemoveEmptyEntries))
        {
            if (EnglishWords.Contains(word)) english++;
            else if (OtherWords.Contains(word)) other++;
        }

        if (other > english) return false;
        return !(accented && english == 0);
    }

    // Letters that chord symbols and answers use as symbols: Δ (maj7, and "Δ L1" in ICV answers),
    // ø and Ø (half-diminished), º (diminished, beside the ° sign, which is not a letter).
    private static readonly HashSet<int> ChordSymbolLetters = ['Δ', 'ø', 'Ø', 'º'];

    private static readonly char[] Separators =
        [' ', '\t', '\n', '\r', ',', '.', ';', ':', '!', '?', '(', ')', '"', '\'', '’', '¿', '¡', '«', '»', '-'];
}
