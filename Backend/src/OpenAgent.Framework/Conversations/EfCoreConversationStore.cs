using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Security;
using OpenAgent.Framework.Entities;

namespace OpenAgent.Framework;

internal sealed class EfCoreConversationStore(
    IDbContextFactory<OpenAgentDbContext> contexts,
    ICurrentUserContext currentUser,
    ILogger<EfCoreConversationStore> logger) : IConversationStore
{
    private string? CurrentPartition => OwnerPartition.Read(currentUser.UserId);

    public async Task<IReadOnlyList<ConversationMessage>> GetMessagesAsync(
        string tenantId,
        string conversationId,
        int maxMessages,
        CancellationToken cancellationToken = default)
    {
        if (!HasCurrentTenant(tenantId) || maxMessages <= 0)
        {
            return Array.Empty<ConversationMessage>();
        }

        await using OpenAgentDbContext context = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        bool exists = await ConversationExistsAsync(context, tenantId, conversationId, cancellationToken).ConfigureAwait(false);
        if (!exists)
        {
            return Array.Empty<ConversationMessage>();
        }

        List<ConversationMessageEntity> entities = await context.ConversationMessages.AsNoTracking()
            .Where(item => item.ConversationId == conversationId)
            .OrderByDescending(item => item.Sequence)
            .Take(maxMessages)
            .OrderBy(item => item.Sequence)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return await ToMessagesAsync(context, entities, logger, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ConversationMessage>> GetMessagesPagedAsync(
        string tenantId,
        string conversationId,
        int skip,
        int take,
        CancellationToken cancellationToken = default)
    {
        if (!HasCurrentTenant(tenantId) || take <= 0)
        {
            return Array.Empty<ConversationMessage>();
        }

        await using OpenAgentDbContext context = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        bool exists = await ConversationExistsAsync(context, tenantId, conversationId, cancellationToken).ConfigureAwait(false);
        if (!exists)
        {
            return Array.Empty<ConversationMessage>();
        }

        List<ConversationMessageEntity> entities = await context.ConversationMessages.AsNoTracking()
            .Where(item => item.ConversationId == conversationId)
            .OrderBy(item => item.Sequence)
            .Skip(Math.Max(skip, 0))
            .Take(take)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return await ToMessagesAsync(context, entities, logger, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ConversationMetadata?> GetMetadataAsync(
        string tenantId, string conversationId, CancellationToken cancellationToken = default)
    {
        await using OpenAgentDbContext context = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await context.Conversations.AsNoTracking()
            .Where(item => item.ConversationId == conversationId && item.TenantId == tenantId)
            .Select(item => new ConversationMetadata(item.UserId, item.AgentId, item.IsDeletedByUser))
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<ConversationHeader?> GetHeaderAsync(
        string tenantId, string conversationId, CancellationToken cancellationToken = default)
    {
        if (!HasCurrentTenant(tenantId))
        {
            return null;
        }

        await using OpenAgentDbContext context = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await OwnedConversation(context, tenantId, conversationId).AsNoTracking()
            .Select(item => new ConversationHeader(
                item.TenantId, item.ConversationId, item.UserId, (ConversationType)item.Type,
                (ConversationStatus)item.Status, item.IsDeletedByUser,
                item.Version, item.MessageCount, item.UpdatedAt, item.ManualTitle ?? item.Title))
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<ConversationRecord?> GetRecordAsync(
        string tenantId,
        string conversationId,
        CancellationToken cancellationToken = default)
    {
        if (!HasCurrentTenant(tenantId))
        {
            return null;
        }

        await using OpenAgentDbContext context = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        ConversationEntity? entity = await OwnedConversation(context, tenantId, conversationId)
            .AsNoTracking().SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (entity == null)
        {
            return null;
        }

        List<ConversationMessageEntity> messages = await context.ConversationMessages.AsNoTracking()
            .Where(item => item.ConversationId == conversationId)
            .OrderBy(item => item.Sequence)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return ToRecord(entity, await ToMessagesAsync(context, messages, logger, cancellationToken).ConfigureAwait(false));
    }

    public async Task<bool> CreateAsync(ConversationRecord record, CancellationToken cancellationToken = default)
    {
        if (!HasCurrentTenant(record.TenantId)
            || !string.Equals(record.UserId, currentUser.UserId, StringComparison.Ordinal))
        {
            return false;
        }

        await using OpenAgentDbContext context = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        context.Conversations.Add(ToEntity(record));
        try
        {
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (DbUpdateException)
        {
            return false;
        }
    }

    public async Task<AppendResult> AppendMessagesAsync(
        string tenantId,
        string conversationId,
        int expectedVersion,
        IReadOnlyList<ConversationMessage> messages,
        CancellationToken cancellationToken = default)
    {
        if (!HasCurrentTenant(tenantId))
        {
            return AppendResult.Conflict("conversation-not-found");
        }

        await using OpenAgentDbContext context = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        ConversationEntity? conversation = await FindTrackedConversationAsync(
            context, tenantId, conversationId, cancellationToken).ConfigureAwait(false);
        if (conversation == null)
        {
            return AppendResult.Conflict("conversation-not-found");
        }
        if (conversation.Version != expectedVersion)
        {
            return AppendResult.Conflict("version-conflict");
        }

        HashSet<string> existingMessageIds = messages.Count == 0
            ? []
            : (await context.ConversationMessages.AsNoTracking()
                .Where(item => item.ConversationId == conversationId && messages.Select(message => message.MessageId).Contains(item.MessageId))
                .Select(item => item.MessageId)
                .ToListAsync(cancellationToken).ConfigureAwait(false))
                .ToHashSet(StringComparer.Ordinal);
        List<ConversationMessage> additions = messages.Where(message => existingMessageIds.Add(message.MessageId)).ToList();
        string[] requestedFileIds = additions
            .SelectMany(message => message.FileIds)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        HashSet<string> conversationFileIds = requestedFileIds.Length == 0
            ? []
            : (await context.ConversationFileReferences.AsNoTracking()
                .Where(item => item.ConversationId == conversationId && requestedFileIds.Contains(item.FileId))
                .Select(item => item.FileId)
                .ToListAsync(cancellationToken).ConfigureAwait(false))
                .ToHashSet(StringComparer.Ordinal);
        foreach (ConversationMessage message in additions)
        {
            context.ConversationMessages.Add(ToEntity(conversationId, message));
            foreach (string fileId in message.FileIds.Distinct(StringComparer.Ordinal))
            {
                if (conversationFileIds.Add(fileId))
                {
                    context.ConversationFileReferences.Add(new ConversationFileReferenceEntity
                    {
                        ConversationId = conversationId,
                        FileId = fileId,
                        CreatedAt = message.Timestamp
                    });
                }
                context.MessageFileReferences.Add(new MessageFileReferenceEntity
                {
                    MessageId = message.MessageId,
                    FileId = fileId,
                    CreatedAt = message.Timestamp
                });
            }
        }

        if (additions.Count == 0)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return AppendResult.Ok(conversation.Version, conversation.MessageCount, messages.Count);
        }

        conversation.Version++;
        conversation.MessageCount += additions.Count;
        conversation.UpdatedAt = DateTimeOffset.UtcNow;
        conversation.LastMessageAt = additions.Max(item => item.Timestamp);
        try
        {
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return AppendResult.Ok(conversation.Version, conversation.MessageCount, messages.Count - additions.Count);
        }
        catch (DbUpdateConcurrencyException)
        {
            return AppendResult.Conflict("version-conflict");
        }
        catch (DbUpdateException exception)
        {
            return AppendResult.Conflict($"database-write-failed:{exception.GetType().Name}");
        }
    }

    public async Task<bool> UpdateStatusAsync(
        string tenantId,
        string conversationId,
        ConversationStatus status,
        int expectedVersion,
        CancellationToken cancellationToken = default)
    {
        if (!HasCurrentTenant(tenantId))
        {
            return false;
        }

        await using OpenAgentDbContext context = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        ConversationEntity? conversation = await FindTrackedConversationAsync(
            context, tenantId, conversationId, cancellationToken).ConfigureAwait(false);
        if (conversation == null || conversation.Version != expectedVersion)
        {
            return false;
        }

        conversation.Status = (int)status;
        conversation.Version++;
        conversation.UpdatedAt = DateTimeOffset.UtcNow;
        try
        {
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
    }

    public async Task<bool> UpdateTitleAsync(
        string tenantId,
        string conversationId,
        string title,
        CancellationToken cancellationToken = default)
    {
        if (!HasCurrentTenant(tenantId))
        {
            return false;
        }

        await using OpenAgentDbContext context = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        ConversationEntity? conversation = await FindTrackedConversationAsync(
            context, tenantId, conversationId, cancellationToken).ConfigureAwait(false);
        if (conversation == null)
        {
            return false;
        }

        // Version 是并发令牌：只改标题时以原版本号作 WHERE 条件，但本方法不递增它。
        conversation.Title = title;
        try
        {
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
    }

    public async Task<IReadOnlyList<ConversationRecord>> ListConversationsAsync(
        string tenantId,
        int skip,
        int take,
        CancellationToken cancellationToken = default)
    {
        if (!HasCurrentTenant(tenantId) || take <= 0)
        {
            return Array.Empty<ConversationRecord>();
        }

        await using OpenAgentDbContext context = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        List<ConversationEntity> conversations = await context.Conversations.AsNoTracking()
            .Where(item => item.TenantId == tenantId && !item.IsDeletedByUser)
            .Where(item => item.UserId == currentUser.UserId && item.PartitionId == CurrentPartition)
            .Where(item => item.Type == (int)ConversationType.User)
            .OrderByDescending(item => item.LastMessageAt)
            .Skip(Math.Max(skip, 0))
            .Take(take)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return conversations.Select(item => ToRecord(item, [], includeSummaries: false)).ToList().AsReadOnly();
    }

    public async Task<IReadOnlyList<ConversationRecord>> SearchConversationsAsync(
        string tenantId,
        string keyword,
        int skip,
        int take,
        CancellationToken cancellationToken = default)
    {
        if (!HasCurrentTenant(tenantId) || string.IsNullOrWhiteSpace(keyword) || take <= 0)
        {
            return Array.Empty<ConversationRecord>();
        }

        await using OpenAgentDbContext context = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        List<ConversationEntity> conversations = await context.Conversations.AsNoTracking()
            .Where(conversation => conversation.TenantId == tenantId && !conversation.IsDeletedByUser)
            .Where(conversation => conversation.UserId == currentUser.UserId && conversation.PartitionId == CurrentPartition)
            .Where(conversation => conversation.Type == (int)ConversationType.User)
            .Where(conversation => context.ConversationMessages.Any(message =>
                message.ConversationId == conversation.ConversationId
                && EF.Functions.ILike(message.Content, $"%{keyword}%")))
            .OrderByDescending(item => item.LastMessageAt)
            .Skip(Math.Max(skip, 0))
            .Take(take)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return conversations.Select(item => ToRecord(item, [], includeSummaries: false)).ToList().AsReadOnly();
    }

    public async Task<bool> SoftDeleteAsync(
        string tenantId,
        string conversationId,
        CancellationToken cancellationToken = default)
    {
        if (!HasCurrentTenant(tenantId))
        {
            return false;
        }

        await using OpenAgentDbContext context = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        ConversationEntity? conversation = await FindTrackedConversationAsync(
            context, tenantId, conversationId, cancellationToken).ConfigureAwait(false);
        if (conversation == null)
        {
            return false;
        }

        conversation.IsDeletedByUser = true;
        conversation.DeletedAt = DateTimeOffset.UtcNow;
        conversation.UpdatedAt = DateTimeOffset.UtcNow;
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> RecordCompressionAsync(
        string tenantId,
        string conversationId,
        ContextSummary summary,
        CancellationToken cancellationToken = default)
    {
        if (!HasCurrentTenant(tenantId))
        {
            return false;
        }

        await using OpenAgentDbContext context = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        ConversationEntity? conversation = await FindTrackedConversationAsync(
            context, tenantId, conversationId, cancellationToken).ConfigureAwait(false);
        if (conversation == null)
        {
            return false;
        }

        List<ContextSummary> summaries = DeserializeSummaries(conversation.ContextSummariesJson);
        int existing = summaries.FindIndex(item => item.CompressionId == summary.CompressionId);
        if (existing >= 0) summaries[existing] = summary;
        else summaries.Add(summary);
        conversation.ContextSummariesJson = JsonSerializer.Serialize(summaries);
        conversation.UpdatedAt = DateTimeOffset.UtcNow;
        try
        {
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
    }

    private bool HasCurrentTenant(string tenantId) =>
        currentUser.IsAuthenticated
        && !string.IsNullOrWhiteSpace(currentUser.UserId)
        && !string.IsNullOrWhiteSpace(currentUser.TenantId)
        && string.Equals(currentUser.TenantId, tenantId, StringComparison.Ordinal);

    private IQueryable<ConversationEntity> OwnedConversation(
        OpenAgentDbContext context, string tenantId, string conversationId) =>
        context.Conversations.Where(item => item.ConversationId == conversationId && item.TenantId == tenantId
            && item.UserId == currentUser.UserId && item.PartitionId == CurrentPartition && !item.IsDeletedByUser);

    private Task<ConversationEntity?> FindTrackedConversationAsync(
        OpenAgentDbContext context, string tenantId, string conversationId, CancellationToken cancellationToken) =>
        OwnedConversation(context, tenantId, conversationId).SingleOrDefaultAsync(cancellationToken);

    private Task<bool> ConversationExistsAsync(
        OpenAgentDbContext context, string tenantId, string conversationId, CancellationToken cancellationToken) =>
        OwnedConversation(context, tenantId, conversationId).AsNoTracking().AnyAsync(cancellationToken);

    internal static ConversationEntity ToEntity(ConversationRecord record) => new()
    {
        ConversationId = record.ConversationId,
        TenantId = record.TenantId,
        UserId = record.UserId,
        Type = (int)record.Type,
        AgentId = record.AgentId,
        TraceId = record.TraceId,
        Version = record.Version,
        Status = (int)record.Status,
        CreatedAt = record.CreatedAt,
        UpdatedAt = record.UpdatedAt,
        LastMessageAt = record.LastMessageAt,
        ConversationBranchJson = record.BranchSource == null ? null : JsonSerializer.Serialize(record.BranchSource),
        MessageCount = record.MessageCount,
        Title = record.Title,
        IsDeletedByUser = record.IsDeletedByUser,
        DeletedAt = record.DeletedAt,
        ContextSummariesJson = JsonSerializer.Serialize(record.ContextSummaries)
    };

    internal static ConversationMessageEntity ToEntity(string conversationId, ConversationMessage message) => new()
    {
        MessageId = message.MessageId,
        ConversationId = conversationId,
        Sequence = message.Sequence,
        Role = message.Role,
        Content = message.Content,
        ToolCallId = message.ToolCallId,
        ToolName = message.ToolName,
        IdempotencyKey = message.IdempotencyKey,
        Timestamp = message.Timestamp,
        TraceId = message.TraceId,
        MetadataJson = ConversationMessageMetadataJson.Serialize(message.Metadata),
        PromptTokens = message.TokenUsage?.PromptTokens,
        CompletionTokens = message.TokenUsage?.CompletionTokens,
        TotalTokens = message.TokenUsage?.TotalTokens,
        CachedInputTokens = message.TokenUsage?.CachedInputTokens,
        ReasoningTokens = message.TokenUsage?.ReasoningTokens,
        ModelId = message.ModelId
    };

    internal static ConversationRecord ToRecord(
        ConversationEntity entity,
        IReadOnlyList<ConversationMessage> messages,
        bool includeSummaries = true) => new()
    {
        ConversationId = entity.ConversationId,
        TenantId = entity.TenantId,
        UserId = entity.UserId,
        Type = (ConversationType)entity.Type,
        AgentId = entity.AgentId,
        TraceId = entity.TraceId,
        Version = entity.Version,
        Status = (ConversationStatus)entity.Status,
        CreatedAt = entity.CreatedAt,
        UpdatedAt = entity.UpdatedAt,
        LastMessageAt = entity.LastMessageAt,
        BranchSource = entity.ConversationBranchJson == null ? null : JsonSerializer.Deserialize<BranchSource>(entity.ConversationBranchJson),
        MessageCount = entity.MessageCount,
        Title = entity.ManualTitle ?? entity.Title,
        Pinned = entity.Pinned,
        Favorite = entity.Favorite,
        Archived = entity.Archived,
        IsDeletedByUser = entity.IsDeletedByUser,
        DeletedAt = entity.DeletedAt,
        Messages = messages.ToList(),
        ContextSummaries = includeSummaries ? DeserializeSummaries(entity.ContextSummariesJson) : []
    };

    private static List<ContextSummary> DeserializeSummaries(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? []
            : JsonSerializer.Deserialize<List<ContextSummary>>(value) ?? [];

    private static async Task<IReadOnlyList<ConversationMessage>> ToMessagesAsync(
        OpenAgentDbContext context,
        IReadOnlyList<ConversationMessageEntity> entities,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (entities.Count == 0)
        {
            return Array.Empty<ConversationMessage>();
        }

        string[] messageIds = new string[entities.Count];
        for (int index = 0; index < messageIds.Length; index++)
        {
            messageIds[index] = entities[index].MessageId;
        }
        List<MessageFileReferenceEntity> references = await context.MessageFileReferences.AsNoTracking()
            .Where(item => messageIds.Contains(item.MessageId))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        Dictionary<string, List<string>> fileIds = new(StringComparer.Ordinal);
        foreach (MessageFileReferenceEntity reference in references)
        {
            if (!fileIds.TryGetValue(reference.MessageId, out List<string>? files))
            {
                files = [];
                fileIds.Add(reference.MessageId, files);
            }
            files.Add(reference.FileId);
        }
        List<ConversationMessage> messages = new(entities.Count);
        for (int index = 0; index < entities.Count; index++)
        {
            ConversationMessageEntity entity = entities[index];
            messages.Add(new ConversationMessage
            {
                MessageId = entity.MessageId,
                Sequence = entity.Sequence,
                Role = entity.Role,
                Content = entity.Content,
                ToolCallId = entity.ToolCallId,
                ToolName = entity.ToolName,
                IdempotencyKey = entity.IdempotencyKey,
                Timestamp = entity.Timestamp,
                TraceId = entity.TraceId,
                Metadata = ConversationMessageMetadataJson.Deserialize(entity.MetadataJson, logger),
                FileIds = fileIds.TryGetValue(entity.MessageId, out List<string>? ids)
                    ? ids
                    : Array.Empty<string>(),
                TokenUsage = CreateTokenUsage(entity),
                ModelId = entity.ModelId
            });
        }
        return messages.AsReadOnly();
    }

    private static OpenAgent.Contracts.Requests.TokenUsage? CreateTokenUsage(
        ConversationMessageEntity entity)
    {
        if (entity.PromptTokens == null
            || entity.CompletionTokens == null
            || entity.TotalTokens == null)
        {
            return null;
        }

        return new OpenAgent.Contracts.Requests.TokenUsage
        {
            PromptTokens = entity.PromptTokens.Value,
            CompletionTokens = entity.CompletionTokens.Value,
            TotalTokens = entity.TotalTokens.Value,
            CachedInputTokens = entity.CachedInputTokens,
            ReasoningTokens = entity.ReasoningTokens
        };
    }
}
