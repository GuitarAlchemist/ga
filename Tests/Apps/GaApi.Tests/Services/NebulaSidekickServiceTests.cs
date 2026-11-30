namespace GaApi.Tests.Services;

using GaApi.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using AiChatResponse = Microsoft.Extensions.AI.ChatResponse;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

/// <summary>
///     Without <c>Nebula:Provider</c>, the sidekick answers through the host chat client, whose
///     function-invocation loop calls the corpus tools; each call is reported in the reply.
/// </summary>
[TestFixture]
public class NebulaSidekickServiceTests
{
    [Test]
    public async Task DefaultProvider_ModelCallsSearchVoicings_ToolRunsAndIsReported()
    {
        var knowledge = new Mock<ISemanticKnowledgeSource>();
        knowledge.Setup(k => k.SearchAsync("jazzy Cmaj7", 3, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new SemanticSearchResult("## Cmaj7", 0.9)]);
        var model = new SearchThenAnswerChatClient();
        var sidekick = new NebulaSidekickService(
            new ConfigurationBuilder().Build(),
            NullLogger<NebulaSidekickService>.Instance,
            knowledge.Object,
            model.AsBuilder().UseFunctionInvocation().Build());

        var reply = await sidekick.ChatAsync(new NebulaChatRequest("Show me a jazzy Cmaj7", null, null), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(reply.Error, Is.Null);
            Assert.That(reply.Reply, Is.EqualTo("Try the Cmaj7 shell."));
            Assert.That(reply.ToolCalls.Select(c => c.Name), Is.EqualTo(new[] { "search_voicings" }));
            Assert.That(reply.ToolCalls[0].ResultJson, Does.Contain("Cmaj7"));
            Assert.That(model.OfferedTools, Is.EquivalentTo(new[] { "search_voicings", "describe_selected_voicing", "get_corpus_stats" }));
        });
    }

    [Test]
    public async Task ScholarMode_DefaultProvider_AnswersWithoutTools()
    {
        var model = new SearchThenAnswerChatClient();
        var sidekick = new NebulaSidekickService(
            new ConfigurationBuilder().Build(),
            NullLogger<NebulaSidekickService>.Instance,
            Mock.Of<ISemanticKnowledgeSource>(MockBehavior.Strict),
            model);

        var reply = await sidekick.ChatAsync(new NebulaChatRequest("Explain voice leading", null, null, "scholar"), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(reply.Error, Is.Null);
            Assert.That(reply.ToolCalls, Is.Empty);
            Assert.That(model.OfferedTools, Is.Empty);
        });
    }

    /// <summary>Asks for <c>search_voicings</c> when tools are offered, then answers once it has the result.</summary>
    private sealed class SearchThenAnswerChatClient : IChatClient
    {
        public List<string> OfferedTools { get; } = [];

        public Task<AiChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var tools = options?.Tools ?? [];
            if (OfferedTools.Count == 0)
            {
                OfferedTools.AddRange(tools.Select(t => t.Name));
            }

            var sawResult = messages.Any(m => m.Contents.OfType<FunctionResultContent>().Any());
            var reply = tools.Count > 0 && !sawResult
                ? new ChatMessage(ChatRole.Assistant,
                    [new FunctionCallContent("call-1", "search_voicings", new Dictionary<string, object?> { ["query"] = "jazzy Cmaj7", ["limit"] = 3 })])
                : new ChatMessage(ChatRole.Assistant, "Try the Cmaj7 shell.");
            return Task.FromResult(new AiChatResponse(reply));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
