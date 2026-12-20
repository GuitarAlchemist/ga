namespace GaApi.Tests.Controllers;

using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

/// <summary>
///     Outside Development, the chatbot routes that are not the public page's own calls
///     (AG-UI, skills) need <c>X-Api-Key</c> equal to <c>Chatbot:ApiKey</c>. Any header value
///     used to pass; with no key configured, no value passes.
/// </summary>
[TestFixture]
[Category("Integration")]
public class ChatbotApiKeyTests
{
    private const string Key = "configured-test-key";

    [TestCase(null)]
    [TestCase("")]
    [TestCase("anything")]
    [TestCase("configured-test-keyX")]
    public async Task AWrongOrMissingKey_IsRefused(string? sent)
    {
        using var factory = ProductionHost(Key);
        using var client = factory.CreateClient();

        using var response = await GetSkills(client, sent);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task TheConfiguredKey_Passes()
    {
        using var factory = ProductionHost(Key);
        using var client = factory.CreateClient();

        using var response = await GetSkills(client, Key);

        Assert.That(response.StatusCode, Is.Not.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task WithNoConfiguredKey_NoValuePasses()
    {
        using var factory = ProductionHost(configuredKey: null);
        using var client = factory.CreateClient();

        using var response = await GetSkills(client, "anything");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task ThePagesOwnCalls_StillNeedNoKey()
    {
        using var factory = ProductionHost(Key);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/api/chatbot/examples");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    private static WebApplicationFactory<Program> ProductionHost(string? configuredKey) =>
        new TestWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            if (configuredKey is not null) builder.UseSetting("Chatbot:ApiKey", configuredKey);
        });

    private static Task<HttpResponseMessage> GetSkills(HttpClient client, string? key)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/chatbot/skills");
        if (key is not null) request.Headers.TryAddWithoutValidation("X-Api-Key", key);
        return client.SendAsync(request);
    }
}
