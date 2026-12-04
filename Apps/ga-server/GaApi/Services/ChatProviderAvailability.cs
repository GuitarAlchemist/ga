namespace GaApi.Services;

/// <summary>
///     Availability checks for the providers selectable through <c>AI:ChatProvider</c>:
///     <list type="bullet">
///         <item><c>claude</c> (default): always available; a missing API key already fails at startup.</item>
///         <item><c>docker</c>: <c>GET /models</c> on Docker Model Runner mentions the configured model family.</item>
///     </list>
///     With <c>AI:CascadeProvider</c> set, this reports the primary provider only.
/// </summary>
public sealed class ChatProviderAvailability(
    IHttpClientFactory httpClientFactory,
    ChatProviderSelection selection) : IChatProviderAvailability
{
    public async Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
    {
        if (selection.IsClaude)
            return true;

        try
        {
            return await IsDockerModelRunnerAvailableAsync(cancellationToken);
        }
        catch (Exception)
        {
            // Unreachable, misconfigured, timed out or cancelled: the provider is not available.
            return false;
        }
    }

    private async Task<bool> IsDockerModelRunnerAvailableAsync(CancellationToken cancellationToken)
    {
        // The named client keeps its 60 s timeout. Absolute URL: a leading-slash relative
        // path would drop the /v1 segment of the base address.
        using var client = httpClientFactory.CreateClient("DockerModelRunner");
        using var response = await client.GetAsync($"{selection.DockerBaseUrl}/models", cancellationToken);
        if (!response.IsSuccessStatusCode)
            return false;

        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        return json.Contains(selection.DockerModel.Split(':')[0], StringComparison.OrdinalIgnoreCase);
    }
}
