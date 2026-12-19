namespace GaApi.Tests;

using System.Reflection;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

/// <param name="pinProviders">
///     True (the default) sets <c>AI:ChatProvider</c> to <c>docker</c> (at an unreachable address) and
///     <c>AI:EmbeddingProvider</c> to <c>ollama</c>.
///     False runs the host in the <see cref="UnpinnedEnvironment" /> environment with no provider
///     setting, so GaApi's own defaults (<c>claude</c> + <c>onnx</c>) apply; the caller supplies fakes.
/// </param>
public sealed class TestWebApplicationFactory(bool pinProviders = true) : WebApplicationFactory<Program>
{
    /// <summary>The environment of an unpinned host: not Development, so no dev settings load.</summary>
    public const string UnpinnedEnvironment = "Testing";

    /// <summary>The Docker Model Runner address of a pinned host: nothing listens on port 9.</summary>
    public const string UnreachableDockerModelRunner = "http://127.0.0.1:9/v1";

    protected override IEnumerable<Assembly> GetTestAssemblies() =>
        [typeof(TestWebApplicationFactory).Assembly];

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        var contentRoot = TestPaths.RepositoryPath("Apps", "ga-server", "GaApi");
        builder.UseContentRoot(contentRoot);

        // CI guard: the WebApplicationFactory auto-loads the static-web-assets manifest,
        // which references obj/<Config>/net10.0/compressed/ as a ContentRoot. The Release
        // build in CI does not always materialize that directory (only created when MSBuild
        // has assets to compress), so PhysicalFileProvider throws DirectoryNotFoundException
        // before any test method runs and the entire fixture flunks. Pre-create the dir for
        // both build configurations — empty is fine, the manifest just needs the path to exist.
        foreach (var config in new[] { "Debug", "Release" })
        {
            var compressedDir = Path.Combine(contentRoot, "obj", config, "net10.0", "compressed");
            Directory.CreateDirectory(compressedDir);
        }

        // Force a local IChatClient path during tests. appsettings.Development.json
        // pins AI:ChatProvider=claude, which makes AddLlmServices eagerly construct
        // an AnthropicProvider IChatClient at boot (intentional per PR #151 — fail
        // fast on misconfig). CI has no ANTHROPIC_API_KEY, so every WebApplicationFactory
        // test in this assembly blew up at host build with InvalidOperationException
        // out of AnthropicProvider.CreateChatClient. Chat transport fixtures supply
        // deterministic intake/provider dependencies where they need them.
        // GaApi has no Ollama chat provider any more, so the pin is Docker Model Runner
        // at an unreachable address: a call the fakes miss fails fast instead of
        // reaching a local model.
        //
        // GaApi defaults to the in-process ONNX embedders, which need model directories
        // CI does not have. Building the Ollama generator makes no request; tests that
        // embed replace IEmbeddingGenerator with a fake.
        if (pinProviders)
        {
            builder.UseSetting("AI:ChatProvider", "docker");
            builder.UseSetting("DockerModelRunner:BaseUrl", UnreachableDockerModelRunner);
            builder.UseSetting("AI:EmbeddingProvider", "ollama");
        }
        else
        {
            // No AI:* setting at all: outside Development, neither appsettings.Development.json
            // nor the user secrets load. Non-Development hosts gate /api/chatbot/* on X-Api-Key.
            builder.UseEnvironment(UnpinnedEnvironment);
        }

        // HTTP contracts do not exercise offline corpus generation. Avoid rebuilding
        // the voicing index and issuing embedding requests whenever a test host starts.
        builder.UseSetting("VoicingSearch:EnableIndexing", "false");

        base.ConfigureWebHost(builder);
    }

    /// <summary>
    /// Forces eager host construction so a startup failure surfaces with its
    /// full inner-exception chain inlined into the rethrown exception's message.
    /// Call from <c>[OneTimeSetUp]</c> in any test class that uses this factory.
    ///
    /// WHY: <see cref="WebApplicationFactory{TEntryPoint}"/> builds the host
    /// lazily on first <see cref="WebApplicationFactory{TEntryPoint}.Server"/>
    /// or <see cref="WebApplicationFactory{TEntryPoint}.CreateClient()"/>
    /// access. When startup fails (DI resolution error, missing config,
    /// unreachable content root), the exception fires from inside whichever
    /// test method first touches the factory — and on CI the published TRX
    /// often shows empty Error Message / Stack Trace fields for every test
    /// in the class, making the failure look like a phantom mass-fail with
    /// no diagnostic.
    ///
    /// Calling this in <c>[OneTimeSetUp]</c> moves the failure to a single
    /// fixture-level error with a clean exception chain that even a lossy
    /// TRX serializer reports verbatim, so the next CI failure for these
    /// tests is immediately actionable.
    /// </summary>
    /// <example>
    /// <code>
    /// public class MyGraphQLTests
    /// {
    ///     private readonly TestWebApplicationFactory _factory = new();
    ///
    ///     [OneTimeSetUp]
    ///     public void OneTimeSetUp() => _factory.EnsureStarted();
    ///
    ///     [OneTimeTearDown]
    ///     public void OneTimeTearDown() => _factory.Dispose();
    /// }
    /// </code>
    /// </example>
    public void EnsureStarted()
    {
        try
        {
            // Server is a public property on WebApplicationFactory<T>; touching it
            // forces the underlying TestServer to build, which in turn builds and
            // starts the host. No-op on subsequent calls.
            _ = Server;
        }
        catch (Exception ex)
        {
            var chain = new StringBuilder("TestWebApplicationFactory.EnsureStarted failed during host startup. Inner exception chain:\n");
            for (var e = (Exception?)ex; e is not null; e = e.InnerException)
            {
                chain.Append("  -> ").Append(e.GetType().FullName).Append(": ").AppendLine(e.Message);
            }
            chain.Append("Full stack trace:\n").Append(ex);
            throw new InvalidOperationException(chain.ToString(), ex);
        }
    }
}
