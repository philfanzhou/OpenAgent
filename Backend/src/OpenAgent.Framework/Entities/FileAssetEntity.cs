namespace OpenAgent.Framework.Entities;

internal sealed class FileAssetEntity
{
    public required string FileId { get; init; }
    public required string TenantId { get; init; }
    public required string OwnerUserId
    {
        get;
        init
        {
            field = value;
            PartitionId = OwnerPartition.Read(value);
        }
    }
    public string? PartitionId { get; private set; }
    public required string FileName { get; init; }
    public string? RuntimeOutputPath { get; init; }
    public required string MediaType { get; init; }
    public long Length { get; init; }
    public required string Sha256 { get; init; }
    public required string ObjectKey { get; set; }
    public int Source { get; init; }
    public int State { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
}
