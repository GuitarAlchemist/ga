namespace TranscriptBench;

using GA.Business.ML.Agents.Memory;
using GA.Business.ML.Agents.Memory.Curator;
using Npgsql;

/// <summary>
/// PostgreSQL implementation of the transcript seam. Spike-only: it lives in
/// the benchmark tool, not in a production project, and is never registered
/// by default. Each <see cref="AppendTurn"/> is one autocommitted INSERT, so a
/// successful return means the row is durable and visible to every process.
/// </summary>
public sealed class PostgresChatTranscriptStore(NpgsqlDataSource dataSource, int maxTurns = ChatTranscriptStore.DefaultMaxTurns)
    : ITranscriptTurnWriter, IOperatorTranscriptReader
{
    public const string SchemaSql = """
        CREATE SCHEMA IF NOT EXISTS transcripts;
        CREATE TABLE IF NOT EXISTS transcripts.chat_turn (
          seq            bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
          id             uuid        NOT NULL UNIQUE,
          session_id     text        NOT NULL CHECK (length(btrim(session_id)) > 0),
          role           text        NOT NULL CHECK (role IN ('user', 'assistant', 'system')),
          content        text        NOT NULL,
          ts             timestamptz NOT NULL DEFAULT clock_timestamp(),
          correlation_id uuid,
          agent_id       text
        );
        CREATE INDEX IF NOT EXISTS chat_turn_session ON transcripts.chat_turn (session_id, ts, seq);
        """;

    private long _appendsSinceCapCheck;

    public void EnsureSchema()
    {
        using var cmd = dataSource.CreateCommand(SchemaSql);
        cmd.ExecuteNonQuery();
    }

    public void AppendTurn(string sessionId, string role, string content, Guid? correlationId = null, string? agentId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(role);
        ArgumentNullException.ThrowIfNull(content);
        if (!ChatTranscriptStore.AllowedRoles.Contains(role))
            throw new ArgumentException($"Role '{role}' is not allowed.", nameof(role));

        using var cmd = dataSource.CreateCommand("""
            INSERT INTO transcripts.chat_turn (id, session_id, role, content, correlation_id, agent_id)
            VALUES ($1, $2, $3, $4, $5, $6)
            """);
        cmd.Parameters.AddWithValue(Guid.NewGuid());
        cmd.Parameters.AddWithValue(sessionId);
        cmd.Parameters.AddWithValue(role);
        cmd.Parameters.AddWithValue(content);
        cmd.Parameters.AddWithValue((object?)correlationId ?? DBNull.Value);
        cmd.Parameters.AddWithValue((object?)agentId ?? DBNull.Value);
        cmd.ExecuteNonQuery();

        // Same cap semantics as the JSON store (evict the oldest 10% once over
        // the cap), checked periodically instead of on every write.
        if (Interlocked.Increment(ref _appendsSinceCapCheck) % 500 == 0)
            EnforceCap();
    }

    private void EnforceCap()
    {
        using var cmd = dataSource.CreateCommand("""
            DELETE FROM transcripts.chat_turn
            WHERE seq <= (SELECT seq FROM transcripts.chat_turn ORDER BY seq DESC OFFSET $1 LIMIT 1)
              AND (SELECT count(*) FROM transcripts.chat_turn) > $2
            """);
        cmd.Parameters.AddWithValue(maxTurns * 9 / 10);
        cmd.Parameters.AddWithValue(maxTurns);
        cmd.ExecuteNonQuery();
    }

    public async Task<IReadOnlyList<ChatTranscript>> GetRecentAsync(int maxSessions, CancellationToken cancellationToken = default)
    {
        if (maxSessions <= 0) return [];
        // Session order: newest turn first, ties by session id in ordinal
        // (COLLATE "C") order, matching ChatTranscriptStore; turns inside a
        // session by (ts, seq). seq is global, so it also orders turns written
        // by different processes, which the JSON store's per-process counter
        // cannot do.
        await using var cmd = dataSource.CreateCommand("""
            WITH s AS (
              SELECT session_id, max(ts) AS newest FROM transcripts.chat_turn
              GROUP BY session_id ORDER BY newest DESC, session_id COLLATE "C" LIMIT $1)
            SELECT t.session_id, t.role, t.content, t.ts
            FROM transcripts.chat_turn t JOIN s USING (session_id)
            ORDER BY s.newest DESC, s.session_id COLLATE "C", t.ts, t.seq
            """);
        cmd.Parameters.AddWithValue(maxSessions);
        var result = new List<ChatTranscript>();
        string? current = null;
        List<TranscriptTurn>? turns = null;
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var session = reader.GetString(0);
            if (session != current)
            {
                if (current is not null) result.Add(new ChatTranscript(current, turns![0].Timestamp, turns));
                current = session;
                turns = [];
            }
            turns!.Add(new TranscriptTurn(reader.GetString(1), reader.GetString(2), reader.GetFieldValue<DateTimeOffset>(3)));
        }
        if (current is not null) result.Add(new ChatTranscript(current, turns![0].Timestamp, turns));
        return result;
    }
}
