namespace LLATIA.Agent.State;

internal sealed record CompanionStatement(string Content, double Timestamp);

public sealed partial class SessionDb
{
    internal Task<IReadOnlyList<CompanionStatement>> GetRecentCompanionStatementsAsync(
        string ownerId, string currentSessionId, CancellationToken cancellationToken = default)
    {
        return ExecuteReadAsync<IReadOnlyList<CompanionStatement>>(async (connection, token) =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                WITH RECURSIVE ancestry(id) AS (
                    SELECT $current_session
                    UNION
                    SELECT s.parent_session_id FROM sessions s
                    JOIN ancestry a ON s.id=a.id
                    WHERE s.parent_session_id IS NOT NULL
                )
                SELECT m.content, m.timestamp FROM messages m
                JOIN sessions s ON s.id=m.session_id
                WHERE s.source='companion:chat' AND s.user_id=$owner
                    AND COALESCE(s.archived,0)=0
                    AND m.role='user' AND (m.active=1 OR m.compacted=1) AND m.content IS NOT NULL
                    AND (m.effect_disposition IS NULL OR LOWER(m.effect_disposition) NOT LIKE $internal)
                    AND COALESCE(json_extract(CASE WHEN json_valid(m.codex_message_items)
                        THEN m.codex_message_items ELSE '{}' END, '$._compressed_summary'), 0) <> 1
                    AND m.session_id NOT IN (SELECT id FROM ancestry)
                ORDER BY m.id DESC LIMIT 160
                """;
            Add(command, "$current_session", currentSessionId);
            Add(command, "$owner", ownerId);
            Add(command, "$internal", InternalMessageMetadata.Prefix + "%");
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            var messages = new List<CompanionStatement>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
                messages.Add(new CompanionStatement(reader.GetString(0), reader.GetDouble(1)));
            return messages;
        }, cancellationToken);
    }
}
