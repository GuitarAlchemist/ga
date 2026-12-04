namespace GA.Business.ML.Agents.Memory;

/// <summary>
/// Write-only seam over the chat transcript log: records one turn per call.
/// This is the only transcript capability the chat runtime needs
/// (<c>MemoryHook.OnResponseSent</c>), so it is deliberately separate from
/// <see cref="IOperatorTranscriptReader"/>, whose cross-session read must
/// stay out of chat-runtime code paths.
/// </summary>
/// <remarks>
/// <para>
/// The default implementation is the JSON-file <see cref="ChatTranscriptStore"/>
/// (<c>~/.ga/transcripts.json</c>). The seam exists so an alternative store
/// (for example a database-backed one, evaluated in
/// <c>Tools/pg-spike-ops</c>) can be swapped in through DI without touching
/// the hook. ADR 0007 consequence 4 asks for such a seam before any store
/// change.
/// </para>
/// <para>
/// Contract every implementation must keep: <c>role</c> is
/// validated against <see cref="ChatTranscriptStore.AllowedRoles"/> (a
/// prompt-injection guard), <c>sessionId</c> and <c>role</c> must be
/// non-blank, <c>content</c> may be empty but not null, and a successful
/// return means the turn is persisted.
/// </para>
/// </remarks>
public interface ITranscriptTurnWriter
{
    /// <summary>Records one conversational turn.</summary>
    /// <param name="sessionId">Conversation the turn belongs to.</param>
    /// <param name="role">One of <see cref="ChatTranscriptStore.AllowedRoles"/>.</param>
    /// <param name="content">Turn text; empty is valid.</param>
    /// <param name="correlationId">Optional request-correlation id.</param>
    /// <param name="agentId">Optional id of the agent that produced the turn.</param>
    void AppendTurn(
        string sessionId,
        string role,
        string content,
        Guid? correlationId = null,
        string? agentId = null);
}
