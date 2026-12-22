namespace OpenAgent.Contracts.Security;

/// <summary>按实例配置的入口授权，在目录与运行时分别复核。</summary>
public interface IAgentAccessBoundary
{
    bool Allows(IAgentUserContext user, string agentId);
}
