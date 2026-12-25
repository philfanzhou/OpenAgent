# Data Ownership — OpenAgent

## 本服务拥有的数据实体

| 实体 | 存储位置 | 说明 |
|------|----------|------|
| ConversationRecord | PostgreSQL | 会话主记录、状态和乐观并发版本 |
| ConversationMessage | PostgreSQL | 独立有序消息和消息级文件引用 |
| FileAsset | PostgreSQL | 用户文件元数据、归属、状态与会话引用 |
| File Object | S3 兼容对象存储 | 文件原始字节；不保存授权和会话事实 |
| AgentConfiguration | PostgreSQL | 按 `(TenantId, AgentId)` 保存基础字段、[三类资源选用名单](../modules/capabilities.md#agent-资源选用)、嵌套配置和统一的乐观并发版本 |
| LlmConfiguration | PostgreSQL | 按 `(TenantId, ProfileId)` 保存模型、上下文窗口、连接参数与租户绑定的加密 API Key，是 LLM 配置唯一事实源 |

## 引用的外部数据（只读）

| 数据 | 来源 | 用途 |
|------|------|------|
| McpServerConfig | PostgreSQL `openagent.mcp_configurations`（IMcpConfigRepository） | 获取独立 MCP Server 定义，运行时经 ACP 透传给 harness；不复制到 Agent |
| RagInstanceConfig | PostgreSQL 来源 Agent 的 `RagJson` | 保存实例、可用范围、访问规则与凭据。目标 Agent 通过 `selectionKey` 选用实例，旧 ID 引用兼容 `IRagRegistry` |
| Agent Skill 文件目录 | S3 兼容对象存储 | ZIP/MD 上传后按解压目录写入文件对象；运行时 materialize 到请求级临时目录，由平台工具读取并交 harness 原生发现 |
| Skill 目录元数据 | PostgreSQL `openagent.skill_definitions` | 保存租户目录定义、版本、可用范围和包引用。Agent 另存自己选用的 Skill ID |

## 持久化规则

- ConversationRecord、ConversationMessage 与 FileAsset 只写入 PostgreSQL。
- 文件字节只写入 S3 兼容对象存储；对象存储不拥有用户、租户或会话事实。
- Skill 目录从 PostgreSQL 读取。Skill 文件对象必须落在租户共享分区 `files/tenants/{tenant-hash}/skill-packages/...`，不能进入 `users/{user-hash}`；普通用户文件仍使用租户下的用户分区。
- Agent 与 LLM 配置先提交 PostgreSQL，再更新租户隔离且带 TTL 的 Redis 缓存；Redis 失败不影响已提交的事实数据。
- LLM Profile 的 `Modality` 决定执行期是否允许图片内联；多模态输入当前仅限受控大小的 `image/*`，图片字节只在服务端请求作用域读取。
- LLM 和 RAG API Key 以租户绑定的加密值保存在 PostgreSQL，并可能进入服务端 Redis TTL 缓存；管理 API 永不返回该字段。RAG 继续兼容 `ApiKeySecretRef`，执行端通过 `IAgentSecretResolver` 按租户解密或解析。
- Redis 可以保存可过期的会话热副本和分布式锁令牌，但不拥有会话或资产事实；数据库提交成功后才更新热副本，缓存可由数据库回填。

## 禁止事项

- 禁止绕过管理 API 直接修改 Agent 或 LLM 配置表与 Redis 派生缓存
- 禁止通过管理 API、日志或前端状态返回 LLM API Key
- 禁止直接操作其他服务拥有的数据库表

## Redis 键与生命周期

Redis 用于可重建缓存、服务注册/心跳、分布式锁，以及旧 RAG 注册表。Redis 不拥有 Agent 或 LLM 配置事实。

| Key | 用途 | 生命周期 |
|---|---|---|
| `agent:config-cache:v2:{tenantId}:{agentId}` | PostgreSQL Agent 派生缓存 | 默认 300 秒 |
| `llm:config-cache:v2:{tenantId}:{profileId}` | PostgreSQL LLM 派生缓存，含服务端 API Key | 默认 300 秒 |
| `engine:registry:{engineId}` | Engine 服务发现 | 心跳 TTL |
| `openagent:conversation-lock:{tenantId}:{conversationId}` | 会话分布式锁 | 短 TTL |

Agent 和 LLM 配置提交后直接覆盖缓存，无需 Pub/Sub 或进程内快照。缓存不可用时回源 PostgreSQL。
