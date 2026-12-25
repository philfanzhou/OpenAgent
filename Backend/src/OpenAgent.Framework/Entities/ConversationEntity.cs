namespace OpenAgent.Framework.Entities;

internal sealed class ConversationEntity
{
    public required string ConversationId { get; init; }
    public required string TenantId { get; init; }
    public required string UserId
    {
        get;
        init
        {
            field = value;
            PartitionId = OwnerPartition.Read(value);
        }
    }
    public string? PartitionId { get; private set; }
    public int Type { get; init; }
    public string? AgentId { get; set; }
    public string? TraceId { get; set; }
    public int Version { get; set; }
    public int Status { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset LastMessageAt { get; set; }
    public string? ConversationBranchJson { get; init; }
    public int MessageCount { get; set; }
    public string? Title { get; set; }
    public bool Pinned { get; set; }
    public bool Favorite { get; set; }
    public bool Archived { get; set; }
    public string? ManualTitle { get; set; }

    public bool IsDeletedByUser { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public string ContextSummariesJson { get; set; } = "[]";
}
