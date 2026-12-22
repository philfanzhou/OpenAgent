# LlmInteractionLogs

`openagent.llm_interaction_logs` 保存旧版模型调用和压缩摘要的历史记录。切换到 ACP 后，平台保留[会话交互日志查询](../../modules/conversation.md)，不再向此表写入新的模型请求或响应。

主键为 InteractionId，ConversationId 可空，关联会话的外键保留级联删除。

## 字段定义（C# 契约）

| 字段名 | C# 类型 | 说明 |
|--------|---------|------|
| InteractionId | string | 交互唯一标识（最大长度 64） |
| TenantId | string | 租户（最大长度 256） |
| UserId | string | 用户（最大长度 256） |
| ConversationId | string? | 会话 ID（最大长度 64，可空） |
| TraceId | string | 轮次追溯键（前端 X-Trace-Id；最大长度 256） |
| AgentId | string? | Agent 标识（最大长度 256） |
| Source | int | 调用来源：0=AgentTurn（对话轮次），1=Compaction（压缩摘要） |
| Provider | string? | 提供商（最大长度 256） |
| ApiFormat | string? | API 协议（最大长度 32） |
| ModelId | string | 模型（最大长度 256） |
| Streamed | bool | 是否流式调用 |
| CallIndex | int | 同一轮内的调用序号，从 0 开始 |
| RequestJson | string? | 脱敏请求载荷（jsonb：messages + options） |
| ResponseJson | string? | 脱敏响应载荷（jsonb：contents + usage），失败可能为空 |
| PromptTokens / CompletionTokens / TotalTokens / CachedInputTokens / ReasoningTokens | int? | Provider usage（要求三项核心计数齐备才视为完整） |
| Status | int | 0=Succeeded，1=Failed，2=Cancelled |
| ErrorMessage | string? | 失败/取消摘要（最大长度 1024） |
| StartedAt | DateTimeOffset | 调用开始时间（timestamptz） |
| DurationMs | int | 调用耗时（毫秒） |

## 索引

| 索引 | 用途 |
|------|------|
| `(TenantId, ConversationId, StartedAt)` | 会话维度分页查询（导出/重放） |
| `(TraceId)` | 按轮次定位（跨端追溯） |

## 安全与保留

- 历史载荷经过脱敏和截断，二进制内容使用占位符。
- 查询要求当前租户和会话属主匹配，且会话为未删除的用户会话。记录按 StartedAt、CallIndex 升序分页，每页最多 200 条。
- 会话软删除后保留历史行，不再通过会话接口返回。

## 相关迁移

- `20260917012452_AddLlmInteractionTraceability`（同时为 `conversation_messages` 增加 `TraceId` 列）
