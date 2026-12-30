# Database

PostgreSQL 是当前 OpenAgent 持久化业务数据的唯一事实源；EF Core migration 位于
`Backend/src/OpenAgent.Framework/Persistence/Migrations/`，实体映射按实体拆分为同目录 `Mapping/` 下的
`IEntityTypeConfiguration`，由 `OpenAgentDbContext.OnModelCreating` 按固定顺序汇总应用。`IConversationStore` 与文件资产契约不绑定
特定数据库，后续 Provider 可在 Framework 层独立实现。生产部署流水线应显式执行 migration；Development 可配置启动时应用 migration。迁移历史固定在 `public.__EFMigrationsHistory`，避免与 PostgreSQL 用户同名 schema 影响重启。

## 表清单

| 表 | 说明 |
|---|---|
| `openagent.conversations` | 会话头、所有者、状态与乐观并发版本 |
| `openagent.conversation_messages` | 独立的有序会话消息，元数据使用 `jsonb` |
| `openagent.file_assets` | 用户文件资产元数据与对象键 |
| `openagent.file_share_links` | 文件分享链接（令牌哈希主键、过期与下载计数），详见 [FileShareLinks](./tables/FileShareLinks.md) |
| `openagent.conversation_file_references` | 文件在会话中的引用 |
| `openagent.message_file_references` | 文件在具体消息中的引用，用于预览和治理 |
| `openagent.agent_configurations` | Agent 基础字段、嵌套能力配置与乐观并发版本；主键 `(TenantId, AgentId)` |
| `openagent.llm_configurations` | LLM 模型连接、ContextTokens、Modality 和服务端加密 Key；主键 `(TenantId, ProfileId)` |
| `openagent.runtime_configurations` | 独立 Runtime 设置，主键 `(TenantId, RuntimeId)`，JSON 保存名称、类型与单轮时限，不包含资源绑定 |
| `openagent.mcp_configurations` | 持久化 MCP 定义，主键 `(TenantId, Name)` |
| `openagent.skill_definitions` | 租户 Skill 目录的定义、发布状态、版本、归属和包引用，见[配置表](tables/Configurations.md#skill-目录) |
| `openagent.third_party_api_keys` | 第三方服务密钥按租户绑定。普通 Key 可保存加密副本。[后台签发的渠道 Key](../integrations/delegated-access.md#后台创建渠道密钥)只存摘要和渠道规则，`ChannelAgent`、`ChannelDomain`、`ChannelIssuer` 一起填写，旧记录三项均为空 |
| `openagent.llm_interaction_logs` | 历史模型交互日志（已脱敏），按会话与轮次 TraceId 检索 |
| `openagent.tool_approvals` | 工具审批状态机（Pending→批准/拒绝/超时/取消，单次迁移），详见 [ToolApprovals](./tables/ToolApprovals.md) |
| `openagent.access_roles` | 租户本地业务角色，主键 `(TenantId, Id)`，同租户角色名忽略大小写唯一 |
| `openagent.sso_user_roles` | 已登记 SSO 用户，`(TenantId, Issuer, Subject)` 唯一。保留显示名、最近验证过的邮箱、角色和修订号。`ChannelEmailVerified` 默认 false，记录最近一次 SSO 登记是否确认该邮箱可用于渠道匹配 |
| `openagent.role_access_administrators` | 每租户一位的角色管理员，由首次登记的 SSO 用户获得 |
| `openagent.sso_user_invitations` | 尚未登录用户的角色预分配，首次登录匹配后删除；`(TenantId, NormalizedLogin)` 唯一 |
| `openagent.agent_role_policies` | 单个 Agent 的访问模式（是否受限）与修订号，主键 `(TenantId, AgentId)` |
| `openagent.agent_role_permissions` | 受限 Agent 允许使用的角色，主键 `(TenantId, AgentId, RoleId)` |

文件字节生产环境保存在 S3/MinIO，Development 可持久化到本机受限目录；对象存储不保存租户、用户、会话或生命周期事实。Redis 如被部署，保存
可过期的会话热副本、派生配置缓存并提供分布式锁与 Pub/Sub；这些派生数据均可由数据库回填。
Agent 配置以 PostgreSQL 为唯一事实源；Redis 仅保存带 TTL 的租户派生缓存。migration 不会自动导入历史
`agent:config:*` Redis 数据，存量部署必须在切流前单独完成数据迁移。Agent 的 RAG/内嵌 OpenCode 模型凭据及独立 LLM Key 均由服务端加密保存，管理 API 返回时脱敏。

## 关系

```text
Conversation 1 --- * ConversationMessage
Conversation * --- * FileAsset (conversation_file_references)
ConversationMessage * --- * FileAsset (message_file_references)
FileAsset 1 --- * FileShareLink
```

详细字段见 [ConversationRecords](./tables/ConversationRecords.md)、[ConversationMessages](./tables/ConversationMessages.md)、[LlmInteractionLogs](./tables/LlmInteractionLogs.md)、[FileAssets](./tables/FileAssets.md)、[ToolApprovals](./tables/ToolApprovals.md) 和 [Configurations](./tables/Configurations.md)；角色与 Agent 访问的表见其中的[角色与 Agent 访问](./tables/Configurations.md#角色与-agent-访问)。
