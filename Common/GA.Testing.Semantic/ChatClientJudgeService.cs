namespace GA.Testing.Semantic;

using System.Text.Json;
using Microsoft.Extensions.AI;

/// <summary>
///     Implementation of IJudgeService over any <see cref="IChatClient" />; the provider is chosen by
///     whoever builds the client (see <see cref="AssertAi.AutoConfigureJudge" />).
///     Asks for JSON output when the provider supports it.
/// </summary>
public class ChatClientJudgeService(IChatClient chatClient) : IJudgeService
{
    public async Task<JudgeResult> EvaluateAsync(string text, string prompt, string rubric,
        CancellationToken cancellationToken = default)
    {
        var systemPrompt =
            $"{prompt}\n\n" +
            $"You are an AI Judge. Evaluate the following text against the provided rubric.\n" +
            $"TEXT TO EVALUATE:\n\"\"\"\n{text}\n\"\"\"\n\n" +
            $"RUBRIC:\n{rubric}\n\n" +
            $"Response Format: You MUST return a JSON object with exactly three fields:\n" +
            $"1. \"isPassing\": (boolean)\n" +
            $"2. \"rationale\": (string explanation)\n" +
            $"3. \"confidence\": (float between 0 and 1)\n";

        var response = await chatClient.GetResponseAsync(
            [new ChatMessage(ChatRole.User, systemPrompt)],
            new ChatOptions { ResponseFormat = ChatResponseFormat.Json },
            cancellationToken);
        var content = response.Text;

        try
        {
            var result = JsonSerializer.Deserialize<JudgeResultJson>(ExtractJson(content),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            return new(result?.IsPassing ?? false, result?.Rationale ?? "No rationale provided",
                result?.Confidence ?? 0);
        }
        catch (JsonException ex)
        {
            return new(false, $"Failed to parse judge JSON: {ex.Message}. Raw content: {content}", 0);
        }
    }

    /// <summary>
    ///     Drops a <c>```json … ```</c> or <c>``` … ```</c> fence, then keeps the outermost <c>{…}</c>
    ///     (the extraction <c>ChatClientTextGenerator</c> uses). A reply with no object is returned
    ///     unchanged, so it parses or fails exactly as before. Providers that ignore
    ///     <see cref="ChatOptions.ResponseFormat" /> (the Anthropic adapter does) often wrap the JSON.
    /// </summary>
    private static string ExtractJson(string reply)
    {
        var text = reply.Trim();
        var fenceStart = text.IndexOf("```", StringComparison.Ordinal);
        if (fenceStart >= 0)
        {
            var bodyStart = text.IndexOf('\n', fenceStart);
            var fenceEnd = bodyStart < 0 ? -1 : text.IndexOf("```", bodyStart, StringComparison.Ordinal);
            if (fenceEnd > bodyStart)
            {
                text = text[(bodyStart + 1)..fenceEnd];
            }
        }

        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        return start >= 0 && end > start ? text[start..(end + 1)] : text;
    }

    private record JudgeResultJson(bool IsPassing, string Rationale, double Confidence);
}
