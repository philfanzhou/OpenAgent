using OpenAgent.Contracts.Capabilities;

namespace OpenAgent.Application.Tooling.Abstractions;

/// <summary>能力工具（AIFunction 包装）向执行层声明自己的审批策略。</summary>
internal interface IToolApprovalProvider
{
    ToolApprovalPolicy? Approval { get; }
}
