using Microsoft.Extensions.Options;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Security;
using OpenAgent.Application.Conversation;

namespace OpenAgent.Application.Conversation.Store;

/// <summary>
/// The single persistence boundary used by an agent session. It owns creation,
/// optimistic append retry and status transitions; callers do not coordinate
/// separate loader and saver services.
/// </summary>
internal sealed class ConversationSessionStore
{
    private readonly IConversationStore _store;
    private readonly ConversationStoreOptions _options;

    public ConversationSessionStore(
        IConversationStore store,
        IOptions<ConversationStoreOptions> options)
    {
        _store = store;
        _options = options.Value;
    }

    internal async Task<ConversationSession> OpenAsync(
        ConversationContext context,
        string resolvedAgentId,
        string input,
        CancellationToken cancellationToken)
    {
        ConversationRecord? record = await _store.GetRecordAsync(
            context.TenantId!,
            context.ConversationId!,
            cancellationToken).ConfigureAwait(false);
        if (record == null)
        {
            record = CreateRecord(context, resolvedAgentId, input);
            if (!await _store.CreateAsync(record, cancellationToken).ConfigureAwait(false))
            {
                record = await _store.GetRecordAsync(
                    context.TenantId!,
                    context.ConversationId!,
                    cancellationToken).ConfigureAwait(false)
                    ?? throw new AgentException(
                        AgentErrorCode.PermissionDenied,
                        "Conversation is unavailable to the current user.");
            }
        }

        EnsureOwnership(context, ConversationHeader.FromRecord(record));

        return BuildSession(record);
    }

    internal static ConversationSession BuildSession(ConversationRecord record)
    {
        ContextSummary? latest = ResolveSummary(record);
        return new ConversationSession(
            record.Version,
            record.MessageCount + 1,
            BuildModelHistory(record, latest),
            latest?.CompressionId ?? string.Empty);
    }

    private static IReadOnlyList<ConversationMessage> BuildModelHistory(
        ConversationRecord record, ContextSummary? latest)
    {
        if (latest == null)
        {
            return record.Messages.AsReadOnly();
        }

        IReadOnlyList<ConversationMessage> projection = latest.CompactedMessages;
        List<ConversationMessage> tail = [];
        foreach (ConversationMessage message in record.Messages)
        {
            if (message.Sequence > latest.SourceEndSequence)
            {
                tail.Add(message);
            }
        }
        int overlap = FindProjectionOverlap(projection, tail);
        List<ConversationMessage> history = new(projection.Count + tail.Count - overlap);
        for (int index = 0; index < projection.Count; index++)
        {
            history.Add(projection[index]);
        }
        for (int index = overlap; index < tail.Count; index++)
        {
            history.Add(tail[index]);
        }
        return history.AsReadOnly();
    }

    private static ContextSummary? ResolveSummary(ConversationRecord record)
    {
        List<ContextSummary> summaries = record.ContextSummaries;
        for (int index = summaries.Count - 1; index >= 0; index--)
        {
            ContextSummary summary = summaries[index];
            if (!summary.IsRuntimeEvent && string.Equals(summary.Status, "Succeeded", StringComparison.Ordinal)
                && summary.CompactedMessages.Count > 0 && IsUsableProjection(summary))
            {
                return summary;
            }
        }
        return null;
    }

    private static bool IsUsableProjection(ContextSummary summary) =>
        !string.IsNullOrWhiteSpace(summary.Summary)
        && !summary.Summary.Contains(
            "[Summary unavailable]",
            StringComparison.OrdinalIgnoreCase);

    private static int FindProjectionOverlap(
        IReadOnlyList<ConversationMessage> projection,
        IReadOnlyList<ConversationMessage> tail)
    {
        int maximum = Math.Min(projection.Count, tail.Count);
        for (int candidate = maximum; candidate > 0; candidate--)
        {
            bool matches = true;
            for (int index = 0; index < candidate; index++)
            {
                if (!Equivalent(
                        projection[projection.Count - candidate + index],
                        tail[index]))
                {
                    matches = false;
                    break;
                }
            }

            if (matches)
            {
                return candidate;
            }
        }

        return 0;
    }

    private static bool Equivalent(ConversationMessage left, ConversationMessage right) =>
        string.Equals(left.Role, right.Role, StringComparison.OrdinalIgnoreCase)
        && string.Equals(left.Content, right.Content, StringComparison.Ordinal)
        && string.Equals(left.ToolCallId, right.ToolCallId, StringComparison.Ordinal)
        && string.Equals(left.ToolName, right.ToolName, StringComparison.Ordinal);

    internal async Task RecordCompactionsAsync(
        ConversationContext context, IConversationLockHandle? lockHandle,
        IEnumerable<ContextSummary> summaries, CancellationToken cancellationToken)
    {
        foreach (ContextSummary summary in summaries)
        {
            EnsureLockHeld(context, lockHandle);
            ConversationHeader? record = await _store.GetHeaderAsync(
                context.TenantId!, context.ConversationId!, cancellationToken).ConfigureAwait(false);
            EnsureOwnership(context, record);
            EnsureLockHeld(context, lockHandle);
            if (!await _store.RecordCompressionAsync(context.TenantId!, context.ConversationId!, summary, cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("Runtime compaction audit could not be persisted.");
            }
        }
    }

    internal Task<int?> SaveAsync(
        ConversationContext context,
        IConversationLockHandle? lockHandle,
        int expectedVersion,
        IReadOnlyList<ConversationMessage> messages,
        ConversationStatus status,
        CancellationToken cancellationToken) =>
        SaveAsync(context, lockHandle, expectedVersion, messages, status, allowConflictRetry: true, cancellationToken);

    internal async Task<int?> SaveAsync(
        ConversationContext context,
        IConversationLockHandle? lockHandle,
        int expectedVersion,
        IReadOnlyList<ConversationMessage> messages,
        ConversationStatus status,
        bool allowConflictRetry,
        CancellationToken cancellationToken)
    {
        if (!context.IsValid)
        {
            return null;
        }
        EnsureLockHeld(context, lockHandle);
        ConversationHeader? record = await _store.GetHeaderAsync(
            context.TenantId!, context.ConversationId!, cancellationToken).ConfigureAwait(false);
        EnsureOwnership(context, record);
        if (!allowConflictRetry && record!.Version != expectedVersion)
        {
            throw new AgentException(AgentErrorCode.Conflict, "Conversation changed while the turn was disconnected.");
        }
        bool consistent = true;

        // 本轮所有落库消息统一盖章轮次追溯键，前端消息与 LLM 交互日志按 TraceId 对齐。
        if (messages.Count > 0 && (context.TurnId != null || !string.IsNullOrWhiteSpace(context.TraceId)))
        {
            string? turnId = context.TurnId;
            string? traceId = context.TraceId;
            List<ConversationMessage> stamped = new(messages.Count);
            for (int index = 0; index < messages.Count; index++)
            {
                ConversationMessage message = messages[index];
                ConversationMessageMetadata? metadata = message.Metadata;
                if (turnId is not null)
                {
                    metadata ??= new();
                    metadata.Extensions ??= new();
                    metadata.Extensions["turnId"] = turnId;
                }
                stamped.Add(message with { TraceId = message.TraceId ?? traceId, Metadata = metadata });
            }
            messages = stamped;
        }

        if (messages.Count > 0)
        {
            EnsureLockHeld(context, lockHandle);
            AppendResult append = await _store.AppendMessagesAsync(
                context.TenantId!,
                context.ConversationId!,
                expectedVersion,
                messages,
                cancellationToken).ConfigureAwait(false);
            if (!append.Success && allowConflictRetry)
            {
                consistent = false;
                append = await RetryAppendAsync(context, lockHandle, messages, cancellationToken).ConfigureAwait(false);
            }

            if (!append.Success)
            {
                throw new InvalidOperationException(
                    $"Conversation append failed: {append.ConflictReason}");
            }

            expectedVersion = append.NewVersion;
            consistent &= append.SkippedDuplicateCount == 0;
        }

        if (status != ConversationStatus.Running)
        {
            EnsureLockHeld(context, lockHandle);
            bool updated = await _store.UpdateStatusAsync(
                context.TenantId!,
                context.ConversationId!,
                status,
                expectedVersion,
                cancellationToken).ConfigureAwait(false);
            if (!updated)
            {
                throw new InvalidOperationException(
                    $"Conversation status update failed: {status}");
            }
            expectedVersion++;
        }
        return consistent ? expectedVersion : null;
    }

    /// <summary>
    /// 写入运行时生成的会话标题。与 SaveAsync 不同，它不推进乐观锁版本：
    /// 标题不是模型历史，递增 Version 会让本轮刚产出的历史检查点失效。
    /// </summary>
    internal async Task<bool> UpdateTitleAsync(
        ConversationContext context,
        IConversationLockHandle? lockHandle,
        string title,
        CancellationToken cancellationToken)
    {
        if (!context.IsValid)
        {
            return false;
        }
        EnsureLockHeld(context, lockHandle);
        return await _store.UpdateTitleAsync(
            context.TenantId!,
            context.ConversationId!,
            title,
            cancellationToken).ConfigureAwait(false);
    }

    private static void EnsureLockHeld(ConversationContext context, IConversationLockHandle? lockHandle)
    {
        if (lockHandle?.IsHeld != true
            || !string.Equals(lockHandle.TenantId, context.TenantId, StringComparison.Ordinal)
            || !string.Equals(lockHandle.ConversationId, context.ConversationId, StringComparison.Ordinal))
        {
            throw new AgentException(AgentErrorCode.Conflict, "Conversation lock is not held by this request.");
        }
    }

    private static void EnsureOwnership(ConversationContext context, ConversationHeader? record)
    {
        if (record is null
            || record.IsDeletedByUser
            || !string.Equals(record.TenantId, context.TenantId, StringComparison.Ordinal)
            || !string.Equals(record.ConversationId, context.ConversationId, StringComparison.Ordinal)
            || record.Type != context.Type
            || string.IsNullOrWhiteSpace(context.UserId)
            || !string.Equals(record.UserId, context.UserId, StringComparison.Ordinal))
        {
            throw new AgentException(
                AgentErrorCode.PermissionDenied,
                "Conversation does not belong to the current user.");
        }
    }

    internal static ConversationMessage Message(
        int sequence,
        string role,
        string content,
        ConversationMessageMetadata? metadata = null,
        IReadOnlyList<string>? fileIds = null,
        string? modelId = null) => new()
    {
        MessageId = Guid.NewGuid().ToString("N"),
        Sequence = sequence,
        Role = role,
        Content = content,
        Timestamp = DateTimeOffset.UtcNow,
        Metadata = metadata,
        FileIds = fileIds ?? Array.Empty<string>(),
        ModelId = modelId
    };

    internal string? TruncateTitle(string? title) =>
        ConversationStoreOptions.TruncateTitle(title, Math.Max(1, _options.TitleTruncateLength));

    private ConversationRecord CreateRecord(
        ConversationContext context,
        string resolvedAgentId,
        string input)
    {
        return new ConversationRecord
        {
            ConversationId = context.ConversationId!,
            TenantId = context.TenantId!,
            UserId = context.UserId ?? "anonymous",
            Type = context.Type,
            AgentId = context.AgentId ?? resolvedAgentId,
            TraceId = context.TraceId,
            Status = ConversationStatus.Running,
            Version = 1,
            MessageCount = 0,
            Title = TruncateTitle(input),
            Messages = []
        };
    }

    private async Task<AppendResult> RetryAppendAsync(
        ConversationContext context,
        IConversationLockHandle? lockHandle,
        IReadOnlyList<ConversationMessage> messages,
        CancellationToken cancellationToken)
    {
        ConversationHeader? current = await _store.GetHeaderAsync(
            context.TenantId!,
            context.ConversationId!,
            cancellationToken).ConfigureAwait(false);
        if (current == null)
        {
            return AppendResult.Conflict("conversation-not-found");
        }
        EnsureOwnership(context, current);

        // 保留原 MessageId/Timestamp/IdempotencyKey：重试是同一批逻辑消息的重排序，
        // 重新生成标识会让幂等去重失效。
        List<ConversationMessage> resequenced = new(messages.Count);
        for (int index = 0; index < messages.Count; index++)
        {
            ConversationMessage message = messages[index];
            resequenced.Add(message with
            {
                Sequence = current.MessageCount + index + 1,
                TraceId = message.TraceId ?? context.TraceId
            });
        }
        EnsureLockHeld(context, lockHandle);
        return await _store.AppendMessagesAsync(
            context.TenantId!,
            context.ConversationId!,
            current.Version,
            resequenced.AsReadOnly(),
            cancellationToken).ConfigureAwait(false);
    }
}
