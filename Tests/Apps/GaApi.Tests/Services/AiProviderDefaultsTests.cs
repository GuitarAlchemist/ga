namespace GaApi.Tests.Services;

using GaApi.Extensions;
using GaApi.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Moq;

#pragma warning disable SKEXP0001 // GA.Business.ML is an [Experimental] assembly; GaApi suppresses it the same way

/// <summary>
///     Unset, <c>AI:ChatProvider</c> is <c>claude</c> and <c>AI:EmbeddingProvider</c> is <c>onnx</c>.
///     A missing prerequisite stops the host and names the key to set and the alternative. GaApi has
///     no Ollama chat provider; <c>ollama</c> remains only as an embedding provider.
/// </summary>
[TestFixture]
public class AiProviderDefaultsTests
{
    [Test]
    public void NoProviderSettings_SelectClaudeAndOnnx()
    {
        var services = Registrations(new() { ["Anthropic:ApiKey"] = "test-key-never-sent" });
        using var container = services.BuildServiceProvider();

        Assert.Multiple(() =>
        {
            Assert.That(container.GetRequiredService<ChatProviderSelection>().Provider, Is.EqualTo("claude"));
            Assert.That(HasOnnxCheck(services), Is.True, "the onnx default checks its model directories at startup");
        });
    }

    [Test]
    public void ExplicitOllamaEmbeddings_HaveNoOnnxStartupCheck() =>
        Assert.That(HasOnnxCheck(Registrations(new() { ["AI:ChatProvider"] = "docker", ["AI:EmbeddingProvider"] = "ollama" })),
            Is.False);

    private static bool HasOnnxCheck(IServiceCollection services) =>
        services.Any(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(OnnxEmbeddingStartupCheck));

    [Test]
    public void DefaultOnnx_WithoutDefaultOnnxDir_StartupFailsNamingTheKey()
    {
        using var container = Register(new() { ["AI:ChatProvider"] = "docker" });

        var error = Assert.ThrowsAsync<InvalidOperationException>(() => StartOnnxCheckAsync(container));

        Assert.That(error!.Message, Does.Contain("AI:Embedding:Default:OnnxDir")
            .And.Contain("(the default)")
            .And.Contain("AI:EmbeddingProvider=ollama"));
    }

    // Without its directory, the purpose factory used to build an Ollama embedder for routing.
    [Test]
    public void Onnx_RoutingModelWithoutRoutingOnnxDir_StartupFailsNamingTheKey()
    {
        using var container = Register(
            new()
            {
                ["AI:ChatProvider"] = "docker",
                ["AI:EmbeddingProvider"] = "onnx",
                ["AI:Embedding:Routing:Model"] = "bge-large",
            },
            services =>
            {
                // A working default embedder, so only the routing override is missing.
                services.RemoveAll<IEmbeddingGenerator<string, Embedding<float>>>();
                services.AddSingleton(Mock.Of<IEmbeddingGenerator<string, Embedding<float>>>());
            });

        var error = Assert.ThrowsAsync<InvalidOperationException>(() => StartOnnxCheckAsync(container));

        Assert.That(error!.Message, Does.Contain("AI:Embedding:Routing:OnnxDir").And.Contain("AI:EmbeddingProvider=ollama"));
    }

    [Test]
    public void DefaultOnnx_WithMissingModelFiles_StartupFailsNamingTheDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"onnx-missing-{Guid.NewGuid():N}");
        using var container = Register(new() { ["AI:ChatProvider"] = "docker", ["AI:Embedding:Default:OnnxDir"] = dir });

        var error = Assert.ThrowsAsync<InvalidOperationException>(() => StartOnnxCheckAsync(container));

        Assert.That(error!.Message, Does.Contain(dir).And.Contain("AI:EmbeddingProvider=ollama"));
    }

    [Test]
    public void DefaultClaude_WithoutAnthropicKey_FailsNamingTheKeyAndTheRollback()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")))
        {
            Assert.Ignore("ANTHROPIC_API_KEY is set in this environment, so the Anthropic client builds.");
        }

        var error = Assert.Throws<InvalidOperationException>(() => Register([]));

        Assert.That(error!.Message, Does.Contain("defaults to claude")
            .And.Contain("ANTHROPIC_API_KEY")
            .And.Contain("Anthropic:ApiKey")
            .And.Contain("AI:ChatProvider=docker"));
    }

    [Test]
    public void OllamaChatProvider_FailsAtStartup()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            Register(new() { ["AI:ChatProvider"] = "ollama", ["AI:EmbeddingProvider"] = "ollama" }));

        Assert.That(error!.Message, Does.Contain("AI:ChatProvider 'ollama' is not supported by GaApi"));
    }

    private static Task StartOnnxCheckAsync(IServiceProvider container) =>
        ActivatorUtilities.CreateInstance<OnnxEmbeddingStartupCheck>(container).StartAsync(CancellationToken.None);

    private static ServiceProvider Register(Dictionary<string, string?> settings, Action<IServiceCollection>? replace = null)
    {
        var services = Registrations(settings);
        replace?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private static ServiceCollection Registrations(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddAiServices(configuration);
        return services;
    }
}
