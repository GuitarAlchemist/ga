namespace GaApi.Tests.Services;

using GaApi.Extensions;
using GaApi.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

#pragma warning disable SKEXP0001 // GA.Business.ML is an [Experimental] assembly; GaApi suppresses it the same way

/// <summary>
///     Ollama is being phased out: unset, <c>AI:ChatProvider</c> is <c>claude</c> and
///     <c>AI:EmbeddingProvider</c> is <c>onnx</c>. A missing prerequisite fails at startup and names
///     the key to set and the Ollama rollback.
/// </summary>
[TestFixture]
public class AiProviderDefaultsTests
{
    private const string OnnxDir = "unused-onnx-model-dir";

    [Test]
    public void NoProviderSettings_SelectClaudeAndOnnx()
    {
        var services = Register(new()
        {
            ["Anthropic:ApiKey"] = "test-key-never-sent",
            ["AI:Embedding:Default:OnnxDir"] = OnnxDir,
        });

        var selection = services.Single(d => d.ServiceType == typeof(ChatProviderSelection)).ImplementationInstance;
        Assert.That(((ChatProviderSelection)selection!).Provider, Is.EqualTo("claude"));
    }

    [Test]
    public void DefaultOnnx_WithoutDefaultOnnxDir_FailsNamingTheKey()
    {
        var error = Assert.Throws<InvalidOperationException>(() => Register(new()
        {
            ["AI:ChatProvider"] = "ollama",
        }));

        Assert.That(error!.Message, Does.Contain("AI:Embedding:Default:OnnxDir")
            .And.Contain("(the default)")
            .And.Contain("AI:EmbeddingProvider=ollama"));
    }

    // Without its directory, the purpose factory would build an Ollama embedder for routing.
    [Test]
    public void Onnx_RoutingModelWithoutRoutingOnnxDir_FailsNamingTheKey()
    {
        var error = Assert.Throws<InvalidOperationException>(() => Register(new()
        {
            ["AI:ChatProvider"] = "ollama",
            ["AI:EmbeddingProvider"] = "onnx",
            ["AI:Embedding:Default:OnnxDir"] = OnnxDir,
            ["AI:Embedding:Routing:Model"] = "bge-large",
        }));

        Assert.That(error!.Message, Does.Contain("AI:Embedding:Routing:OnnxDir").And.Contain("AI:EmbeddingProvider=ollama"));
    }

    [Test]
    public void Onnx_RoutingModelWithItsOnnxDir_Registers() =>
        Assert.DoesNotThrow(() => Register(new()
        {
            ["AI:ChatProvider"] = "ollama",
            ["AI:Embedding:Default:OnnxDir"] = OnnxDir,
            ["AI:Embedding:Routing:OnnxDir"] = OnnxDir,
            ["AI:Embedding:Routing:Model"] = "bge-large",
        }));

    [Test]
    public void DefaultClaude_WithoutAnthropicKey_FailsNamingTheKeyAndTheRollback()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")))
        {
            Assert.Ignore("ANTHROPIC_API_KEY is set in this environment, so the Anthropic client builds.");
        }

        var error = Assert.Throws<InvalidOperationException>(() => Register(new()
        {
            ["AI:Embedding:Default:OnnxDir"] = OnnxDir,
        }));

        Assert.That(error!.Message, Does.Contain("defaults to claude")
            .And.Contain("ANTHROPIC_API_KEY")
            .And.Contain("Anthropic:ApiKey")
            .And.Contain("AI:ChatProvider=ollama"));
    }

    private static ServiceCollection Register(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddAiServices(configuration);
        return services;
    }
}
