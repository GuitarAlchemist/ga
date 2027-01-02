namespace GaApi.Tests.Services;

using GaApi.Services;
using Microsoft.Extensions.Configuration;

/// <summary>
///     Pins how GaApi reads <c>AI:ChatProvider</c>. An unrecognised value used to fall back to
///     Ollama without a word, so a deploy that set <c>anthropic</c> (the name the shared
///     GA.Business.ML registration and GaChatbot.Api accept) silently ran on Ollama. GaApi no longer
///     has an Ollama chat provider, so <c>ollama</c> now fails at startup like any unknown value.
/// </summary>
[TestFixture]
public class ChatProviderSelectionTests
{
    [TestCase("claude")]
    [TestCase("anthropic")]
    [TestCase("Anthropic")]
    public void ClaudeAndAnthropic_SelectTheAnthropicClient(string provider) =>
        Assert.That(Select(provider).IsClaude, Is.True);

    [Test]
    public void Docker_IsNotClaude()
    {
        var selection = Select("docker");

        Assert.Multiple(() =>
        {
            Assert.That(selection.IsClaude, Is.False);
            Assert.That(selection.IsDocker, Is.True);
        });
    }

    [Test]
    public void MissingProvider_DefaultsToClaude()
    {
        var selection = Select(null);

        Assert.Multiple(() =>
        {
            Assert.That(selection.Provider, Is.EqualTo("claude"));
            Assert.That(selection.IsClaude, Is.True);
        });
    }

    [TestCase("mistral")]
    [TestCase("antropic")]
    [TestCase("ollama")]
    [TestCase("Ollama")]
    public void UnsupportedProvider_FailsAtStartupNamingTheAcceptedValues(string provider)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Select(provider));

        Assert.That(error!.Message, Does.Contain($"'{provider}' is not supported")
            .And.Contain("Use one of: docker, claude, anthropic."));
    }

    [TestCase("ollama")]
    [TestCase("Ollama")]
    public void OllamaCascade_FailsAtStartup(string cascadeProvider)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Select("claude", cascadeProvider));

        Assert.That(error!.Message, Does.Contain("AI:CascadeProvider 'ollama' is not supported"));
    }

    [Test]
    public void OtherCascade_IsKept() =>
        Assert.That(Select("claude", "mistral").CascadeProvider, Is.EqualTo("mistral"));

    private static ChatProviderSelection Select(string? provider, string? cascadeProvider = null) =>
        ChatProviderSelection.FromConfiguration(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AI:ChatProvider"] = provider,
                ["AI:CascadeProvider"] = cascadeProvider
            })
            .Build());
}
