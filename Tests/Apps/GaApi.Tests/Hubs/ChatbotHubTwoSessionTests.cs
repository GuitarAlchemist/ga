namespace GaApi.Tests.Hubs;

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using GA.Business.Core.Orchestration.Abstractions;
using GA.Business.Core.Orchestration.Models;
using GA.Core.Functional;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

/// <summary>
///     Backend QA tracer bullet (#999): two normal users talk to the real GaApi host at once over
///     the real <c>/hubs/chatbot</c> SignalR hub (WebSockets only, via the in-memory TestServer),
///     with only <see cref="IChatIntake" /> replaced by a deterministic, gate-driven double.
///     No model, network, database or sleeps: every wait is a bounded await on a signal.
/// </summary>
[TestFixture]
[Category("Integration")]
public class ChatbotHubTwoSessionTests
{
    private const string FirstA = "Show me a Cmaj7 shell voicing";
    private const string FirstB = "Give me an Am7b5 drop 2 voicing";
    private const string SecondA = "Now move it up a whole step";
    private const string SecondB = "Now resolve it to D7";

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private ScriptedIntake _intake = null!;
    private WebApplicationFactory<Program> _factory = null!;

    [SetUp]
    public void SetUp()
    {
        _intake = new ScriptedIntake();
        _factory = new TestWebApplicationFactory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IChatIntake>();
            services.AddSingleton<IChatIntake>(_intake);
        }));
        // Build eagerly so a host-start failure is one clear fixture error.
        _ = _factory.Server;
    }

    [TearDown]
    public void TearDown() => _factory.Dispose();

    [Test]
    public async Task TwoOverlappingConversations_StayIndependent_AndEachKeepsOnlyItsOwnContext()
    {
        using var cts = new CancellationTokenSource(Bound);
        var ct = cts.Token;
        var a = _intake.Script(FirstA, ["Cmaj7: ", "x32000 ", "(shell)"]);
        var b = _intake.Script(FirstB, ["Am7b5: ", "x0101x ", "(drop 2)"]);
        var a2 = _intake.Script(SecondA, ["Dmaj7: ", "x54000"]);
        var b2 = _intake.Script(SecondB, ["D7: ", "xx0212"]);

        await using var userA = await ConnectAsync(ct);
        await using var userB = await ConnectAsync(ct);

        await userA.SendAsync(FirstA, ct);
        await userB.SendAsync(FirstB, ct);
        await a.Started.Task.WaitAsync(ct);
        await b.Started.Task.WaitAsync(ct);
        // Both runs are live and parked before the first chunk: the conversations overlap.

        // Interleave releases B, A, B, A... so any shared state would show up as crossed output.
        b.Release(0); Assert.That(await userB.NextChunkAsync(ct), Is.EqualTo("Am7b5: "));
        a.Release(0); Assert.That(await userA.NextChunkAsync(ct), Is.EqualTo("Cmaj7: "));
        a.Release(1); Assert.That(await userA.NextChunkAsync(ct), Is.EqualTo("x32000 "));
        b.Release(1); Assert.That(await userB.NextChunkAsync(ct), Is.EqualTo("x0101x "));
        b.Release(2); Assert.That(await userB.NextChunkAsync(ct), Is.EqualTo("(drop 2)"));
        a.Release(2); Assert.That(await userA.NextChunkAsync(ct), Is.EqualTo("(shell)"));

        Assert.That(await userA.NextCompletionAsync(ct), Is.EqualTo("Cmaj7: x32000 (shell)"));
        Assert.That(await userB.NextCompletionAsync(ct), Is.EqualTo("Am7b5: x0101x (drop 2)"));
        Assert.Multiple(() =>
        {
            Assert.That(userA.Chunks, Is.EqualTo(new[] { "Cmaj7: ", "x32000 ", "(shell)" }), "A saw only A's chunks, in order");
            Assert.That(userB.Chunks, Is.EqualTo(new[] { "Am7b5: ", "x0101x ", "(drop 2)" }), "B saw only B's chunks, in order");
            Assert.That(userA.Errors, Is.Empty);
            Assert.That(userB.Errors, Is.Empty);
        });

        // Second turn: each conversation's context holds only its own first turn.
        a2.ReleaseAll();
        b2.ReleaseAll();
        await userA.SendAsync(SecondA, ct);
        await userB.SendAsync(SecondB, ct);
        Assert.That(await userA.NextCompletionAsync(ct), Is.EqualTo("Dmaj7: x54000"));
        Assert.That(await userB.NextCompletionAsync(ct), Is.EqualTo("D7: xx0212"));

        var requestA = _intake.RequestFor(SecondA);
        var requestB = _intake.RequestFor(SecondB);
        Assert.Multiple(() =>
        {
            Assert.That(requestA.SessionId, Is.Not.EqualTo(requestB.SessionId), "distinct session per connection");
            Assert.That(requestA.History!.Select(t => t.Content),
                Is.EqualTo(new[] { FirstA, "Cmaj7: x32000 (shell)" }));
            Assert.That(requestB.History!.Select(t => t.Content),
                Is.EqualTo(new[] { FirstB, "Am7b5: x0101x (drop 2)" }));
            Assert.That(_intake.RequestFor(FirstA).History, Is.Null.Or.Empty, "first turn carries no context");
        });
    }

    [Test]
    public async Task OneUserDisconnectingMidAnswer_CancelsOnlyTheirRun_AndTheOtherUserCompletes()
    {
        using var cts = new CancellationTokenSource(Bound);
        var ct = cts.Token;
        var a = _intake.Script(FirstA, ["Cmaj7: ", "x32000"]);
        var b = _intake.Script(FirstB, ["Am7b5: ", "x0101x"]);

        var userA = await ConnectAsync(ct);
        await using var userB = await ConnectAsync(ct);
        await userA.SendAsync(FirstA, ct);
        await userB.SendAsync(FirstB, ct);
        await a.Started.Task.WaitAsync(ct);
        await b.Started.Task.WaitAsync(ct);

        a.Release(0);
        Assert.That(await userA.NextChunkAsync(ct), Is.EqualTo("Cmaj7: "));
        b.Release(0);
        Assert.That(await userB.NextChunkAsync(ct), Is.EqualTo("Am7b5: "));

        await userA.DisposeAsync(); // A walks away with a chunk still pending.
        await a.Cancelled.Task.WaitAsync(ct); // the host cancelled A's run...

        b.Release(1); // ...and B, untouched, finishes normally.
        Assert.That(await userB.NextCompletionAsync(ct), Is.EqualTo("Am7b5: x0101x"));
        Assert.Multiple(() =>
        {
            Assert.That(b.Cancelled.Task.IsCompleted, Is.False, "B's run was never cancelled");
            Assert.That(userB.Errors, Is.Empty);
        });
    }

    private async Task<Client> ConnectAsync(CancellationToken ct)
    {
        var server = _factory.Server;
        var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(server.BaseAddress, "/hubs/chatbot"), options =>
            {
                // WebSockets only, no negotiate fallback: a successful connect proves the transport.
                options.Transports = HttpTransportType.WebSockets;
                options.HttpMessageHandlerFactory = _ => server.CreateHandler();
                options.WebSocketFactory = (context, token) =>
                    new ValueTask<System.Net.WebSockets.WebSocket>(
                        server.CreateWebSocketClient().ConnectAsync(context.Uri, token));
            })
            .Build();
        var client = new Client(connection);
        await connection.StartAsync(ct);
        return client;
    }

    private sealed class Client : IAsyncDisposable
    {
        private readonly HubConnection _connection;
        private readonly Channel<string> _chunkSignal = Channel.CreateUnbounded<string>();
        private readonly Channel<string> _completions = Channel.CreateUnbounded<string>();
        private readonly ConcurrentQueue<string> _chunks = new();
        private readonly ConcurrentQueue<string> _errors = new();

        public Client(HubConnection connection)
        {
            _connection = connection;
            connection.On<string>("ReceiveMessageChunk", chunk =>
            {
                _chunks.Enqueue(chunk);
                _chunkSignal.Writer.TryWrite(chunk);
            });
            connection.On<string>("MessageComplete", answer => _completions.Writer.TryWrite(answer));
            connection.On<string>("Error", error => _errors.Enqueue(error));
            connection.On<JsonElement>("MessageRoutingMetadata", _ => { });
        }

        public IReadOnlyCollection<string> Chunks => [.. _chunks];
        public IReadOnlyCollection<string> Errors => [.. _errors];

        public Task SendAsync(string message, CancellationToken ct) =>
            _connection.SendAsync("SendMessage", message, true, ct); // fire-and-forget: Invoke would block until the gated run ends

        public async Task<string> NextChunkAsync(CancellationToken ct) => await _chunkSignal.Reader.ReadAsync(ct);
        public async Task<string> NextCompletionAsync(CancellationToken ct) => await _completions.Reader.ReadAsync(ct);

        public ValueTask DisposeAsync() => _connection.DisposeAsync();
    }

    /// <summary>
    ///     Deterministic <see cref="IChatIntake" />: each user message maps to a script whose chunks
    ///     are held until the test releases them. Records every request it receives.
    /// </summary>
    private sealed class ScriptedIntake : IChatIntake
    {
        private readonly ConcurrentDictionary<string, Script> _scripts = new();
        private readonly ConcurrentDictionary<string, ChatIntakeRequest> _requests = new();

        public Script Script(string message, string[] chunks) => _scripts[message] = new Script(chunks);

        public ChatIntakeRequest RequestFor(string message) => _requests[message];

        public Task<Result<ChatResponse, ChatIntakeError>> IntakeAsync(
            ChatIntakeRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("The hub streams through RunAsync.");

        public async IAsyncEnumerable<ChatEvent> RunAsync(
            ChatIntakeRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            _requests[request.Message] = request;
            var script = _scripts[request.Message];
            var runId = $"run-{Guid.NewGuid():N}";
            script.Started.TrySetResult();
            yield return new ChatEvent.Routing(runId, "theory", 0.9f, "test", null);
            for (var i = 0; i < script.Chunks.Length; i++)
            {
                try
                {
                    await script.Gates[i].Task.WaitAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    script.Cancelled.TrySetResult();
                    throw;
                }

                yield return new ChatEvent.TextDelta(runId, script.Chunks[i]);
            }

            yield return new ChatEvent.Completed(runId, new ChatResponse(string.Concat(script.Chunks), []));
        }
    }

    private sealed class Script
    {
        public Script(string[] chunks)
        {
            Chunks = chunks;
            Gates = [.. chunks.Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))];
        }

        public string[] Chunks { get; }
        public TaskCompletionSource[] Gates { get; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release(int index) => Gates[index].TrySetResult();

        public void ReleaseAll()
        {
            foreach (var gate in Gates) gate.TrySetResult();
        }
    }
}
