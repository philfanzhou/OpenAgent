namespace OpenAgent.Framework.Entities;

internal static class OwnerPartition
{
    internal static string? Read(string owner) =>
        owner.Length == 68 && owner.StartsWith("oa1_", StringComparison.Ordinal) ? owner[4..] : null;
}
