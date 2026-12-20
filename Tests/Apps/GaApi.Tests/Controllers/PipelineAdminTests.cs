namespace GaApi.Tests.Controllers;

using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

/// <summary>
///     The pipeline API starts Claude Code runs, so only a caller on this machine or an admin may use it.
///     The cloudflared connector also reaches GaApi over loopback, so a loopback peer is not enough:
///     a tunnelled request carries CF-Connecting-IP, which a client cannot remove (<c>LocalCaller</c>).
///     An unknown stage is answered 400 after the admin check and 401 before it, so no stage runs.
/// </summary>
[TestFixture]
[Category("Integration")]
public class PipelineAdminTests
{
    private WebApplicationFactory<Program>? _factory;
    private HttpClient? _client;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _factory = new TestWebApplicationFactory().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddTransient<IStartupFilter, LoopbackPeer>()));
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _client?.Dispose();
        _factory?.Dispose();
    }

    [Test]
    public async Task ADirectLocalCaller_PassesTheAdminCheck()
    {
        using var response = await PostUnknownStage("/api/pipeline/run", cfConnectingIp: null);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    // Under the /chatbot mount the route is not exposed at all (ChatbotMountScopeTests), hence 404.
    [TestCase("/api/pipeline/run", HttpStatusCode.Unauthorized)]
    [TestCase("/chatbot/api/pipeline/run", HttpStatusCode.NotFound)]
    public async Task ATunnelledRequest_IsNotAnAdmin(string path, HttpStatusCode expected)
    {
        using var response = await PostUnknownStage(path, cfConnectingIp: "203.0.113.7");

        Assert.That(response.StatusCode, Is.EqualTo(expected));
    }

    private Task<HttpResponseMessage> PostUnknownStage(string path, string? cfConnectingIp)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(new { stage = "no-such-stage", title = "t" }),
        };
        if (cfConnectingIp is not null) request.Headers.Add("CF-Connecting-IP", cfConnectingIp);
        return _client!.SendAsync(request);
    }

    // TestServer leaves the peer address unset; production requests always have one.
    private sealed class LoopbackPeer : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (ctx, nextMiddleware) =>
            {
                ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
                await nextMiddleware(ctx);
            });
            next(app);
        };
    }
}
