namespace OpenAgent.Engine.Config;

/// <summary>
/// 当前用户在租户内的 Agent 范围：Known 是租户内全部 Agent，Accessible 是其中有权限使用的 Agent。
/// </summary>
internal sealed record AccessScope(IReadOnlySet<string> Known, IReadOnlySet<string> Accessible);
