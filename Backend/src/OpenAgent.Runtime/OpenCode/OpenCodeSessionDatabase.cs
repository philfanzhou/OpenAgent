using System.Text.Json;
using Microsoft.Data.Sqlite;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Requests;

namespace OpenAgent.Runtime.OpenCode;

/// <summary>
/// 直接读取 OpenCode 原生会话数据库里的压缩摘要。OpenCode 1.x 不发标准 ACP 压缩事件，摘要以
/// <c>assistant.summary=true</c> 的消息存放在进程数据目录的 SQLite 库中；自带的 <c>opencode export</c>
/// 读的也是这份数据，但要为此再启动一个 OpenCode 进程。
/// </summary>
internal static class OpenCodeSessionDatabase
{
    // OpenCode 1.x 的 usage_update 描述上下文占用。以发起 prompt 前的行号为界，
    // 只累加当前会话本轮新增的模型调用（含工具调用前后的多次推理）。
    internal static long? LastRow(string database)
    {
        try
        {
            using SqliteConnection connection = OpenReadOnly(database);
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "SELECT COALESCE(MAX(rowid), 0) FROM message";
            return (long?)command.ExecuteScalar();
        }
        catch (SqliteException) { return null; }
    }

    private static SqliteConnection OpenReadOnly(string database)
    {
        SqliteConnection connection = new(new SqliteConnectionStringBuilder
        {
            DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
        }.ToString());
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    internal static TokenUsage? ReadUsage(string database, string sessionId, long after)
    {
        try
        {
            using SqliteConnection connection = OpenReadOnly(database);
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                SELECT json_extract(data, '$.tokens') FROM message
                WHERE session_id = $session AND rowid > $after AND json_extract(data, '$.role') = 'assistant'
                """;
            command.Parameters.AddWithValue("$session", sessionId);
            command.Parameters.AddWithValue("$after", after);
            using SqliteDataReader reader = command.ExecuteReader();
            int input = 0, output = 0, cached = 0, reasoning = 0, total = 0;
            checked
            {
                while (reader.Read())
                {
                    if (reader.IsDBNull(0)) return null;
                    using JsonDocument document = JsonDocument.Parse(reader.GetString(0));
                    JsonElement tokens = document.RootElement;
                    JsonElement cache = tokens.GetProperty("cache");
                    int read = Count(cache, "read");
                    int thinking = Count(tokens, "reasoning");
                    int prompt = Count(tokens, "input") + read + Count(cache, "write");
                    int completion = Count(tokens, "output") + thinking;
                    int reported = tokens.TryGetProperty("total", out _) ? Count(tokens, "total") : prompt + completion;
                    if (reported == 0 || reported != prompt + completion) return null;
                    input += prompt;
                    output += completion;
                    cached += read;
                    reasoning += thinking;
                    total += reported;
                }
            }
            return total == 0 ? null : new TokenUsage
            {
                PromptTokens = input, CompletionTokens = output, TotalTokens = total,
                CachedInputTokens = cached, ReasoningTokens = reasoning
            };
        }
        catch (Exception error) when (error is SqliteException or JsonException or InvalidOperationException
            or KeyNotFoundException or OverflowException or FormatException)
        {
            // 原生库不可读或计数不完整时，保留上下文快照，不影响正常回复。
            return null;
        }

        static int Count(JsonElement obj, string key) =>
            obj.GetProperty(key).TryGetInt32(out int count) && count >= 0 ? count : throw new FormatException();
    }

    /// <summary>
    /// 按导出命令相同的 JSON 形状组装结果，再交给既有的解析逻辑，保证两条路径读出同样的摘要。
    /// 文件不存在、表结构不符等情况抛出 <see cref="SqliteException"/>，由调用方决定是否回退到导出命令。
    /// </summary>
    internal static async Task<IReadOnlyList<ContextSummary>> ReadSummariesAsync(
        string database, string sessionId, HashSet<string> reported, CancellationToken ct)
    {
        await using SqliteConnection connection = new(new SqliteConnectionStringBuilder
        {
            DataSource = database,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        await connection.OpenAsync(ct).ConfigureAwait(false);

        // 消息行只含元数据，逐行解析后留下角色为 assistant 且标记为摘要的消息。
        List<SummaryMessage> summaries = [];
        await using (SqliteCommand messages = connection.CreateCommand())
        {
            messages.CommandText = "SELECT id, data FROM message WHERE session_id = $session ORDER BY time_created, id";
            messages.Parameters.AddWithValue("$session", sessionId);
            await using SqliteDataReader reader = await messages.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                using JsonDocument info = JsonDocument.Parse(reader.GetString(1));
                JsonElement root = info.RootElement;
                if (root.GetProperty("role").GetString() != "assistant"
                    || !root.TryGetProperty("summary", out JsonElement summary) || summary.ValueKind != JsonValueKind.True)
                {
                    continue;
                }
                summaries.Add(new SummaryMessage(reader.GetString(0), root.Clone()));
            }
        }

        // 正文分片只取摘要消息的；普通消息的分片（工具输出等）体积大，与摘要无关。
        Dictionary<string, List<JsonElement>> parts = new(StringComparer.Ordinal);
        if (summaries.Count > 0)
        {
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "SELECT message_id, data FROM part WHERE session_id = $session AND message_id IN ("
                + string.Join(", ", Enumerable.Range(0, summaries.Count).Select(index => "$id" + index))
                + ") ORDER BY time_created, id";
            command.Parameters.AddWithValue("$session", sessionId);
            for (int index = 0; index < summaries.Count; index++)
            {
                command.Parameters.AddWithValue("$id" + index, summaries[index].Id);
            }
            await using SqliteDataReader reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                using JsonDocument part = JsonDocument.Parse(reader.GetString(1));
                string messageId = reader.GetString(0);
                if (!parts.TryGetValue(messageId, out List<JsonElement>? messageParts))
                {
                    parts[messageId] = messageParts = [];
                }
                messageParts.Add(part.RootElement.Clone());
            }
        }

        using MemoryStream buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("info");
            writer.WriteString("id", sessionId);
            writer.WriteEndObject();
            writer.WriteStartArray("messages");
            foreach (SummaryMessage summary in summaries)
            {
                writer.WriteStartObject();
                writer.WritePropertyName("info");
                writer.WriteStartObject();
                // OpenCode 只把消息 id 存在列里，data 中没有；导出命令输出时才合并进来。
                foreach (JsonProperty property in summary.Info.EnumerateObject()) property.WriteTo(writer);
                writer.WriteString("id", summary.Id);
                writer.WriteEndObject();
                writer.WriteStartArray("parts");
                foreach (JsonElement part in parts.GetValueOrDefault(summary.Id) ?? [])
                {
                    part.WriteTo(writer);
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        using JsonDocument export = JsonDocument.Parse(buffer.ToArray());
        return OpenCodeCompactionExport.ReadSummaries(export.RootElement, sessionId, reported);
    }

    private sealed record SummaryMessage(string Id, JsonElement Info);
}
