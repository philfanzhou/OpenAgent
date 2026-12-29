# Capabilities — 能力集成

本域按功能组织，不等同于单个程序集：独立业务能力位于 `OpenAgent.Capabilities`；MCP 与 Skill 适配位于 `OpenAgent.Application`；共享定义和目录接口位于 `OpenAgent.Contracts/Capabilities`。修改入口与依赖边界见 [开发指南](../overview/DevelopmentGuide.md)。

## 工具调用（Tool Calling）

工具调用体系是模型与外部能力交互的统一机制。平台把已授权的能力转换为 `RuntimeTool` 交给运行时驱动，外部 MCP server 则连同定义透传给 harness 原生连接。运行时边界见 [OpenCode 运行时](../integrations/opencode-runtime.md)。

```text
RuntimePreparation
  ├─ CapabilityToolFactory: 授权过滤 → AITool（schema 校验/降级）
  ├─ IAgentFeatureFactory → McpFeatureFactory / SkillFeatureFactory: 能力定义与上下文
  └─ IsolatedToolFunction.Wrap(超时, 分级预算, 并发类别, 独占信号量, logger)
       │  导出为 RuntimeTool（Name / Description / ParametersJsonSchema / InvokeAsync）
         ├─ ToolResult(IsError) → 错误信封原样回传
         ├─ 成功内容 → 预算截断（头尾保留 + 收窄提示）
         ├─ Exclusive → 每轮共享信号量串行（排队计入超时）；ReadOnly → 并发执行
         ├─ 超时 → {"error","code":"tool_timeout","timedOut":true}（排队超时文案可区分）
         └─ 异常 → 脱敏信封（errorId 关联日志）
```

关键行为：

- **统一工具集合**：模型看到平台能力与 skill 工具，无需感知来源差异；外部 MCP 工具由 harness 原生发现。错误与预算截断语义见 [执行错误处理](execution.md)。
- **结构化结果契约**：`CapabilityDefinition.Invoke` 返回 `ToolResult`（Content/IsError/IsTruncated/TruncationHint/Metadata）；错误走统一信封 `{"error","code","hint"}` 而不是抛异常。
- **调用再授权**：每次调用前重新查授权，避免发现与调用之间权限变化仍沿用旧授权。
- **执行前人工审批**：声明 `Approval`（如 send_email）的工具在授权通过后、执行前挂起等待会话所有者决策；状态机、SSE 事件与决策端点见 [审批闭环](approvals.md)。
- **并发控制**：能力源显式声明 `ReadOnly` 的工具可并发；其余工具由每轮共享信号量串行化，排队等待计入单次调用超时。
- **Schema 硬化**：内置工具 schema 全部封闭（`additionalProperties:false`、参数带 type、required 引用校验）；非法 schema 生产降级 + Error 日志、Development 直接抛错；`BuiltInToolSchemaTests` 在 CI 兜底。
- **计划工具**：`update_plan`（对标 Claude Code TodoWrite / Codex update_plan）：全量重发步骤列表，≤1 个 in_progress；结果快照落进会话时间线，SSE 附加 `plan_updated` 事件。

工具路由：`search_knowledge_base`→RAG，`read_skill_file`→Skill 能力。历史消息中的 `load_skill` 和 `read_skill_resource` 仍可在 Chat 显示，当前平台不再注册这两个工具。代码执行不再由平台工具提供：独立 Runner 沙箱已移除，模型经宿主放行的 OpenCode 原生工具（如 `bash`，见 [OpenCode 运行时](../integrations/opencode-runtime.md)）执行代码。

工具描述按开发指南维护：写明何时用/何时不用/失败怎么办/与其他工具的配合（如 `write_file` 明确不能修改已有文件、`read_file` 明确二进制走 publish 路径）。

边界与取舍：

- ReadOnly 并行白名单当前为内置读取类工具；未显式声明并发类别的工具一律串行。
- 无工具调用结果缓存；预算按字符计（≈4 字符/token）。
- 按环境/代理关功能开关（FileAssets、Rag）收敛内置工具定义体量。
- 外部 MCP 工具不由平台计数与预算，其目录规模由 harness 侧决定。

## Skill

Skill 目录支持草稿（0）、待审核（1）、已发布（2）。新建默认草稿，已有记录缺少状态时按已发布读取。发布状态标记进度，运行时仍按 `Enabled`、归属、[Agent 选用名单](#agent-资源选用)及调用权限决定是否可用。草稿也可能被调用。每次成功保存状态、内容、重传或修改绑定，目录项的 `currentVersion` 递增一次，首次保存为 `"1"`。目录只保留当前包。包内 Markdown 的元数据、内容校验值 `Sha256` 和 Agent 配置版本相互独立。

- `PUT /api/v1/admin/skills/{skillId}/status` 接受 `{"status":1,"currentVersion":"3"}`。仅更新状态，不改包或权限。缺少字段或状态非法返回 400。版本过期返回 409。
- `GET /skills/{skillId}/source` 同时返回源码、发布状态、可见绑定和当前版本。`PUT /skills/{skillId}/source` 可一次提交内容、状态、绑定和当前版本。`PUT /skills/{skillId}/agents` 也支持传当前版本。
- `POST /api/v1/admin/skills/packages` 可带表单字段 `agentId`，将该 Agent 加入资源可用范围。不指定时新建的 Skill 为通用，重传沿用原有归属。兼容接口 `POST /skills/{agentId}/packages` 仍支持上传并设置归属。两个上传入口均支持表单字段 `createOnly=true`，同名时返回 409 并保留原包及归属。省略或传 `false` 允许重传，重复传值或非布尔值返回 400。`DELETE /skills/{agentId}/{skillId}` 可解除目录归属。移除最后一个归属返回 409，需要在可用范围设置中显式改为通用。无权管理其他归属时仍返回 403。这些目录操作不会为已手动选用的 Agent 添加选用项。
- 直接上传 ZIP 或 Markdown 不指定状态时，重传保留原状态和访问规则。只有能管理全部绑定的用户可以更改状态、编辑内容、覆盖或删除。旧安装接口响应最外层的 `currentVersion` 仍属于 Agent 配置，`skill.currentVersion` 属于 Skill。

OpenAgent 提供符合官方 Agent Skills 规范的 `SKILL.md` 包。Web 端支持上传 ZIP 或手动填写单文件 Markdown；两者都必须包含 `SKILL.md`。ZIP 在 OSS 中按目录文件对象保存，并由索引对象记录路径和哈希；执行时只 materialize 到请求级临时目录，不再重复解压 ZIP。

包布局以 `SKILL.md` 位于包根为准（OpenCode 原生发现按 `.opencode/skills/<name>/SKILL.md` 解析，`read_skill_file` 也以包根为基点）。上传时若 ZIP 里整包被一层顶层目录包裹（"压缩文件夹"的常见产物），该包裹目录会从所有相对路径中剥掉；包裹内外混有文件时拒绝上传。归一化之前入库的旧记录在物化、在线编辑与脚本清单读取时做同样的剥前缀处理，无需迁移。

```text
POST /skills/packages
        │
        ▼
PostgreSQL SkillDefinitions + MinIO/S3
        │  租户共享对象键 + SkillPackageStorageIndex
        ▼
AgentConfig.Skills → AgentSkillsProviderFactory（按归属、选用名单和调用权限过滤租户目录）
        │  租户范围对象文件 → request temp directory
        ▼
AgentSkillsRuntime（RuntimeSkill 目录 + 平台工具）
        │
        ▼
RuntimeInvocation.Skills → 驱动链接进本轮工作区供 harness 原生发现
```

- `AgentSkillsProviderFactory` 从 PostgreSQL 读取租户 Skill 目录，按[资源归属](#资源归属mcp--skill)和选用名单过滤。只有通过授权的包才会物化。轮次结束时释放包目录租约。
- **平台工具**：`read_skill_file` 读取包内文件，限制在物化包目录内。包内脚本没有平台执行路径：Skill 物化进工作区后由宿主放行的 OpenCode 原生工具（如 `bash`）直接运行，是否放行是宿主对 harness 进程的知情选择。
- **在线编辑**：`PUT /skills/{skillId}/source` 原地替换 `SKILL.md`，包内其余文件保持不变；frontmatter `name` 不允许改变（改名需重新上传），否则 400。

Skill 只允许本地持久化来源：数据库中的目录元数据和租户对象存储中的 ZIP/MD 展开文件。Skill 对象键使用 `files/tenants/{tenant-hash}/skill-packages/...`，不包含 `users/{user-hash}`；HTTP Endpoint Skill 已移除。

## MCP

平台维护 MCP server 的配置目录与授权边界；聊天中的连接与工具调用由 harness 经 ACP 透传完成。设置页可独立测试连接并查看工具 Schema，不执行工具，详见 [MCP 连接测试](../integrations/mcp-server.md#设置页连接测试)与 [OpenCode 运行时](../integrations/opencode-runtime.md)。

```text
MCP 配置页 → PostgreSQL openagent.mcp_configurations
        │
McpServerConfig.AgentIds（通用 / 指定 Agent）
        │
        ▼
McpFeatureFactory → RuntimeMcpServer[]（按归属和选用名单过滤、去重、逐 server 授权）
        │ 随 ACP session/new 透传
        ▼
harness 原生连接外部 MCP server
```

- 配置目录：MCP Server 独立维护并持久化到 PostgreSQL 租户注册表（`openagent.mcp_configurations`），使用 Server 名称作为 ID。
- 名称：服务器名同时是 harness 拼工具名的前缀，保存时按 [MCP 名称规则](../integrations/mcp-server.md#名称规则) 校验。
- 服务定义保存[可用范围](#资源归属mcp--skill)。Agent 配置独立保存[选用名单](#agent-资源选用)。
- 权限：平台只对自有工具做逐调用授权；透传 server 的凭据与限流由 harness 持有。
- 故障隔离：解析失败或未授权的 server 被跳过，不影响其余 server 透传。
- 平台不代理聊天中的外部 MCP 连接，也不复制 MCP 协议或工具执行逻辑；设置页诊断使用官方 SDK 的独立短连接。

## Agent 资源选用

资源目录中的归属决定哪些 Agent 可以选用该资源。Agent 的选用名单决定实际加载哪些资源。多个 Agent 可以各自选用同一项。勾选或移除只改变当前 Agent，不会收窄通用资源的范围，也不会把专属资源改为通用。

| 资源 | 查询当前 Agent 的候选项 | Agent 配置中的选用名单 | 每项取值 |
|---|---|---|---|
| MCP | `GET /api/v1/admin/mcp?agentId=alpha` | `config.mcp.selectedServerIds` | 服务的 `name` |
| Skill | `GET /api/v1/admin/skills?agentId=alpha` | `config.skills.selectedSkillIds` | 目录返回的 `skillId` |
| RAG | `GET /api/v1/admin/rag/instances?agentId=alpha` | `config.rag.selectedInstanceKeys` | 列表项的 `selectionKey`，按原值传回 |

三类名单分别生效，共享 Agent 配置版本。新建 Agent 默认三类均为 `[]`。旧记录中缺少某个字段或值为 `null` 时，该类继续按原规则自动加载。首次手动调整该类时，提交调整后的完整名单。显式 `[]` 表示当前 Agent 不加载该类资源。非空名单只在当前可用范围内生效，后续新增的通用资源不会自动加入。MCP 服务名和 Skill ID 匹配时忽略大小写。

将名单和基础信息随完整 Agent 配置一起提交至 `PUT /api/v1/admin/agents/{id}/config`。更新时省略某一名单或传 `null` 会保留该类原值。服务端校验提交的资源是否仍存在且对该 Agent 可用，越界返回 400。用 `If-Match` 或请求体中的 `currentVersion` 校验 Agent 版本，冲突返回 409。成功只递增一次 Agent 版本，失败时整次保存取消。此操作不改目录归属、Skill 版本或其他 Agent 的 RAG 源配置。

读取 Agent 配置时会隐藏已失效的选用项。每轮执行重新检查租户、归属、启用状态和调用权限，选用记录不能绕过授权。旧记录不会因升级自动写入选用名单。权限收回后资源停止参与新轮次。

## 资源归属（MCP / Skill）

MCP server 与 Skill 目录条目都带 `AgentIds` 和 `IsClassified`（`McpServerConfig` / `SkillInstanceConfig`，随定义保存在各自的 JSON 列里，见[配置表](../database/tables/Configurations.md#runtime-与本机持久化补充)）。归属决定一个 Agent 能否使用该资源，规则在 `Backend/src/OpenAgent.Contracts/Configuration/AgentOwnership.cs`，运行时与管理端共用同一套判断：

| 取值 | 含义 | 可选范围 |
|---|---|---|
| `AgentIds = []` | 通用 | 对租户内所有 Agent 可用 |
| `AgentIds = [a]` | 专属 | 仅 Agent a 可用 |
| `AgentIds = [a, b]` | 多个归属 | MCP 和 Skill 都仅对名单内的 a 和 b 可用，其他 Agent 不可见 |
| `AgentIds = null` 且 `IsClassified != true` | 存量记录 | 按租户内所有 Agent 的 `Mcp.EnabledServerIds` / `Skills.EnabledSkills` 汇总绑定。存在绑定时仅绑定方可用，否则通用 |
| `AgentIds = null` 且 `IsClassified = true` | 已解除绑定 | 恢复通用，不再读取旧绑定 |

- `McpFeatureFactory` 和 `AgentSkillsProviderFactory` 先解析租户目录的有效归属。存量独立内嵌项也可以选用或移除。目录中已有同名 MCP、同 ID 或同名 Skill 时，不能用内嵌副本绕过目录限制。
- 没有设置选用名单时，MCP 仍按旧规则优先使用注册表，有旧绑定 ID 时忽略内嵌服务。Skill 有旧绑定 ID 时仅并入旧绑定点名的内嵌包。显式选用后，这两类独立内嵌项均按选用名单筛选，并继续检查租户、归属和调用权限。
- `EnabledServerIds` 和 `EnabledSkills` 仅供旧配置兼容。保存 Agent 时保留原值，不从新选用名单推算归属。显式保存目录归属后，`IsClassified` 为 `true`，清空归属也不会回落到旧绑定。
- 在资源目录中通过 `PUT /api/v1/admin/skills/{skillId}/agents` 或 [MCP 归属接口](../integrations/mcp-server.md#agent-归属)管理可用范围。部分权限用户只能调整可管理的归属，隐藏的绑定会保留。详见[权限评估](security.md#管理端按-agent-权限过滤)。
- Agent 的默认模型（`OpenCode.DefaultLlmProfileId`）不属于资源归属：它只决定聊天切到该 Agent 时默认使用哪条模型连接，解析顺序为请求里的 `llmProfileId` → Agent 默认 → 内联 `OpenCode.Model`，见 `Backend/src/OpenAgent.Application/Execution/AgentRuntimeResolver.cs`。

## RAG

### RAG 的可见与调用范围

`RagInstanceConfig.AgentIds` 随实例保存在原配置的 JSON 中。空数组表示通用，非空列表可指定多个 Agent。历史实例缺少该字段时只对原 Agent 可用。在资源明细中清空绑定并保存会显式写入空数组。保存 Agent 配置保留原有资源，不覆盖实例明细。

每轮开始时，`ConfigurationService.BuildRagView` 从同租户的来源 Agent 配置读取实例，检查目标 Agent 的可用范围，并按[选用名单](#agent-资源选用)过滤。不同来源可以有同 ID 实例，`selectionKey` 区分来源。未设置名单的旧配置仍按 ID 去重并优先选择目标 Agent 本地记录。实例开关和用户 ACL 继续生效。

`GET /api/v1/admin/rag/instances?agentId=alpha` 中的 `agentId` 是要选用资源的目标 Agent。列表返回的 `selectionKey` 用于选用，不授予编辑权。来源 Agent 不可管理时，响应隐藏来源 ID。只有可以管理来源和全部绑定的用户才能取得 `sourceVersion` 并修改实例。

在 RAG 目录中对 `/api/v1/admin/rag/{id}?agentId=来源Agent` 执行 `PUT` 编辑实例，执行 `DELETE` 删除实例。这里的 `agentId` 指存储该实例的 Agent。实例版本沿用来源 Agent 的配置版本。编辑目标 Agent 的选用名单只提交目标 Agent 的配置版本，无需调用实例写接口。

### 检索适配器

`RagService` 过滤停用实例和用户 ACL，再按类型选择 `IRagAdapter`，通过 `IHttpClientFactory` 访问实例地址。仅旧配置未设置选用名单且没有内嵌实例时，才可按旧 `EnabledRagInstanceIds` 从 `IRagRegistry` 查找。显式清空后不会从旧注册表补回。

| Adapter | Type | Index | Search |
|---------|------|-------|--------|
| QdrantAdapter | `qdrant` | 是（需嵌入模型） | 是 |
| RagFlowAdapter | `ragflow` | 否 | 是 |

```text
Agent → ToolCall("search_knowledge_base")
  → RagCapabilitySource
  → IRagService.SearchAsync/SearchDetailedAsync
  → IRagAdapter → RAG Backend
```

边界：Qdrant 索引请求中向量字段使用空数组占位，实际使用需调用嵌入模型；RagFlowAdapter 不支持索引；适配器响应解析使用同步 `.GetAwaiter().GetResult()`；无检索结果缓存。

## 代码执行

平台不再自带代码执行链路：独立 Runner（Bubblewrap 沙箱）、`execute_code` 工具、workspace 文件工具与 `run_skill_script` 已随 Runner 一并移除。代码执行交给 OpenCode 自身——模型使用宿主经 `OpenCode:AllowedNativeTools` 显式放行的原生工具（如 `bash`/`read`/`edit`/`write`）在轮次工作区内执行；放行即把对应主机读写/执行面直接交给 harness 进程（应用层授权，非 OS 沙箱），默认保持全拒绝，详见 [OpenCode 运行时](../integrations/opencode-runtime.md)。

## 代码入口

- 工具适配与隔离：`Backend/src/OpenAgent.Application/Tooling/Discovery/`（CapabilityToolFactory）、`Tooling/Invocation/`（隔离、预算与并发策略）、`Execution/RuntimePreparation.cs`。
- Skill：`Backend/src/OpenAgent.Contracts/Capabilities/ISkillCatalog.cs`、`OpenAgent.Engine/Config/SkillCatalogStore.cs`、`OpenAgent.Application/Capabilities/Skill/`（AgentSkillsProviderFactory；包解析在 `Contracts/Skills/AgentSkillPackageArchive.cs`）、`OpenAgent.Engine/Management/Skills/SkillPackageManagementService.cs`（经 `Contracts/Skills/ISkillPackageManagementService` 暴露，Host 只做 HTTP 映射）。
- MCP：`Backend/src/OpenAgent.Application/Capabilities/Mcp/McpFeatureFactory.cs`、`Contracts/Configuration/IMcpConfigRepository.cs`、`Framework/Configuration/McpConfigRepository.cs`。
- 资源归属：规则 `Backend/src/OpenAgent.Contracts/Configuration/AgentOwnership.cs`；管理端读写 `OpenAgent.Engine/Config/ResourceOwnership.cs`。
- RAG：`Backend/src/OpenAgent.Capabilities/Rag/`（RagCapabilitySource、RagService、Adapters/）、`Contracts/Models/IRagAdapter.cs`。
- 计划工具与内置能力源：`Backend/src/OpenAgent.Capabilities/Plan/` 以及 `Files/Tools/`、`UserProfile/`。
- 共享契约：`Backend/src/OpenAgent.Contracts/Capabilities/`（CapabilityDefinition、ICapabilitySource、ToolResult、ToolConcurrency）、`Contracts/Runtime/IAgentRuntimeDriver.cs`（RuntimeTool）。
- 测试：`Backend/tests/OpenAgent.Application.Tests/Tooling/`（Discovery、Invocation）、`Capabilities/Skill/`、`Backend/tests/OpenAgent.Capabilities.Tests/`（Rag、Security）、`Backend/tests/OpenAgent.Engine.Tests/Skills/`。
