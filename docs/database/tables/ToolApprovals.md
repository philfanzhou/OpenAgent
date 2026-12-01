# ToolApprovals

`openagent.tool_approvals` 是平台工具审批（Issue #334 / A08 最小闭环）的唯一事实源，由 EF Core migration `20261201070618_AddToolApprovals` 建立。每条记录对应一次"执行前挂起待人工批准"的工具调用：归属（`TenantId`/`UserId`/`ConversationId`/`TurnId`）、工具名与调用 ID、面向用户的参数预览（`PreviewJson`，jsonb，能力域构造并负责脱敏）、状态机与执行结果。

- 状态机 `State`：`Pending(0) → Approved(1) | Denied(2) | Timeout(3) | Cancelled(4)`，单向、单次迁移；终态不可再变更。
- `Execution`：`NotExecuted(0) | Executed(1) | Failed(2)`，仅 Approved 记录在工具实际执行后回写（失败附 `ExecutionError`，上限 2048 字符）。
- 终态迁移使用条件 `UPDATE ... WHERE state = Pending`（`EfToolApprovalStore.TransitionAsync`）保证原子性：并发决策（重复点击批准、批准与拒绝竞态、超时与迟到决策）只有一次生效，生效方释放进程内等待；未生效方读回当前状态，不触发二次执行。
- `DecidedBy` 记录决策人（用户 ID）或系统主体（`system:timeout`、`system:turn-cancelled`、`system:restart`）；`DecidedAt` 为决策时间。
- 宿主启动时 `ToolApprovalSweeper` 把残留 Pending 统一标为 Timeout（`system:restart`）：进程内审批等待无法跨重启保留，新一轮工具调用会重新请求审批，重启恢复只收敛状态、不执行任何工具。
- 索引 `(TenantId, ConversationId)` 支撑会话审批列表查询；`(TenantId, State)` 支撑启动清扫扫描。
- 决策端点按会话所有者（同租户+同用户）鉴权；非所有者 403，跨会话或不存在的审批统一 404，不暴露存在性。
