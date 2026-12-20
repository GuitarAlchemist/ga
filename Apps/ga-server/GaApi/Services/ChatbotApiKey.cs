namespace GaApi.Services;

using System.Security.Cryptography;
using System.Text;

/// <summary>
///     The <c>X-Api-Key</c> check on the chatbot routes that are not anonymous
///     (<see cref="AnonymousChatbotApi" />), outside Development.
/// </summary>
public static class ChatbotApiKey
{
    /// <summary>
    ///     Whether <paramref name="sent" /> is exactly one value equal to <paramref name="configured" />.
    ///     No configured key matches nothing. The comparison takes the same time wherever the values differ.
    /// </summary>
    public static bool Matches(string? configured, Microsoft.Extensions.Primitives.StringValues sent) =>
        !string.IsNullOrEmpty(configured)
        && sent.Count == 1
        && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(sent[0] ?? string.Empty),
            Encoding.UTF8.GetBytes(configured));
}
