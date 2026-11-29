namespace GA.Business.ML.Agents;

using System.ComponentModel;
using System.Reflection;
using GA.Business.ML.Agents.Mcp;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Server;

/// <summary>
/// The deterministic tools and the instruction <see cref="GuitarAlchemistAgentBase"/> adds to every agent
/// call, so chord spellings, common tones, intervals and string/fret notes come from the domain rather
/// than from the model's memory.
/// </summary>
/// <remarks>
/// Only sent when the chat client runs a function-invocation loop: a client without one would hand the
/// tool call back to the agent as an empty answer.
/// </remarks>
internal static class AgentGrounding
{
    public static IReadOnlyList<AITool> Tools { get; } =
    [
        .. new[] { typeof(GroundingMcpTools), typeof(IntervalMcpTools) }
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Static))
            .Select(method => (Method: method, Tool: method.GetCustomAttribute<McpServerToolAttribute>()))
            .Where(m => m.Tool is not null)
            .Select(m => AIFunctionFactory.Create(
                m.Method,
                target: null,
                m.Tool!.Name ?? m.Method.Name,
                m.Method.GetCustomAttribute<DescriptionAttribute>()?.Description)),
    ];

    public const string Instruction = """
        Facts from tools, not from memory:
        - Before you state the notes of a chord, the notes two chords share, or which notes move between them, call ga_chord_tones.
        - Before you name the note on a string and fret, or the notes of a fret diagram, call ga_shape_notes.
        - Before you name the interval between two notes, call ga_interval_compute.
        - State those facts as the tools return them. If a tool cannot read a chord, do not guess its notes: tell the user the symbol is not a chord you can spell, and why when you can see it (for example, b19 is not a chord extension).
        - Never mention the tools, a lookup, or calling them; give the answer directly.
        - Standard tuning, string 6 to string 1: low E, A, D, G, B, high E. String 1 is the highest-pitched string.
        """;

    /// <summary>True when <paramref name="client"/> executes tool calls itself.</summary>
    public static bool CanUseTools(IChatClient client) => client.GetService<FunctionInvokingChatClient>() is not null;
}
