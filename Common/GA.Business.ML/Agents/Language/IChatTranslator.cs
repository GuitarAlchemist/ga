namespace GA.Business.ML.Agents.Language;

/// <summary>A chat message read in English, and the language it was written in.</summary>
/// <param name="Language">The language's English name, e.g. "French".</param>
/// <param name="English">The message in English, with note and key names as letters.</param>
public sealed record TranslatedMessage(string Language, string English);

/// <summary>
/// Lets the deterministic skills, whose parsers and answers are English, serve a message in any
/// language: the message is read in English, and an English answer is written back in the
/// user's language.
/// </summary>
public interface IChatTranslator
{
    /// <summary>The message in English, or null when it is English or cannot be translated.</summary>
    Task<TranslatedMessage?> ToEnglishAsync(string message, CancellationToken cancellationToken = default);

    /// <summary>The answer in <paramref name="language"/>; the answer itself when it is not English or cannot be translated.</summary>
    Task<string> FromEnglishAsync(string answer, string language, CancellationToken cancellationToken = default);
}

/// <summary>The translator when translation is off: every message stays as written.</summary>
public sealed class NoChatTranslation : IChatTranslator
{
    public Task<TranslatedMessage?> ToEnglishAsync(string message, CancellationToken cancellationToken = default) =>
        Task.FromResult<TranslatedMessage?>(null);

    public Task<string> FromEnglishAsync(string answer, string language, CancellationToken cancellationToken = default) =>
        Task.FromResult(answer);
}
