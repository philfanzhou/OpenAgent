namespace OpenAgent.Engine.Config;

/// <summary>
/// 资源归属写入被拒绝：请求引用了不存在或无权限的 Agent，或操作会影响到无权限 Agent 依赖的资源。
/// </summary>
internal sealed class ResourceOwnershipException(string message, bool forbidden = false, bool conflict = false) : Exception(message)
{
    /// <summary>为 true 时表示调用方权限不足，而不是请求内容有误。</summary>
    internal bool Forbidden { get; } = forbidden;
    internal bool Conflict { get; } = conflict;
}
