# 配置表

Agent 与 LLM 配置以 PostgreSQL 为事实源，共用 `OpenAgentDbContext`，但使用独立的表和 Repository；会话、文件和 Skill 目录仍由各自模块持有。

## LLM 配置

`openagent.llm_configurations` 的字段稳定且为标量，直接存成数据库列，便于类型约束、查询和迁移。

| 列 | 类型 | 用途 |
|---|---|---|
| TenantId、ProfileId | varchar(256) | 租户和配置 ID，复合主键 |
| Name | text | 显示名称 |
| Format | varchar(32) | OpenAIChatCompletions / OpenAIResponses / AnthropicMessages / OpenAIImages |
| ModelId | text | 供应商的模型标识 |
| Endpoint | text | 模型 API 地址 |
| ApiKey | text | 租户绑定的服务端加密密钥；管理响应清空 |
| Temperature | double precision | 生成温度 |
| ContextTokens | integer | 聊天模型上下文 token 上限，生图连接可为 0 |
| Modality | varchar(32) | Text / Multimodal；目前只开放图片输入 |
| UpdatedAt | timestamptz | 最近保存时间 |

`LlmProviderProfile` 是这条资源的应用数据模型：一个租户可保存多份连接配置，执行请求通过 `llmProfileId` 选择其中一份。它不表示后台注册服务，也不绑定 Agent。`LlmConfig` 是运行时使用的连接参数，不保存显示名称等管理信息。

## Skill 目录

`openagent.skill_definitions.DefinitionJson` 内的 `Status` 记录草稿（0）、待审核（1）或已发布（2）。`CurrentVersion` 为十进制字符串，表示当前目录修订号。保存时校验读取到的版本和对象键，数据库按原 JSON 条件更新，避免覆盖并发提交。新建默认草稿和版本 1。旧 JSON 缺字段时按已发布和版本 1 读取，首次修改后为版本 2，无需迁移或批量回填。原 `Enabled` 和包内 `metadata.version` 保留各自含义。

升级时应先完成全部 Engine 的更新，再允许写入 Skill。旧版后端能读取新记录，但重新保存时会丢弃这两个新字段。回滚期间应暂停目录写入。目录不保存历史版本的包。

## Agent 配置

`openagent.agent_configurations` 的 TenantId、AgentId 为复合主键；Name、Description、Status、Instructions、Version、UpdatedAt 都是独立列，Version 用于乐观并发控制。通过工作台保存 Agent 配置时，服务端首次生成版本 1，之后每次成功保存递增 1。提交旧版本会返回 409，状态与版本保持不变。

发布状态 `Status` 可在 Agent 基础信息中选择草稿（0）、待审核（1）或已发布（2）。新建时默认草稿。状态用于标记、筛选和健康检查统计，访问权限仍按角色和 Agent 访问规则判断。

嵌套配置使用 JSONB 列 `ContextPolicyJson`（可空）、`McpJson`、`RagJson`、`SkillsJson`。基础信息和三类资源选用名单共享同一个 Agent 版本。选用资源只写目标 Agent 的配置，保留存量内嵌实例和旧绑定。

历史注记：`20260903140518_AddCodeExecutionConfiguration` 曾引入 CodeExecutionJson 列保存 Agent 代码执行开关；独立 Runner 移除后，`20261028091823_RemoveCodeExecutionConfiguration` 已删除该列（Down 迁移可恢复为 `"{}"`）。Agent 最大轮次列 MaxTurns（`20260903090000_UseConfigurationColumns` 引入）已由 `20261203020848_RemoveAgentMaxTurns` 删除，平台不再下发 Agent 级轮次上限；旧版本会读写该列，须在旧实例全部停止后应用该迁移，回滚应用前先执行 Down（以 50 恢复列，原值不保留）。

## 角色与 Agent 访问

| 表 | 主键与约束 | 用途 |
|---|---|---|
| `access_roles` | `(TenantId, Id)`；同租户大小写归一后的角色名唯一 | 租户本地角色，包含按固定 ID 识别的内置 Admin |
| `sso_user_roles` | `(TenantId, Id)`；`(TenantId, Issuer, Subject)` 唯一；可空 RoleId 按租户引用角色 | 已登录的 SSO 用户、显示用户名、身份提供方已验证的邮箱（可空）、角色和并发修订号。用户名、邮箱或角色变化时递增修订号，防止沿用旧匹配结果授权 |
| `sso_user_invitations` | `(TenantId, Id)`；`(TenantId, NormalizedLogin)` 唯一；RoleId 按租户引用角色 | 尚未登录用户的角色预分配。NormalizedLogin 是登录名或邮箱去除首尾空格并转为大写后的值，首次登录匹配成功后删除该行 |
| `role_access_administrators` | `TenantId` 主键，与 UserId 共同引用租户内的登记用户 | 初始管理员历史记录，每租户最多一条。完成交接后删除初始用户时，在同一事务内移除此记录。当前管理权限取决于 sso_user_roles.RoleId 是否为该租户内置 Admin 的 ID |
| `agent_role_policies` | `(TenantId, AgentId)` 引用 Agent 配置；含 Restricted 和修订号 | 保存单个 Agent 的访问模式。缺少记录时按租户公开 |
| `agent_role_permissions` | `(TenantId, AgentId, RoleId)`；共同租户约束策略与角色 | 枚举受限 Agent 允许的角色 |

迁移 `AddAgentRoleAccess` 建立角色和权限表，`AddRoleAccessAdministrator` 建立管理员表，`AddSsoUserInvitations` 建立预分配表并为 `sso_user_roles` 增加可空的 `Email` 列。用户登记、首次管理员写入和预分配生效使用同一个事务，按租户主键处理并发。登记时通过 `DELETE … RETURNING` 原子领取匹配的预分配，按创建时间与 ID 取最早一条的角色，只写到尚无角色的用户记录。应用迁移后，再升级 Engine 和 Router，最后更新 Chat 并配置受限 Agent。角色策略保存按修订号并发校验，变更访问模式与角色名单在同一事务落库。若要退回旧版本，先保留表及其数据，旧 Engine 会忽略这些角色规则和预分配；`AddSsoUserInvitations` 的 Down 会删除预分配表和邮箱列，执行前先导出需要保留的预分配。管理员操作与匹配规则见 [SSO 用户角色与 Agent 可见性](../../modules/security.md#平台用户角色与-agent-可见性)。

## 种子数据

`20260916022059_SeedDefaultAgents` 为 `development` 租户种子两个 `Published` 初始 Agent（Version 1、空能力配置），让未配置任何 Agent 的全新部署开箱即可路由与意图识别：

| AgentId | 用途 |
|---|---|
| `default` | 通用助手。Router 意图识别的 Fallback Agent（`RouterSettings:IntentRecognition:FallbackAgentId` 默认 `default`），也是 Engine 在会话未绑定 Agent 时的兜底 AgentId |
| `intent-router` | 意图分类 Agent。意图识别默认开启，Router 将候选 Agent 列表交给它分类选择 |

租户与 `Authentication:DevelopmentTenantId` 默认值一致，对应开发/Basic 认证链路；其他租户仍需通过管理 API 创建 Agent。种子行只在首次应用迁移时写入，之后被修改或删除不会被迁移恢复。

## 升级

`20260903090000_UseConfigurationColumns` 先增加字段、从旧 ConfigurationJson 回填，再删除整份 JSON 列；旧 `ContextWindowTokens` 迁为 `ContextTokens`，旧 Agent `Snapshot` 状态迁为 `Published`。Down 可将字段重建为旧格式 JSON。

部署时先停止旧版本配置写入、应用迁移，再切换应用；旧版本 Repository 不兼容删除 ConfigurationJson 后的表结构。新版本 Redis key 使用 `v2` 命名空间，避免读取旧字段名的缓存。HTTP 和前端统一使用 `contextTokens`。

实现：`Backend/src/OpenAgent.Framework/Configuration/`、`Backend/src/OpenAgent.Framework/Persistence/OpenAgentDbContext.cs`。


## Runtime 与本机持久化补充

`runtime_configurations` 使用 `(TenantId, RuntimeId)` 复合主键及 `DefinitionJson jsonb`，保存 Runtime 名称、Provider 和 TurnTimeoutSeconds；资源绑定不在该记录中。`mcp_configurations` 使用 `(TenantId, Name)` 和 `DefinitionJson jsonb` 保存 MCP 定义，含 Agent 归属 `AgentIds` 与 `IsClassified`。`Name` 由保存入口按[名称规则](../../integrations/mcp-server.md#名称规则)校验，库层没有对应约束，规则生效前的名称保持原样。运行时读取始终按当前认证租户过滤。

`agent_configurations.OpenCodeJson jsonb NOT NULL DEFAULT '{}'` 持久化 Agent 的 OpenCode 运行配置：原有内嵌模型连接的 API Key 由配置服务加密、读取时解密、管理端响应脱敏；`DefaultLlmProfileId` 是 Agent 的默认模型连接，引用 `llm_configurations` 的 `ProfileId`，保存时校验其存在，留空写 `null`。原有 MCP/Skill 列保留。

### Agent 默认模型与资源归属

以下选项都存放在既有 jsonb 列中。新增选用名单无需数据库迁移或批量回填。

| 字段 | 位置 | 含义 |
|---|---|---|
| `ImageModels` | `agent_configurations.OpenCodeJson`，可空 | [生图连接绑定](../../integrations/image-generation.md)，按顺序保存 ProfileId 和 Sizes，不保存密钥 |
| `DefaultLlmProfileId` | `agent_configurations.OpenCodeJson`，可空 | 聊天切到该 Agent 时默认使用的模型连接；不存在时运行时回落到内嵌模型 |
| `AgentIds`、`IsClassified` | `mcp_configurations.DefinitionJson` 与 Skill 目录定义，均可空 | MCP server / Skill 的 Agent 归属：空数组通用，MCP 和 Skill 均可绑定一个或多个 Agent，`null` 且未归类时沿用旧绑定 |
| `EnabledServerIds`、`EnabledSkills` | `agent_configurations.McpJson`、`SkillsJson` | 原绑定列表，用于解析未归类的目录条目。更新选用时保留原值 |
| `SelectedServerIds` | `agent_configurations.McpJson` | 当前 Agent 选用的 MCP 服务名 |
| `SelectedSkillIds` | `agent_configurations.SkillsJson` | 当前 Agent 选用的 Skill ID |
| `SelectedInstanceKeys` | `agent_configurations.RagJson` | 当前 Agent 选用的 RAG 实例键，区分不同来源的同 ID 实例。原实例定义、凭据和 ACL 仍存储在来源 Agent 的 `RagJson` |

三类名单各自区分缺省或 `null` 与 `[]`。前者兼容旧记录的自动加载逻辑，后者表示不加载该类。工作台新建 Agent 默认保存三个空数组。接口语义见[Agent 资源选用](../../modules/capabilities.md#agent-资源选用)。旧版 Engine 无法识别新名单，升级期间应在所有实例完成更新后再使用该功能。

MCP 和 Skill 旧记录的 `AgentIds` 与 `IsClassified` 都是 `null` 时，优先沿用旧绑定，无绑定则通用。详见[资源归属](../../modules/capabilities.md#资源归属mcp--skill)。原配置迁移为 `AddRuntimeProfilesAndDurableLocalConfiguration`。迁移历史表固定为 `public.__EFMigrationsHistory`。
