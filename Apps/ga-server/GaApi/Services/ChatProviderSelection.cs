namespace GaApi.Services;

/// <summary>
///     The chat provider settings GaApi reads once, at registration. The singleton
///     <see cref="Microsoft.Extensions.AI.IChatClient" /> and <see cref="ChatProviderAvailability" /> both use
///     this snapshot, so status always describes the provider and model that requests use.
/// </summary>
/// <param name="Provider">
///     <c>AI:ChatProvider</c>: <c>claude</c> (the default) or <c>anthropic</c>, or <c>docker</c>.
///     Any other value, <c>ollama</c> included, fails at startup instead of silently running on a
///     provider nobody chose.
/// </param>
/// <param name="CascadeProvider">
///     <c>AI:CascadeProvider</c>: optional secondary used when the primary fails; <c>ollama</c> fails at startup.
/// </param>
/// <param name="DockerModel"><c>DockerModelRunner:ChatModel</c>.</param>
/// <param name="DockerBaseUrl"><c>DockerModelRunner:BaseUrl</c> without a trailing slash.</param>
public sealed record ChatProviderSelection(
    string Provider,
    string? CascadeProvider,
    string DockerModel,
    string DockerBaseUrl)
{
    // "anthropic" is the name the shared GA.Business.ML registration and GaChatbot.Api use.
    private static readonly string[] SupportedProviders = ["docker", "claude", "anthropic"];

    public bool IsClaude =>
        string.Equals(Provider, "claude", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(Provider, "anthropic", StringComparison.OrdinalIgnoreCase);

    public bool IsDocker => string.Equals(Provider, "docker", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    ///     Always false: <c>AI:ChatProvider=ollama</c> fails at startup. Kept only because
    ///     <see cref="VisualCriticService" /> still gates its Ollama vision fallback on it; remove both
    ///     together in a later slice.
    /// </summary>
    public bool IsOllama => false;

    /// <summary>The provider used when <c>AI:ChatProvider</c> is unset.</summary>
    public const string DefaultProvider = GA.Business.ML.Extensions.AiServiceExtensions.DefaultChatProvider;

    public static ChatProviderSelection FromConfiguration(IConfiguration configuration)
    {
        var provider = configuration["AI:ChatProvider"] ?? DefaultProvider;
        if (!SupportedProviders.Contains(provider, StringComparer.OrdinalIgnoreCase))
        {
            // Configuration boundary: fail at startup rather than run on a provider nobody chose.
            throw new InvalidOperationException(
                $"AI:ChatProvider '{provider}' is not supported by GaApi. " +
                $"Use one of: {string.Join(", ", SupportedProviders)}.");
        }

        var cascadeProvider = configuration["AI:CascadeProvider"];
        if (string.Equals(cascadeProvider, "ollama", StringComparison.OrdinalIgnoreCase))
        {
            // The shared cascade still knows Ollama; GaApi no longer chats through it.
            throw new InvalidOperationException(
                "AI:CascadeProvider 'ollama' is not supported by GaApi: its Ollama chat provider was removed. " +
                "Use mistral, claude, docker or github.");
        }

        return new(
            provider,
            cascadeProvider,
            configuration["DockerModelRunner:ChatModel"] ?? "docker.io/ai/llama3.2:latest",
            (configuration["DockerModelRunner:BaseUrl"] ?? "http://localhost:12434/v1").TrimEnd('/'));
    }
}
