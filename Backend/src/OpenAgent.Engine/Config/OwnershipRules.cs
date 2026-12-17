namespace OpenAgent.Engine.Config;

/// <summary>
/// 归属的展示与写入规则，纯计算，便于单独验证。运行时是否可用由 Contracts 的
/// AgentOwnership 决定；这里只负责管理端看到的归属，以及调用方能改动的范围。
/// </summary>
internal static class OwnershipRules
{
    /// <summary>
    /// 目录项的有效归属：未归类（AgentIds 与 IsClassified 均为 null）且仍有旧绑定时，把绑定的
    /// Agent 作为归属；其余情况以已存的 AgentIds 为准，无绑定即通用。
    /// </summary>
    internal static IReadOnlyList<string>? Effective(
        IReadOnlyList<string>? stored,
        bool? isClassified,
        IReadOnlyCollection<string> legacyOwners) =>
        stored == null && isClassified != true && legacyOwners.Count > 0
            ? [.. legacyOwners.Order(StringComparer.Ordinal)]
            : stored ?? [];

    /// <summary>通用与未归类对所有人可见；专属资源只在归属的 Agent 全部无权限时隐藏。</summary>
    internal static bool IsVisible(IReadOnlyList<string>? owners, IReadOnlySet<string> accessible) =>
        owners is not { Count: > 0 } || owners.Any(accessible.Contains);

    /// <summary>响应里只带上调用方有权限的 Agent，不泄露受限 Agent 的存在。</summary>
    internal static IReadOnlyList<string> VisibleOwners(IReadOnlyList<string>? owners, IReadOnlySet<string> accessible) =>
        owners?.Where(accessible.Contains).ToArray() ?? [];

    /// <summary>
    /// 合并归属写入：调用方只能改自己有权限的 Agent 的归属，其余既有归属（无权限或已不存在的
    /// Agent）原样保留。<paramref name="requested"/> 为 null 表示解除全部可见归属，清空
    /// 时写入空数组，使其不再回落到旧绑定。
    /// </summary>
    internal static IReadOnlyList<string>? Merge(
        IReadOnlyList<string>? requested,
        IReadOnlyList<string>? existing,
        AccessScope scope)
    {
        string[] inaccessible = (requested ?? []).Where(id => !scope.Accessible.Contains(id)).ToArray();
        if (inaccessible.Length > 0)
        {
            throw new ResourceOwnershipException(
                $"Agent '{inaccessible[0]}' was not found or is not available.");
        }

        string[] merged = (requested ?? [])
            .Concat((existing ?? []).Where(id => !scope.Accessible.Contains(id)))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (merged.Length > 0 && !merged.Any(scope.Accessible.Contains))
            throw new ResourceOwnershipException("仍有不可管理的绑定，无法将此资源设为通用。", forbidden: true);
        return merged;
    }

    /// <summary>删除会连带影响归属的全部 Agent，因此要求对每个归属的 Agent 都有权限。</summary>
    internal static void EnsureRemovable(IReadOnlyList<string>? owners, AccessScope scope)
    {
        if (owners is not { Count: > 0 } || owners.All(scope.Accessible.Contains))
        {
            return;
        }
        throw new ResourceOwnershipException(
            "The resource is used by Agents you cannot access.", forbidden: true);
    }
}
