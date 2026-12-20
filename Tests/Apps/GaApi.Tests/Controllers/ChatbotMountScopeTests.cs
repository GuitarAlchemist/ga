namespace GaApi.Tests.Controllers;

using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;

/// <summary>
///     The <c>/chatbot</c> mount exists for the public page: the page, its assets, its
///     <c>api/chatbot/*</c> calls and the A2A endpoint. UsePathBase strips the prefix and re-runs
///     routing, so without a limit every GaApi endpoint (MCP, GraphQL, hubs, pipeline, health
///     diagnostics) was reachable again under <c>/chatbot/</c>. What the page needs is pinned by
///     <see cref="ChatbotPageMountTests" /> and <c>A2AControllerTests</c>.
/// </summary>
[TestFixture]
[Category("Integration")]
public class ChatbotMountScopeTests
{
    private WebApplicationFactory<Program>? _factory;
    private HttpClient? _client;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _factory = new TestWebApplicationFactory();
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _client?.Dispose();
        _factory?.Dispose();
    }

    [TestCase("GET", "/chatbot/api")]
    [TestCase("GET", "/chatbot/api/pipeline/active")]
    [TestCase("GET", "/chatbot/api/health")]
    [TestCase("GET", "/chatbot/API/Pipeline/Active")]
    [TestCase("POST", "/chatbot/mcp")]
    [TestCase("POST", "/chatbot/graphql")]
    [TestCase("POST", "/chatbot/hubs/chatbot/negotiate")]
    public async Task OtherGaApiEndpoints_AreNotReachableUnderTheMount(string method, string path)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path)
        {
            Content = method == "POST" ? new StringContent("{}", System.Text.Encoding.UTF8, "application/json") : null,
        };
        using var response = await _client!.SendAsync(request);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [TestCase("/api/pipeline/active")]
    [TestCase("/api")]
    public async Task TheSameEndpoints_OutsideTheMount_AreUnchanged(string path)
    {
        using var response = await _client!.GetAsync(path);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }
}
