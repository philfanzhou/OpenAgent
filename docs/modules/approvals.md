# Approvals — 工具审批闭环

工具审批（Issue #334，承接 #282/#283；对应 TODO A08 的最小闭环）让声明了"需审批动作"的**平台工具**在授权通过后、实际执行前挂起，等待会话所有者的人工决策。首个示例工具是 `send_email`；任意 `ICapabilitySource` 都可通过 `CapabilityDefinition.Approval` 复用同一闭环。

## 状态机

```text
CapabilityDefinition.Approval（能力域声明 + 预览构造）
    → RuntimePreparation 工具回调（授权通过后）
    → IToolApprovalService.OpenAsync  → openagent.tool_approvals(Pending)
    → approval_requested 事件（SSE，含 approvalId/preview/expiresAt）
    → AwaitAsync 挂起（TaskCompletionSource + 超时）
    → 决策端点 / Timeout / 轮次取消
    → 终态：Approved | Denied | Timeout | Cancelled（单次迁移，原子）
    → Approved：执行一次 → 回写 Execution(Executed/Failed)
      非 Approved：返回工具错误信封（approval_denied / approval_timeout），零执行
```

- **单次迁移**：持久层条件更新决定唯一终态，过期记录不能接受用户决策；重复点击批准、迟到拒绝、决策与超时竞态都只有一次生效，未生效方读回当前状态（HTTP 200 + 当前 state），不会触发二次执行。
- **超时**：`AgentExecution:ToolApprovalTimeoutSeconds`（默认 300 秒）到期仍 Pending → Timeout，按拒绝处理；轮次取消 → Cancelled。
- **重启恢复**：进程内等待不跨重启；宿主启动时 `ToolApprovalSweeper` 仅把已过期的 Pending 标为 Timeout（`system:restart`）。未过期的审批可能仍由其他实例执行。发起实例每 500 毫秒检查一次持久化结果，本机决策会立即唤醒等待方。若执行进程已经退出，其他实例不会接管或重放工具，需核对执行回执。

## 拦截点与事件流

拦截发生在 `RuntimePreparation` 导出的 `RuntimeTool` 回调中（授权复核之后、`IsolatedToolFunction` 之前）——审批等待因此**不占用**单次工具调用超时（`ToolCallTimeoutSeconds`），也不持有 Exclusive 串行门，挂起期间其他工具仍可执行。

工具挂起时驱动事件流暂停，因此审批事件经 `RuntimePreparationScope.TurnEvents` 通道由 `TurnEventMerge` 与驱动事件合并后进入 SSE（`Engine.Host/Streaming/AgentStreamWriter`）：

| SSE 事件 | 载荷 |
|---|---|
| `approval_requested` | `approvalId`、`toolName`、`toolCallId`、`content`（预览 JSON）、`expiresAt` |
| `approval_resolved` | `approvalId`、`toolName`、`toolCallId`、`approvalState`（Approved/Denied/Timeout/Cancelled） |

前端（OpenAgent.Chat 独立仓）据 `approval_requested` 渲染审批卡片并调用决策端点；本仓库不含前端改动。

## 决策端点

Router 将以下已认证路由转发到 Engine。路由挂在会话域下（`Engine.Host/Endpoints/Approvals/ApprovalEndpoints.cs`），按会话所有者（同租户+同用户）鉴权：

| 端点 | 行为 |
|---|---|
| `GET /api/v1/agent/conversations/{conversationId}/approvals` | 会话内审批列表（仅当前用户记录） |
| `GET /api/v1/agent/conversations/{conversationId}/approvals/{approvalId}` | 审批详情（含状态与执行结果） |
| `POST .../approvals/{approvalId}/approve` | 批准（挂起方释放后执行一次） |
| `POST .../approvals/{approvalId}/deny` | 拒绝（零执行） |

非所有者 403；跨会话/不存在 404；重复决策返回当前状态。

## 声明审批动作（能力域）

```csharp
new CapabilityDefinition(
    "send_email", description, schema,
    AgentResourceType.Tool, "email", Invoke,
    Concurrency: ToolConcurrency.Exclusive,
    Approval: new ToolApprovalPolicy
    {
        Action = "发送邮件",                       // 审批卡片动作标题
        BuildPreview = arguments => previewJson    // 面向用户的参数预览，能力域负责脱敏
    });
```

`send_email` 位于 `Capabilities/Email`：SMTP 配置（`Email:Host/Port/Username/Password/From`）未设置时工具不可发现；发送实现为 `System.Net.Mail.SmtpClient`（不新增 NuGet 依赖）。预览包含完整收件人/抄送/主题/正文——邮件参数本身就是用户将要看到的内容。附件发送不在本闭环范围。

## 边界与后续

- 覆盖**平台工具**路径（`openagent_*` 桥工具）；OpenCode 原生工具与外部 MCP server 的 ACP `session/request_permission` 反向权限请求路径（A08 完整形态）与跨实例审批接管、RunGrant 均不在本闭环内，仍按 TODO A 系列推进。
- 决策仅进程内生效（等待方 `TaskCompletionSource`）；多实例部署时其他实例的记录由持久层收敛状态，但无法释放彼此的等待方。
- 审批记录与决策可经数据库审计；轮次回执（`IConversationTurnJournal`）记录工具调用结果，不含审批状态。

## 代码入口

- 契约与状态机：`Backend/src/OpenAgent.Contracts/Approvals/ToolApprovalModels.cs`、`Contracts/Capabilities/ToolApprovalPolicy.cs`。
- 协调服务与启动清扫：`Backend/src/OpenAgent.Application/Approvals/`（`ToolApprovalService`、`ToolApprovalSweeper`）。
- 拦截与事件合并：`Backend/src/OpenAgent.Application/Execution/RuntimePreparation.cs`、`TurnEventMerge.cs`、`RuntimePreparationScope.cs`、`RuntimeAgentExecutor.cs`。
- 邮件能力：`Backend/src/OpenAgent.Capabilities/Email/`。
- 持久化：`Backend/src/OpenAgent.Framework/Approvals/EfToolApprovalStore.cs`、`Entities/ToolApprovalEntity.cs`、`Persistence/Mapping/ToolApprovalEntityConfiguration.cs`、migration `20261201070618_AddToolApprovals`。
- 端点与 SSE：`Backend/src/OpenAgent.Engine.Host/Endpoints/Approvals/`、`Streaming/AgentStreamWriter.cs`。
- 测试：`Application.Tests/Approvals/`（状态机 + 端到端执行矩阵，含第二示例工具 submit_ticket）、`Capabilities.Tests/Email/`、`Engine.Tests/Hosting/ApprovalEndpointsTests.cs`。
- 表结构：[ToolApprovals](../database/tables/ToolApprovals.md)。
