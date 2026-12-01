namespace GA.Business.ML.Agents.Language;

using System.Text.Json;
using Microsoft.Extensions.AI;

/// <summary>
/// Translates with the chat model. Only a message that <see cref="QueryLanguage"/> does not read
/// as English costs a call. A failed call leaves the text as written: the message then reaches
/// the cascade untranslated, as it did before translation existed.
/// </summary>
public sealed class LlmChatTranslator(IChatClient chatClient, ILogger<LlmChatTranslator> logger) : IChatTranslator
{
    private const string ToEnglishInstructions =
        """
        You translate a guitarist's chat message into English for a music-theory assistant.
        Reply with JSON only: {"language": "<the message's language, named in English, e.g. French>", "english": "<the message in English>"}.
        In the translation:
        - keep chord symbols (Am7, G/B, Cmaj7), tab, fret diagrams (x32010) and numbers exactly as written;
        - write note and key names as letters: Do→C, Ré→D, Mi→E, Fa→F, Sol→G, La→A, Si→B, bémol→b, dièse→#, so "Ré majeur" becomes "D major";
        - translate the question faithfully; do not answer it.
        """;

    private static string FromEnglishInstructions(string language) =>
        $"""
        Translate the music-theory answer you are given into {language}, for a guitarist.
        Keep chord symbols, note letters, numbers, tab, fret diagrams and the Markdown formatting exactly.
        Reply with the translation only.
        """;

    public async Task<TranslatedMessage?> ToEnglishAsync(string message, CancellationToken cancellationToken = default)
    {
        if (QueryLanguage.LooksEnglish(message)) return null;
        try
        {
            var response = await chatClient.GetResponseAsync(
                [new ChatMessage(ChatRole.System, ToEnglishInstructions), new ChatMessage(ChatRole.User, message)],
                new ChatOptions { MaxOutputTokens = 600 },
                cancellationToken).ConfigureAwait(false);
            return Parse(response.Text);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Translation to English failed; the message stays as written");
            return null;
        }
    }

    public async Task<string> FromEnglishAsync(string answer, string language, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(answer) || !QueryLanguage.LooksEnglish(answer)) return answer;
        try
        {
            var response = await chatClient.GetResponseAsync(
                [new ChatMessage(ChatRole.System, FromEnglishInstructions(language)), new ChatMessage(ChatRole.User, answer)],
                new ChatOptions { MaxOutputTokens = 2000 },
                cancellationToken).ConfigureAwait(false);
            // A translation cut off at the output limit would replace the whole answer with part of it.
            if (response.FinishReason == ChatFinishReason.Length)
            {
                logger.LogWarning("Translation of the answer into {Language} was cut off; it stays in English", language);
                return answer;
            }

            return string.IsNullOrWhiteSpace(response.Text) ? answer : response.Text.Trim();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Translation of the answer into {Language} failed; it stays in English", language);
            return answer;
        }
    }

    /// <summary>The model's JSON, also when wrapped in a code fence; null when it says English or is unreadable.</summary>
    internal static TranslatedMessage? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        try
        {
            using var doc = JsonDocument.Parse(text[start..(end + 1)]);
            var root = doc.RootElement;
            var language = root.TryGetProperty("language", out var l) ? l.GetString() : null;
            var english = root.TryGetProperty("english", out var e) ? e.GetString() : null;
            if (string.IsNullOrWhiteSpace(language) || string.IsNullOrWhiteSpace(english)) return null;
            return language.Equals("English", StringComparison.OrdinalIgnoreCase)
                ? null
                : new TranslatedMessage(language.Trim(), english.Trim());
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
