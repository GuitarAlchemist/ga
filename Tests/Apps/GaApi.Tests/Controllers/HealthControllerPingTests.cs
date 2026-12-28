namespace GaApi.Tests.Controllers;

using System.Text.Json;
using GaApi.Controllers;
using GaApi.Models;
using GaApi.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

/// <summary>
///     Scripts/ga-swap.ps1 recognizes the server it started by the IDs it passed on the command line.
/// </summary>
[TestFixture]
public class HealthControllerPingTests
{
    [Test]
    public async Task Ping_GivesBackTheBuildAndLaunchIdsOfTheCommandLine()
    {
        var ping = await PingAsync("--Slot:BuildId=B1", "--Slot:LaunchId=L1");

        Assert.Multiple(() =>
        {
            Assert.That(ping.GetProperty("status").GetString(), Is.EqualTo("OK"));
            Assert.That(ping.GetProperty("buildId").GetString(), Is.EqualTo("B1"));
            Assert.That(ping.GetProperty("launchId").GetString(), Is.EqualTo("L1"));
        });
    }

    [Test]
    public async Task Ping_WithoutIds_StillAnswersOk()
    {
        var ping = await PingAsync();

        Assert.Multiple(() =>
        {
            Assert.That(ping.GetProperty("status").GetString(), Is.EqualTo("OK"));
            Assert.That(ping.GetProperty("buildId").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(ping.GetProperty("launchId").ValueKind, Is.EqualTo(JsonValueKind.Null));
        });
    }

    private static async Task<JsonElement> PingAsync(params string[] commandLine)
    {
        var health = new Mock<IHealthCheckService>();
        health.Setup(h => h.GetHealthAsync()).ReturnsAsync(new HealthCheckResponse { Status = "Healthy" });
        var configuration = new ConfigurationBuilder().AddCommandLine(commandLine).Build();
        var controller = new HealthController(health.Object, configuration, NullLogger<HealthController>.Instance);

        var result = (OkObjectResult)await controller.Ping();

        return JsonSerializer.SerializeToElement(result.Value);
    }
}
