using OpenAgent.Contracts.Configuration;

namespace OpenAgent.Engine.Config;

/// <summary>仅用于响应。权限按请求范围计算，不参与保存，也不接受客户端赋值。</summary>
internal sealed class McpServerView : McpServerConfig
{
    public bool CanEditDefinition { get; }

    internal McpServerView(McpServerConfig server, IReadOnlyList<string>? owners, IReadOnlySet<string> accessible)
    {
        Name = server.Name;
        Url = server.Url;
        Type = server.Type;
        TokenHeader = server.TokenHeader;
        ProtocolVersion = server.ProtocolVersion;
        IsClassified = server.IsClassified;
        AgentIds = owners == null ? null : [.. OwnershipRules.VisibleOwners(owners, accessible)];
        CanEditDefinition = owners == null || owners.All(accessible.Contains);
    }
}

// 解除当前 Agent 的绑定后，若仅剩其他 Agent 仍有权限，写入成功但不再返回配置。
internal sealed record McpBindingUpdate(McpServerView? Server);
