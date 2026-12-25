using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenAgent.Contracts.Approvals;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Files;
using OpenAgent.Contracts.Security;
using OpenAgent.Framework.Entities;

namespace OpenAgent.Framework;

/// <summary>Creates a durable history snapshot without allocating an executable runtime session.</summary>
internal sealed class EfConversationBranchStore(
    IDbContextFactory<OpenAgentDbContext> contexts,
    EfCoreConversationStore durable,
    ICurrentUserContext current,
    IConversationTurnJournal? journal = null) : IConversationBranchStore
{
    public async Task<BranchResult> CreateAsync(
        string tenantId, string conversationId, BranchRequest request, CancellationToken cancellationToken = default)
    {
        if (!current.IsAuthenticated || current.TenantId != tenantId || string.IsNullOrWhiteSpace(current.UserId)
            || string.IsNullOrWhiteSpace(tenantId)) return new(Error: "not_found");
        if (request.RequestId == Guid.Empty || string.IsNullOrWhiteSpace(request.MessageId)
            || request.Operation is not ("branch" or "edit" or "regenerate")) return new(Error: "invalid_request");

        var source = await durable.GetRecordAsync(tenantId, conversationId, cancellationToken).ConfigureAwait(false);
        if (source is not { Type: ConversationType.User }) return new(Error: "not_found");

        // The primary key serializes racing retries across hosts. The same request ID may never
        // select another source or operation, even after soft deletion.
        var key = JsonSerializer.SerializeToUtf8Bytes(new { tenantId, current.UserId, request.RequestId });
        string targetId = Convert.ToHexStringLower(SHA256.HashData(key));
        var origin = new BranchSource(conversationId, request.MessageId, request.Operation);
        var existing = await durable.GetRecordAsync(tenantId, targetId, cancellationToken).ConfigureAwait(false);
        if (existing != null) return Replay(existing, origin, source);
        // A deleted branch retains its key. Never revive it or report a transient write failure.
        if (await durable.GetMetadataAsync(tenantId, targetId, cancellationToken).ConfigureAwait(false)
            is { IsDeletedByUser: true } deleted && deleted.UserId == current.UserId)
            return new(Error: "request_conflict");

        var turns = journal?.Read(tenantId, current.UserId, conversationId) ?? [];
        // A stopped turn without uncertain effects does not invalidate earlier completed messages.
        if (source.Status is not (ConversationStatus.Completed or ConversationStatus.Failed or ConversationStatus.Cancelled)
            || turns.Any(t => t.State is "queued" or "running" or "waiting_approval"
                || t.Steps?.Any(step => step.State is "unknown" or "running" or "waiting") == true
                || t.Operations.Any(op => op.State is not ("completed" or "error"))))
            return new(Error: "unconfirmed");
        int anchor = source.Messages.FindIndex(m => m.MessageId == request.MessageId);
        if (anchor < 0) return new(Error: "invalid_anchor");
        var message = source.Messages[anchor];
        if (!IsTextMessage(message) || message.Metadata?.Error != null
            || message.Metadata?.ExecutionStatus is not (null or "Completed")
            || (request.Operation == "regenerate" && message.Role != "assistant")
            || (request.Operation == "edit" && message.Role != "user"))
            return new(Error: "invalid_anchor");

        int question = source.Messages.FindLastIndex(anchor, m => m.Role == "user");
        if (question < 0) return new(Error: "invalid_anchor");
        int count = request.Operation == "branch" ? anchor + 1 : question;
        if (!ToolsSettled(source.Messages.Take(anchor + 1))) return new(Error: "unconfirmed");

        await using var db = await contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        if (await db.ToolApprovals.AnyAsync(a => a.TenantId == tenantId && a.UserId == current.UserId
                && a.ConversationId == conversationId
                && ((a.State == (int)ToolApprovalState.Pending && a.ExpiresAt > DateTimeOffset.UtcNow)
                    || (a.State == (int)ToolApprovalState.Approved && a.Execution == (int)ToolApprovalExecutionState.NotExecuted)),
                cancellationToken).ConfigureAwait(false)) return new(Error: "unconfirmed");

        var history = source.Messages.Take(count).Where(IsTextMessage).ToList();
        string[] resendFiles = request.Operation == "branch" ? [] : Files(source.Messages[question]);
        var fileIds = history.SelectMany(Files).Concat(resendFiles).Distinct(StringComparer.Ordinal).ToArray();

        // Match file service ownership, readiness and source-reference constraints in one bounded query.
        var assets = await db.FileAssets.AsNoTracking().Where(file => fileIds.Contains(file.FileId)
                && file.OwnerUserId == current.UserId && file.TenantId == tenantId
                && file.State == (int)FileAssetState.Ready
                && db.ConversationFileReferences.Any(r => r.FileId == file.FileId && r.ConversationId == conversationId))
            .ToDictionaryAsync(f => f.FileId, cancellationToken).ConfigureAwait(false);
        if (assets.Count != fileIds.Length) return new(Error: "file_unavailable");

        var snapshot = new ConversationRecord
        {
            ConversationId = targetId, TenantId = tenantId, UserId = current.UserId, AgentId = source.AgentId,
            Status = ConversationStatus.Completed, Title = "分支 · " + (source.Title is { Length: > 500 }
                ? source.Title[..500] : source.Title ?? "未命名会话"),
            BranchSource = origin, MessageCount = history.Count
        };
        db.Conversations.Add(EfCoreConversationStore.ToEntity(snapshot));
        foreach (string fileId in fileIds)
            db.ConversationFileReferences.Add(new ConversationFileReferenceEntity
            {
                ConversationId = targetId, FileId = fileId, CreatedAt = snapshot.CreatedAt
            });

        // Keep the original tool ledger on the parent. Copy only speech and verified attachments,
        // never calls, receipts, idempotency keys, hidden reasoning, approval IDs or runtime state.
        int sequence = 0;
        foreach (var original in history)
        {
            string[] ids = Files(original);
            var copy = new ConversationMessage
            {
                MessageId = Guid.NewGuid().ToString("N"), Sequence = ++sequence, Role = original.Role,
                Content = original.Content, Timestamp = original.Timestamp, ModelId = original.ModelId, FileIds = ids,
                Metadata = ids.Length == 0 && original.Metadata?.LlmProfileId == null ? null : new ConversationMessageMetadata
                {
                    LlmProfileId = original.Metadata?.LlmProfileId,
                    Files = ids.Length == 0 ? null : ids.Select(id => assets[id]).Select(f =>
                        new MessageFileMetadata(f.FileId, f.FileName, f.MediaType, f.Length, f.ObjectKey)).ToList()
                }
            };
            db.ConversationMessages.Add(EfCoreConversationStore.ToEntity(targetId, copy));
            foreach (string fileId in ids)
                db.MessageFileReferences.Add(new MessageFileReferenceEntity
                {
                    MessageId = copy.MessageId, FileId = fileId, CreatedAt = snapshot.CreatedAt
                });
        }

        try
        {
            // A single relational SaveChanges commits the branch, all messages and all references atomically.
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new(targetId, origin, resendFiles, Created: true);
        }
        catch (DbUpdateException)
        {
            var winner = await durable.GetRecordAsync(tenantId, targetId, cancellationToken).ConfigureAwait(false);
            if (winner != null) return Replay(winner, origin, source);
            var prior = await durable.GetMetadataAsync(tenantId, targetId, cancellationToken).ConfigureAwait(false);
            return new(Error: prior is { IsDeletedByUser: true } && prior.UserId == current.UserId
                ? "request_conflict" : "write_failed");
        }
    }

    private static BranchResult Replay(ConversationRecord existing, BranchSource origin, ConversationRecord source)
    {
        if (existing.BranchSource != origin) return new(Error: "request_conflict");
        if (origin.Operation == "branch") return new(existing.ConversationId, origin, []);

        // Edit and regenerate omit the original question from the copy. Recover its attachments on retry.
        int anchor = source.Messages.FindIndex(message => message.MessageId == origin.MessageId);
        int question = anchor < 0 ? -1 : source.Messages.FindLastIndex(anchor, message => message.Role == "user");
        return question < 0 ? new(Error: "invalid_anchor")
            : new(existing.ConversationId, origin, Files(source.Messages[question]));
    }

    private static bool IsTextMessage(ConversationMessage m) =>
        m.Role is "user" or "assistant" && string.IsNullOrEmpty(m.ToolCallId) && string.IsNullOrEmpty(m.ToolName);

    private static string[] Files(ConversationMessage m) => m.FileIds
        .Concat(m.Metadata?.Files?.Select(f => f.FileId) ?? []).Distinct(StringComparer.Ordinal).ToArray();

    private static bool ToolsSettled(IEnumerable<ConversationMessage> messages)
    {
        HashSet<string> active = new(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            if (message.Role == "user" && active.Count > 0) return false;
            if (message.Role == "tool")
            {
                if (message.ToolCallId == null || !active.Remove(message.ToolCallId)) return false;
            }
            else if (message.Role == "assistant" && message.ToolCallId is { Length: > 0 } id && !active.Add(id))
                return false;
        }
        return active.Count == 0;
    }
}
